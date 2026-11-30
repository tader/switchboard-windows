using System.IO;
using System.Text.Json;
using Switchboard;

internal static class RuntimeRetentionChecks {
    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }

    private static string Folder(string state, string parent, string name) =>
        Directory.CreateDirectory(Path.Combine(state, parent, name)).FullName;

    private static string Prepared(string state, char revisionDigit, bool legacy = false) {
        var revision = new string(revisionDigit, 40);
        var path = Folder(state, "releases", legacy ? revision : $"{revision}-{Guid.NewGuid()}");
        File.WriteAllText(Path.Combine(path, ".prepared"), "");
        File.WriteAllText(Path.Combine(path, "runtime.json"), JsonSerializer.Serialize(
            new { origin = "tader/switchboard", platform = "win32", revision }));
        return path;
    }

    internal static void CheckPruning(string state) {
        var previous = Prepared(state, 'a', legacy: true);
        var active = Prepared(state, 'b');
        var old = Prepared(state, 'c');
        var oldCore = Prepared(state, 'd', legacy: true);
        var pendingDownload = Folder(state, "releases", $"{Guid.NewGuid()}.partial");
        var foreign = Folder(state, "releases", new string('e', 40));
        var invalid = Prepared(state, 'f');
        var manifest = Path.Combine(invalid, "runtime.json");
        var validManifest = File.ReadAllText(manifest);
        File.WriteAllText(manifest, "{");

        var previousSnapshot = Folder(state, "backups", Guid.NewGuid().ToString());
        var snapshotDb = Path.Combine(previousSnapshot, "switchboard.db");
        File.WriteAllText(snapshotDb, "data before the update");
        var oldSnapshot = Folder(state, "backups", Guid.NewGuid().ToString());
        var oldCoreSnapshot = Folder(state, "backups", new string('1', 32));
        File.WriteAllText(Path.Combine(oldCoreSnapshot, "switchboard.db"), "old core snapshot");
        var unrelated = Folder(state, "backups", new string('2', 32));
        var file = Path.Combine(state, "backups", Guid.NewGuid().ToString());
        File.WriteAllText(file, "unrelated file");
        var interruptedDeletion = Folder(state, "releases", $".obsolete-{new string('3', 40)}");

        var retention = new RuntimeRetention(previous, previousSnapshot);
        retention.Prune(state, active);
        Require(new[] { old, oldCore, oldSnapshot, oldCoreSnapshot, interruptedDeletion }.All(path => !Directory.Exists(path)),
            "Obsolete native, shared or interrupted cleanup artifacts remain.");
        Require(new[] { active, previous, pendingDownload, foreign, unrelated, invalid }.All(Directory.Exists) && File.Exists(file),
            "Cleanup removed a retained runtime, staging folder, unrelated artifact or unreadable release.");
        Require(File.ReadAllText(snapshotDb) == "data before the update", "Rollback snapshot was changed.");
        Require(File.Exists(Path.Combine(state, "runtime-cleanup.log")), "The cleanup failure was not logged.");

        File.WriteAllText(manifest, validManifest);
        retention.Prune(state, active);
        retention.Prune(state, active);
        Require(!Directory.Exists(invalid) && Directory.Exists(previous) && Directory.Exists(active) && File.Exists(snapshotDb),
            "Retry did not remove the remaining obsolete artifact while retaining rollback.");
    }

    internal static void CheckCommit(string state) {
        var previous = Prepared(state, 'a');
        var active = Prepared(state, 'b');
        var obsolete = Prepared(state, 'c');
        var snapshot = Folder(state, "backups", Guid.NewGuid().ToString());
        var obsoleteSnapshot = Folder(state, "backups", Guid.NewGuid().ToString());
        var journal = Path.Combine(state, "runtime-install.json");
        File.WriteAllText(journal, "{}");
        var current = new Settings { StatePath = state, RuntimePath = previous };
        var pending = new Settings { StatePath = state, RuntimePath = active };
        var retention = new RuntimeRetention(previous, snapshot);
        try {
            RuntimeInstaller.CommitSelection(current, pending, journal, retention, _ => throw new IOException("Fixture save failure"));
            throw new Exception("The settings failure was ignored.");
        } catch (IOException error) when (error.Message == "Fixture save failure") {}
        Require(File.Exists(journal) && new[] { previous, active, obsolete, snapshot, obsoleteSnapshot }.All(Directory.Exists),
            "A failed commit discarded artifacts or its recovery journal.");

        RuntimeInstaller.CommitSelection(current, pending, journal, retention, _ => {});
        using var selection = JsonDocument.Parse(File.ReadAllText(Path.Combine(state, "current.json")));
        Require(selection.RootElement.GetProperty("release").GetString() == active &&
            selection.RootElement.GetProperty("previous").GetString() == previous &&
            selection.RootElement.GetProperty("backup").GetString() == snapshot,
            "The committed selection did not record the rollback runtime and snapshot.");
        Require(!File.Exists(journal) && !Directory.Exists(obsolete) && !Directory.Exists(obsoleteSnapshot) &&
            new[] { previous, active, snapshot }.All(Directory.Exists), "Recovered commit did not apply retention.");
    }
}
