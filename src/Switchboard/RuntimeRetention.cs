using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Switchboard;

internal sealed record RuntimeRetention(string? Previous, string Backup) {
    private const string ObsoletePrefix = ".obsolete-";
    private const string Revision = "[a-f0-9]{40}";
    private const string LegacyBackup = "[a-f0-9]{32}";
    private const string GuidName = "[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}";
    private static readonly Regex ReleaseName = new($@"\A({Revision})(?:-{GuidName})?\z");
    private static readonly Regex BackupName = new($@"\A(?:{GuidName}|{LegacyBackup})\z");

    internal void Prune(string state, string active) {
        try {
            var releases = new[] { active, Previous }.OfType<string>().SelectMany(ProtectedPaths).ToArray();
            var backups = ProtectedPaths(Backup).ToArray();
            PruneDirectory(state, "releases", ReleaseName, releases, IsPreparedRelease);
            PruneDirectory(state, "backups", BackupName, backups, IsSnapshot);
        } catch (Exception error) when (IsCleanupError(error)) {
            Report(state, error);
        }
    }

    private static IEnumerable<string> ProtectedPaths(string path) {
        yield return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        yield return Path.TrimEndingDirectorySeparator(Settings.Canonical(path));
    }

    private static void PruneDirectory(string state, string name, Regex pattern, string[] retained, Func<string, Match, bool> owns) {
        var root = Path.Combine(state, name);
        try {
            if (!HasKind(root, FileAttributes.Directory)) return;
            foreach (var path in Directory.GetDirectories(root)) {
                try {
                    var leaf = Path.GetFileName(path);
                    var obsolete = leaf.StartsWith(ObsoletePrefix, StringComparison.Ordinal);
                    var match = pattern.Match(obsolete ? leaf[ObsoletePrefix.Length..] : leaf);
                    if (!match.Success || !HasKind(path, FileAttributes.Directory)) continue;
                    if (ProtectedPaths(path).Any(candidate => retained.Any(keep =>
                        keep.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                        keep.StartsWith(candidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))) continue;

                    var target = path;
                    if (!obsolete) {
                        if (!owns(path, match)) continue;
                        // Record ownership before recursive deletion can remove identifying files.
                        target = Path.Combine(root, ObsoletePrefix + leaf);
                        Directory.Move(path, target);
                    }
                    Directory.Delete(target, recursive: true);
                } catch (Exception error) when (IsCleanupError(error)) {
                    Report(state, error);
                }
            }
        } catch (Exception error) when (IsCleanupError(error)) {
            Report(state, error);
        }
    }

    private static bool IsSnapshot(string path, Match name) =>
        // Native settings reserves D-format GUIDs. The shared controller uses 32 hex characters.
        name.Length == 36 || HasKind(Path.Combine(path, "switchboard.db"), 0) || HasKind(Path.Combine(path, "hub.db"), 0);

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

    private static bool HasKind(string path, FileAttributes kind) {
        try {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == kind;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return false;
        }
    }

    private static bool IsCleanupError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;

    private static void Report(string state, Exception error) {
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
