using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Switchboard;

// All entry points require the controller lease; startup replay also holds the
// server lease. A retry authorizes only the original directory objects.
internal static class RuntimeRetention {
    internal const string RetryFile = "windows-retention.json";
    private record Retry(int Version, string Intent, string Active, RuntimeSelection.Rollback Rollback,
        WindowsRetentionTree.Identity State, WindowsRetentionTree.Identity? Releases, WindowsRetentionTree.Identity? Backups,
        WindowsRetentionTree.Identity ActiveIdentity, string ActiveRevision);

    internal static void ValidateRecovery(string state, IEnumerable<string>? additional = null) {
        using var boundary = WindowsRetentionTree.Pin(state);
        var paths = AliasPaths(Recovery(boundary).Concat(additional ?? []));
        using var backups = boundary.ChildDirectory("backups", optional: true);
        if (backups != null) foreach (var path in paths) {
            if (Member(backups, path) is { } name)
                _ = RequiredSnapshot(state, backups, name);
        }
    }

    // A receiptless non-native backup may have no sidecar. An existing sidecar
    // on a referenced GUID snapshot is required state, even when readable but
    // inconsistent with the payload's identity, creation time or inventory.
    private static bool RequiredSnapshot(string state, WindowsRetentionTree backups, string name) {
        if (!Guid.TryParseExact(name, "D", out _)) return false;
        if (backups.ReadJson(name + ".native.json").ValueKind == JsonValueKind.Undefined) return false;
        var path = Path.Combine(backups.Path, name);
        if (!RuntimeSelection.TrySnapshot(state, path, out var files) || !Maintenance.Matches(path, files))
            throw new IOException("Required native snapshot metadata is inconsistent; recovery was preserved.");
        return true;
    }

    private static List<string> Recovery(WindowsRetentionTree boundary) {
        if (boundary.ReadJson("runtime-retention.json").ValueKind != JsonValueKind.Undefined)
            throw new IOException("Resolve the pending supervisor retention transaction first.");
        var core = boundary.ReadJson("journal.json");
        if (core.ValueKind != JsonValueKind.Undefined && !Terminal(core))
            throw new IOException("Cleanup deferred during an active controller update.");
        var retained = new List<string>();
        if (RuntimeSelection.Field(core, "phase") != "succeeded") retained.AddRange(RuntimeSelection.References(core));
        using var history = boundary.ChildDirectory("history", optional: true, share: 1);
        if (history != null) foreach (var name in history.Names().Where(name => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))) {
            var record = history.ReadJson(name);
            if (!Terminal(record)) retained.AddRange(RuntimeSelection.References(record));
        }
        return retained;
    }

    internal static void Schedule(string state, string active, RuntimeSelection.Rollback rollback, string intent) {
        using var boundary = WindowsRetentionTree.Pin(state);
        using var releases = boundary.ChildDirectory("releases", optional: true);
        using var backups = boundary.ChildDirectory("backups", optional: true);
        ValidateRecovery(state, rollback.Retain.Concat(new[] { rollback.Backup }.OfType<string>()));
        // Capture the confirmed generation before publishing success. Keep the
        // directory pinned against replacement while reading its manifest and
        // atomically persisting this binding under the controller lease.
        using var selected = WindowsRetentionTree.Pin(active);
        var revision = Revision(selected);
        var previous = boundary.ReadJson(RetryFile);
        if (previous.ValueKind != JsonValueKind.Undefined && previous.Deserialize<Retry>() is { } existing && existing.Intent == intent) {
            if (existing.Version != 3 || existing.ActiveIdentity == null || existing.ActiveRevision == null)
                throw new IOException("The existing retry has no confirmed active binding; preserve it for recovery.");
            CheckRoots(existing, boundary, releases, backups);
            CheckActive(existing, selected, revision);
            return;
        }
        RuntimeSelection.Write(Path.Combine(state, RetryFile), new Retry(3, intent, active, rollback,
            boundary.Id, releases?.Id, backups?.Id, selected.Id, revision));
    }

    private static void CheckRoots(Retry retry, WindowsRetentionTree boundary, WindowsRetentionTree? releases, WindowsRetentionTree? backups) {
        if (retry.State != boundary.Id || retry.Releases != releases?.Id || retry.Backups != backups?.Id)
            throw new IOException("Retention roots were replaced. Original retry intent was preserved.");
    }

    private static string Revision(WindowsRetentionTree active) {
        var revision = RuntimeSelection.Field(active.ReadJson("runtime.json"), "revision");
        if (revision is not { Length: 40 } || !revision.All(Uri.IsHexDigit))
            throw new IOException("The active runtime has no valid manifest revision; retention remains pending.");
        return revision.ToLowerInvariant();
    }

    private static void CheckActive(Retry retry, WindowsRetentionTree active, string revision) {
        if (retry.ActiveIdentity != active.Id || retry.ActiveRevision != revision)
            throw new IOException("The confirmed active runtime was replaced or its manifest revision changed; retention remains pending.");
    }

    internal static void Resume(string state) {
        try { Run(state); } catch (Exception error) when (IsCleanupError(error)) { Report(state, error); }
    }

    // Explicit sweep used by confirmation and the fixture. Restart never creates
    // a new intent for whatever directory happens to occupy an old pathname.
    internal static void Prune(string state, string active, RuntimeSelection.Rollback rollback) {
        try {
            using (var boundary = WindowsRetentionTree.Pin(state)) {
                if (boundary.ReadJson(RetryFile).ValueKind == JsonValueKind.Undefined)
                    Schedule(state, active, rollback, Guid.NewGuid().ToString());
            }
            Run(state);
        } catch (Exception error) when (IsCleanupError(error)) { Report(state, error); }
    }

    private static void Run(string state) {
        using var boundary = WindowsRetentionTree.Pin(state);
        var metadata = boundary.ReadJson(RetryFile, out var intentIdentity);
        if (metadata.ValueKind == JsonValueKind.Undefined) return;
        if (metadata.Deserialize<Retry>() is not { Version: 3, Active: not null, Rollback: not null, ActiveIdentity: not null, ActiveRevision: not null } retry)
            throw new IOException("Unsupported Windows retention retry record.");
        using var releases = boundary.ChildDirectory("releases", optional: true, share: 1);
        using var backups = boundary.ChildDirectory("backups", optional: true, share: 1);
        CheckRoots(retry, boundary, releases, backups);
        if (boundary.ReadJson(RuntimeSelection.Journal).ValueKind != JsonValueKind.Undefined)
            throw new IOException("Cleanup deferred for an unconfirmed native installation.");
        var retained = Recovery(boundary);
        var pointer = boundary.ReadJson("current.json");
        var success = boundary.ReadJson("last-success.json");
        if (RuntimeSelection.Field(pointer, "release") != retry.Active || RuntimeSelection.Field(success, "release") != retry.Active ||
            RuntimeSelection.Field(success, "previous") != retry.Rollback.Previous || RuntimeSelection.Field(success, "backup") != retry.Rollback.Backup)
            throw new IOException("Retention generation conflicts with confirmed controller state.");
        // Keep the selected directory available and fixed throughout both sweeps.
        // Missing/moved runtimes or missing/unreadable manifests retain the intent.
        using var active = WindowsRetentionTree.Pin(retry.Active, freeze: true);
        CheckActive(retry, active, Revision(active));
        var rollback = retry.Rollback;
        if (rollback.Previous != null || rollback.Backup != null) {
            if (rollback.Previous == null || rollback.Backup == null ||
                !HasKind(Path.Combine(rollback.Previous, "runtime.json"), 0) ||
                !RuntimeSelection.TrySnapshot(state, rollback.Backup, out var files) || !Maintenance.Matches(rollback.Backup, files))
                throw new IOException("Cleanup requires a verified rollback pair.");
        }
        retained.AddRange(new[] { retry.Active, rollback.Previous, rollback.Backup }.OfType<string>());
        retained.AddRange(rollback.Retain);
        retained.AddRange(RuntimeSelection.References(pointer));
        var paths = AliasPaths(retained);
        var plans = new List<(WindowsRetentionTree Root, List<WindowsRetentionTree.Entry> Protected)>();
        // Resolve and verify every required sidecar before deleting from either root.
        foreach (var root in new[] { releases, backups }.OfType<WindowsRetentionTree>()) {
            var entries = new List<WindowsRetentionTree.Entry>();
            foreach (var path in paths) {
                if (Member(root, path) is not { } name) continue;
                if (root.Protect(name) is { } entry) entries.Add(entry);
                if (root == backups && RequiredSnapshot(state, root, name) && root.Protect(name + ".native.json") is { } sidecar)
                    entries.Add(sidecar);
            }
            plans.Add((root, entries));
        }
        var complete = true;
        foreach (var (root, entries) in plans) {
            foreach (var name in root.Names()) {
                try {
                    if (root.ChildIdentity(name) is { } id && !root.IsProtected(name, id, entries)) root.Remove(name, entries);
                } catch (Exception error) when (IsCleanupError(error)) { complete = false; Report(state, error); }
            }
        }
        if (complete && intentIdentity != null) boundary.RemoveFile(RetryFile, intentIdentity);
    }

    private static string? Member(WindowsRetentionTree root, string path) {
        var prefix = Path.TrimEndingDirectorySeparator(LexicalPath(root.Path)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        // Text is only a candidate filter; case-distinct parents must have the
        // actual configured root identity before any child can be protected.
        try {
            using var referenceRoot = WindowsRetentionTree.Pin(path[..(prefix.Length - 1)]);
            if (referenceRoot.Id != root.Id) return null;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        return path[prefix.Length..].Split(Path.DirectorySeparatorChar)[0];
    }

    // Expand every intermediate link, rather than retaining only the first alias
    // and final target. Filesystem identities, not case folding/NFC, decide which
    // direct entries survive in a case-sensitive or Unicode-distinct NTFS tree.
    private static string[] AliasPaths(IEnumerable<string> references) {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(references.Select(LexicalPath));
        while (pending.TryDequeue(out var path)) {
            if (!visited.Add(path)) continue;
            if (visited.Count > 4096) throw new IOException("Recovery alias graph is too large.");
            var prefix = Path.GetPathRoot(path)!;
            var parts = path[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++) {
                prefix = Path.Combine(prefix, parts[i]);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(prefix); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { break; }
                if ((attributes & FileAttributes.ReparsePoint) == 0) continue;
                FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(prefix) : new FileInfo(prefix);
                var target = info.ResolveLinkTarget(false)?.FullName ?? throw new IOException("Unresolved recovery alias.");
                pending.Enqueue(LexicalPath(Path.Combine(new[] { target }.Concat(parts[(i + 1)..]).ToArray())));
                pending.Enqueue(prefix);
                break;
            }
            // Resolve also detects cyclic/broken intermediate reparse chains.
            visited.Add(WindowsRetentionTree.Resolve(path));
        }
        return visited.ToArray();
    }

    private static string LexicalPath(string path) {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + full[8..];
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full[4..] : full;
    }

    internal static bool Terminal(JsonElement journal) =>
        RuntimeSelection.Field(journal, "phase") is "succeeded" or "rolled-back" or "failed" or "cancelled";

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
