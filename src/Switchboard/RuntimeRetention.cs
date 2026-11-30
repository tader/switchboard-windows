using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Switchboard;

internal static class RuntimeRetention {
    private const string RetiredPrefix = ".settings-retired-";
    private record Retirement(string Kind, string Name, DateTime Created);
    private const string Revision = "[a-f0-9]{40}";
    private const string LegacyBackup = "[a-f0-9]{32}";
    private const string GuidName = "[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}";
    private static readonly Regex ReleaseName = new($@"\A({Revision})(?:-{GuidName})?\z");
    private static readonly Regex BackupName = new($@"\A(?:{GuidName}|{LegacyBackup})\z");

    internal static void Prune(string state, string active, RuntimeSelection.Rollback rollback) {
        try {
            var retained = new[] { active, rollback.Previous, rollback.Backup }.OfType<string>()
                .Concat(rollback.Retain).ToList();
            var core = RuntimeSelection.Read(Path.Combine(state, "journal.json"));
            if (!Terminal(core) || RuntimeSelection.Field(core, "phase") != "succeeded")
                retained.AddRange(RuntimeSelection.References(core));
            retained.AddRange(RuntimeSelection.References(RuntimeSelection.Read(Path.Combine(state, "current.json"))));

            var legacy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var history = Path.Combine(state, "history");
            if (HasKind(history, FileAttributes.Directory)) {
                foreach (var file in Directory.GetFiles(history, "*.json")) {
                    var record = RuntimeSelection.Read(file);
                    if (!Terminal(record)) retained.AddRange(RuntimeSelection.References(record));
                    else if (record.TryGetProperty("job", out var job) && RuntimeSelection.Field(job, "id") is { } id &&
                        Regex.IsMatch(id, $@"\A{LegacyBackup}\z") && Path.GetFileName(file) == id + ".json" &&
                        RuntimeSelection.Field(record, "backup") is { } backup &&
                        Maintenance.Same(backup, Path.Combine(state, "backups", id))) {
                        legacy.Add(id);
                    }
                }
            }
            var protectedPaths = retained.SelectMany(ProtectedPaths).ToArray();
            PruneDirectory(state, "releases", ReleaseName, protectedPaths, IsPreparedRelease);
            PruneDirectory(state, "backups", BackupName, protectedPaths, (path, match) => {
                if (match.Length == 36) {
                    if (!RuntimeSelection.TrySnapshot(state, path, out var files)) return false;
                    RejectSnapshotReparsePoints(path);
                    return Maintenance.Matches(path, files);
                }
                if (!legacy.Contains(match.Value)) return false;
                var control = RuntimeSelection.Read(Path.Combine(path, "update-control.json"));
                if (control.ValueKind != JsonValueKind.Object || !control.TryGetProperty("job", out var job) ||
                    !Matches(job, "id", match.Value)) return false;
                RejectSnapshotReparsePoints(path);
                return true;
            });
        } catch (Exception error) when (IsCleanupError(error)) {
            Report(state, error);
        }
    }

    internal static bool Terminal(JsonElement journal) =>
        RuntimeSelection.Field(journal, "phase") is "succeeded" or "rolled-back" or "failed" or "cancelled";

    private static IEnumerable<string> ProtectedPaths(string path) {
        yield return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        yield return Path.TrimEndingDirectorySeparator(Settings.Canonical(path));
    }

    private static bool IsRetained(string path, string[] retained) =>
        ProtectedPaths(path).Any(candidate => retained.Any(keep =>
            keep.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
            keep.StartsWith(candidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));

    private static void PruneDirectory(string state, string kind, Regex pattern, string[] retained, Func<string, Match, bool> owns) {
        var root = Path.Combine(state, kind);
        if (!HasKind(root, FileAttributes.Directory)) return;
        foreach (var path in Directory.GetDirectories(root)) {
            try {
                if (!HasKind(path, FileAttributes.Directory) || IsRetained(path, retained)) continue;
                var leaf = Path.GetFileName(path);
                if (leaf.StartsWith(RetiredPrefix, StringComparison.Ordinal) &&
                    Guid.TryParseExact(leaf[RetiredPrefix.Length..], "N", out _)) {
                    RemoveRetired(path, root, kind, pattern, retained);
                    continue;
                }
                var match = pattern.Match(leaf);
                if (!match.Success || !owns(path, match)) continue;

                // Keep the proof beside the payload so partial deletion cannot erase it.
                var retired = Path.Combine(root, RetiredPrefix + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(retired);
                RuntimeSelection.Write(Path.Combine(retired, "retired.json"), new Retirement(kind, leaf, Directory.GetCreationTimeUtc(path)));
                Directory.Move(path, Path.Combine(retired, "payload"));
                RemoveRetired(retired, root, kind, pattern, retained);
            } catch (Exception error) when (IsCleanupError(error)) {
                Report(state, error);
            }
        }
    }

    private static void RemoveRetired(string directory, string root, string kind, Regex pattern, string[] retained) {
        var marker = Path.Combine(directory, "retired.json");
        var metadata = RuntimeSelection.Read(marker);
        if (metadata.ValueKind == JsonValueKind.Undefined || metadata.Deserialize<Retirement>() is not { } retired ||
            retired.Kind != kind || retired.Name == null || !pattern.IsMatch(retired.Name) ||
            Directory.GetFileSystemEntries(directory).Any(path => Path.GetFileName(path) is not ("payload" or "retired.json")) ||
            IsRetained(Path.Combine(root, retired.Name), retained)) return;
        var payload = Path.Combine(directory, "payload");
        if (Path.Exists(payload)) {
            if (!HasKind(payload, FileAttributes.Directory) || Directory.GetCreationTimeUtc(payload) != retired.Created) return;
            if (kind == "backups") RejectSnapshotReparsePoints(payload);
            Directory.Delete(payload, recursive: true);
        }
        if (kind == "backups" && retired.Name.Length == 36 && !Path.Exists(Path.Combine(root, retired.Name))) {
            RuntimeSelection.RemoveSnapshotSidecar(root, retired.Name, retired.Created);
        }
        Directory.Delete(directory, recursive: true);
    }

    private static void RejectSnapshotReparsePoints(string directory) {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory)) {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Obsolete snapshot contains reparse points and was preserved.");
            if ((attributes & FileAttributes.Directory) != 0)
                RejectSnapshotReparsePoints(entry);
        }
    }

    private static bool IsPreparedRelease(string path, Match name) {
        var manifest = Path.Combine(path, "runtime.json");
        if (!HasKind(Path.Combine(path, ".prepared"), 0) || !HasKind(manifest, 0)) return false;
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        var value = document.RootElement;
        return value.ValueKind == JsonValueKind.Object
            && Matches(value, "origin", "tader/switchboard")
            && Matches(value, "platform", "win32")
            && Matches(value, "revision", name.Groups[1].Value);
    }

    private static bool Matches(JsonElement value, string property, string expected) =>
        value.TryGetProperty(property, out var entry) && entry.ValueKind == JsonValueKind.String && entry.GetString() == expected;

    internal static bool HasKind(string path, FileAttributes kind) {
        try {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == kind;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return false;
        }
    }

    private static bool IsCleanupError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException;

    internal static void Report(string state, Exception error) {
        var message = $"Runtime cleanup: {error.Message}";
        Trace.TraceWarning(message);
        try {
            var log = Path.Combine(state, "runtime-cleanup.log");
            var mode = FileMode.Append;
            try {
                if ((File.GetAttributes(log) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return;
            } catch (FileNotFoundException) {
                mode = FileMode.CreateNew;
            }
            using var output = new StreamWriter(new FileStream(log, mode, FileAccess.Write, FileShare.Read));
            output.WriteLine($"{DateTimeOffset.UtcNow:O} {message}");
        } catch (Exception logError) when (IsCleanupError(logError)) {
            Trace.TraceWarning(logError.Message);
        }
    }
}
