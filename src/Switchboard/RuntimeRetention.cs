using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Switchboard;

// Call only after confirmed startup, with the controller lease held. No persisted
// deletion paths: every retry computes eligibility from the current records.
internal static class RuntimeRetention {
    internal const string RetryFile = "windows-retention.json";
    private record Retry(int Version, string Active, RuntimeSelection.Rollback Rollback);

    internal static void Schedule(string state, string active, RuntimeSelection.Rollback rollback) =>
        RuntimeSelection.Write(Path.Combine(state, RetryFile), new Retry(1, active, rollback));

    internal static void Resume(string state) {
        try {
            var metadata = ReadMetadata(Path.Combine(state, RetryFile));
            if (metadata.ValueKind == JsonValueKind.Undefined) return;
            if (metadata.Deserialize<Retry>() is not { Version: 1, Active: not null, Rollback: not null } retry)
                throw new IOException("Unsupported Windows retention retry record.");
            Prune(state, retry.Active, retry.Rollback);
        } catch (Exception error) when (IsCleanupError(error)) { Report(state, error); }
    }

    internal static void Prune(string state, string active, RuntimeSelection.Rollback rollback) {
        try {
            using var boundary = WindowsRetentionTree.Pin(state);
            var pointer = ReadMetadata(Path.Combine(state, "current.json"));
            var success = ReadMetadata(Path.Combine(state, "last-success.json"));
            if (RuntimeSelection.Field(pointer, "release") is not { } selected ||
                !Maintenance.Same(selected, active) || RuntimeSelection.Field(success, "release") is not { } confirmed ||
                !Maintenance.Same(confirmed, active)) throw new IOException("Cleanup selection is not confirmed.");
            if (ReadMetadata(Path.Combine(state, RuntimeSelection.Journal)).ValueKind != JsonValueKind.Undefined ||
                ReadMetadata(Path.Combine(state, "runtime-retention.json")).ValueKind != JsonValueKind.Undefined)
                throw new IOException("Cleanup deferred for a pending native transaction.");
            if (RuntimeSelection.Field(success, "previous") != rollback.Previous ||
                RuntimeSelection.Field(success, "backup") != rollback.Backup)
                throw new IOException("Cleanup rollback record conflicts with confirmed state.");
            if (rollback.Previous != null || rollback.Backup != null) {
                if (rollback.Previous == null || rollback.Backup == null ||
                    !HasKind(Path.Combine(rollback.Previous, "runtime.json"), 0) ||
                    !RuntimeSelection.TrySnapshot(state, rollback.Backup, out var files) ||
                    !Maintenance.Matches(rollback.Backup, files))
                    throw new IOException("Cleanup requires a verified rollback pair.");
            }
            var retained = new[] { active, rollback.Previous, rollback.Backup }.OfType<string>()
                .Concat(rollback.Retain).ToList();
            retained.AddRange(RuntimeSelection.References(pointer));
            var core = ReadMetadata(Path.Combine(state, "journal.json"));
            if (!Terminal(core) || RuntimeSelection.Field(core, "phase") != "succeeded")
                retained.AddRange(RuntimeSelection.References(core));
            using (var history = boundary.ChildDirectory("history", optional: true)) {
                if (history != null) foreach (var file in Directory.GetFiles(history.Path, "*.json")) {
                    var record = ReadMetadata(file);
                    if (!Terminal(record)) retained.AddRange(RuntimeSelection.References(record));
                }
            }
            // Snapshot metadata is adjacent to the payload; unresolved native snapshots
            // require their sidecars too, even when only the payload is referenced.
            retained.AddRange(retained.Select(path => path + ".native.json").ToArray());
            var protectedPaths = retained.SelectMany(ProtectedPaths).ToArray();
            foreach (var kind in new[] { "releases", "backups" }) {
                try {
                    using var root = boundary.ChildDirectory(kind, optional: true);
                    if (root == null) continue;
                    foreach (var path in Directory.GetFileSystemEntries(root.Path)) {
                        try {
                            if (!IsRetained(path, protectedPaths)) root.Remove(Path.GetFileName(path));
                        } catch (Exception error) when (IsCleanupError(error)) { Report(state, error); }
                    }
                } catch (Exception error) when (IsCleanupError(error)) { Report(state, error); }
            }
        } catch (Exception error) when (IsCleanupError(error)) { Report(state, error); }
    }

    private static JsonElement ReadMetadata(string path) {
        try {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Cleanup metadata is linked or has an unexpected type.");
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return default; }
        return RuntimeSelection.Read(path);
    }

    internal static bool Terminal(JsonElement journal) =>
        RuntimeSelection.Field(journal, "phase") is "succeeded" or "rolled-back" or "failed" or "cancelled";

    private static IEnumerable<string> ProtectedPaths(string path) {
        yield return Normalize(path);
        // Resolve every existing component, so an in-root alias and its containing
        // target child are both protected. Broken or unreadable aliases defer cleanup.
        yield return Normalize(WindowsRetentionTree.Resolve(path));
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Normalize(NormalizationForm.FormC);

    private static bool IsRetained(string path, string[] retained) =>
        new[] { Normalize(path) }.Any(candidate => retained.Any(keep =>
            keep.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
            keep.StartsWith(candidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));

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
