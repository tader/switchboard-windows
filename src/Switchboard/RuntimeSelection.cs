using System.IO;
using System.Text.Json;

namespace Switchboard;

// The native installer or the serving supervisor must hold the controller lease.
internal static class RuntimeSelection {
    internal const string Journal = "runtime-install.json";
    private const string LastSuccess = "last-success.json";
    internal record ConfirmationStamp(string Intent, string Selection, string? Success, string? CoreJournal);
    internal record ControllerBaseline(Guid IntentId, string? SourceSelection, string StagedSelection, string? Success, string? CoreJournal);
    internal record Pending(Settings Settings, Rollback? Rollback, string? Source, ControllerBaseline? Baseline);
    internal record Rollback(string? Previous, string? Backup, string[] Retain);
    private record Snapshot(string Kind, string Name, DateTime Created, Dictionary<string, string> Files);
    private const string SnapshotKind = "windows-settings-snapshot";

    internal static JsonElement Read(string file) {
        if (!RuntimeRetention.HasKind(file, 0)) {
            // Preserve metadata that exists but cannot be interpreted safely.
            if (Path.Exists(file)) throw new IOException("Unexpected updater metadata type.");
            return default;
        }
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new IOException("Invalid updater metadata.");
        return json.RootElement.Clone();
    }

    internal static string? Field(JsonElement document, string name) {
        if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty(name, out var value) ||
            value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new IOException("Invalid updater metadata field.");
        return value.GetString();
    }

    internal static IEnumerable<string> References(JsonElement document) =>
        new[] { "release", "previous", "target", "backup" }.Select(name => Field(document, name)).OfType<string>();

    internal static void EnsureData(Settings settings) {
        var state = settings.StatePath;
        if (RuntimeRetention.HasKind(settings.DataPath, FileAttributes.Directory)) {
            if (Path.Exists(Path.Combine(state, LastSuccess)) && !HasDatabase(settings.DataPath))
                throw new IOException("The confirmed Switchboard database is unavailable. Restore it before continuing.");
            if (HasDatabase(settings.DataPath)) RequireKey(settings.DataPath);
            Settings.PrivateFolder(settings.DataPath);
            return;
        }
        if (Path.Exists(settings.DataPath) || settings.Configured || settings.RuntimePath != null ||
            new[] { Journal, "current.json", LastSuccess }.Any(name => Path.Exists(Path.Combine(state, name))))
            throw new IOException("The existing Switchboard data folder is unavailable. Restore it before continuing.");
        Settings.PrivateFolder(settings.DataPath);
    }

    internal static Pending? ReadPending(Settings settings) {
        var intent = Read(Path.Combine(settings.StatePath, Journal));
        if (intent.ValueKind == JsonValueKind.Undefined) return null;
        var candidate = intent.Deserialize<Settings>() ?? throw new IOException("Invalid runtime installation journal.");
        var rollback = intent.TryGetProperty("rollback", out var saved) ? saved.Deserialize<Rollback>() : null;
        if (!Maintenance.Same(candidate.StatePath, settings.StatePath) || !Maintenance.Same(candidate.DataPath, settings.DataPath))
            throw new IOException("The pending runtime belongs to different data or updater folders.");
        var baseline = intent.TryGetProperty("controllerBaseline", out var stored)
            ? stored.Deserialize<ControllerBaseline>() : null;
        return new Pending(candidate, rollback, Field(intent, "source"), baseline);
    }

    internal static Rollback PrepareRollback(Settings settings) {
        if (ReadPending(settings) is { } pending) {
            ValidatePending(settings, pending);
            EnsureExpectedSelection(settings, pending, replacing: true);
            // A failed candidate can modify live data. Keep the snapshot from before that candidate.
            return pending.Rollback ?? throw new IOException("Confirm the existing pending runtime before replacing its legacy selection.");
        }
        var current = Read(Path.Combine(settings.StatePath, "current.json"));
        var confirmed = Read(Path.Combine(settings.StatePath, LastSuccess));
        // A confirmed API generation is authoritative when an older manager's
        // Settings fallback is stale and current.json has been lost.
        var selected = Field(current, "release");
        var confirmedRelease = Field(confirmed, "release");
        if (selected != null && confirmedRelease != null &&
            WindowsRetentionTree.Resolve(selected) != WindowsRetentionTree.Resolve(confirmedRelease))
            throw new IOException("The current pointer conflicts with the confirmed runtime. Preserve both for recovery.");
        var previous = selected ?? confirmedRelease ?? settings.RuntimePath;
        if (previous == null) {
            if (confirmed.ValueKind != JsonValueKind.Undefined)
                throw new IOException("The existing runtime selection is unavailable. Preserve it for recovery.");
            return new Rollback(null, null, []);
        }
        if (!HasDatabase(settings.DataPath))
            throw new IOException("The existing Switchboard database is unavailable. Restore it before updating.");
        RequireKey(settings.DataPath);
        if (!RuntimeRetention.HasKind(Path.Combine(previous, "runtime.json"), 0))
            throw new IOException("The previous runtime is unavailable. Restore it before updating.");

        if (current.ValueKind == JsonValueKind.Undefined && Field(confirmed, "release") != null) {
            // Repair the authoritative pointer before PreviewLifecycle or Stage can
            // consult the stale Settings fallback. Both leases are held here.
            Write(Path.Combine(settings.StatePath, "current.json"), new { release = previous });
            current = Read(Path.Combine(settings.StatePath, "current.json"));
        }

        // Preserve conflicting legacy references through the first successful reconciliation.
        var recorded = Field(confirmed, "release");
        var retain = References(current).Where(path => !Maintenance.Same(path, previous));
        if (recorded != null && !Maintenance.Same(recorded, previous)) retain = retain.Concat(References(confirmed));

        var root = Path.Combine(settings.StatePath, "backups");
        if (Path.Exists(root) && !RuntimeRetention.HasKind(root, FileAttributes.Directory))
            throw new IOException("The backup folder is unavailable.");
        var backup = Path.Combine(root, Guid.NewGuid().ToString());
        RuntimeInstaller.Copy(settings.DataPath, backup);
        var files = Maintenance.Inventory(backup);
        if (files.Count == 0 || !Maintenance.Matches(settings.DataPath, files))
            throw new IOException("The existing data snapshot could not be verified.");
        Write(Path.Combine(settings.StatePath, "backups", Path.GetFileName(backup) + ".native.json"),
            new Snapshot(SnapshotKind, Path.GetFileName(backup), Directory.GetCreationTimeUtc(backup), files));
        return new Rollback(previous, backup, retain.Distinct(StringComparer.Ordinal).ToArray());
    }

    internal static void Stage(Settings settings, string runtime, Rollback rollback, Action<Settings>? saveSettings) {
        if (ReadPending(settings) is { } interrupted)
            EnsureExpectedSelection(settings, interrupted, replacing: true);
        var pending = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        pending.RuntimePath = runtime;
        pending.Configured = true;
        var source = PreviewLifecycle.SelectedRuntime(settings);
        var state = settings.StatePath;
        var pointer = Read(Path.Combine(state, "current.json"));
        var baseline = new ControllerBaseline(Guid.NewGuid(), Raw(pointer), PreviewLifecycle.SelectionJson(runtime, pointer),
            Raw(Read(Path.Combine(state, LastSuccess))), Raw(Read(Path.Combine(state, "journal.json"))));
        var intent = JsonSerializer.SerializeToNode(pending)!.AsObject();
        intent["source"] = source;
        intent["rollback"] = JsonSerializer.SerializeToNode(rollback);
        intent["controllerBaseline"] = JsonSerializer.SerializeToNode(baseline);
        Settings.Atomic(Path.Combine(state, Journal), intent.ToJsonString());
        Select(settings, new Pending(pending, rollback, source, baseline), saveSettings);
    }

    internal static void ValidatePending(Settings settings, Pending pending) {
        EnsureData(settings);
        var runtime = pending.Settings.RuntimePath;
        if (runtime == null || !RuntimeRetention.HasKind(Path.Combine(runtime, "runtime.json"), 0))
            throw new IOException("The pending runtime is unavailable. Preserve the installation for recovery.");
        if (pending.Rollback is not { } rollback) {
            // Legacy Settings journals did not attest a verified rollback pair. Keep their existing metadata.
            return;
        }
        if (rollback.Previous == null && rollback.Backup == null) return;
        if (!HasDatabase(settings.DataPath))
            throw new IOException("The existing Switchboard database is unavailable. Restore it before continuing.");
        if (rollback.Previous == null || rollback.Backup == null ||
            !RuntimeRetention.HasKind(Path.Combine(rollback.Previous, "runtime.json"), 0) ||
            !TrySnapshot(settings.StatePath, rollback.Backup, out var files) ||
            !Maintenance.Matches(rollback.Backup, files))
            throw new IOException("The pending rollback runtime or verified snapshot is unavailable. Restore it before continuing.");
        var liveKey = RequireKey(settings.DataPath);
        if (liveKey != null && liveKey != RequireKey(rollback.Backup))
            throw new IOException("The rollback snapshot does not contain the active encryption key. Preserve it for recovery.");
    }

    private static string? RequireKey(string data) {
        var external = Environment.GetEnvironmentVariable("SWITCHBOARD_SECRET_KEY")
            ?? Environment.GetEnvironmentVariable("HUB_SECRET_KEY");
        if (!string.IsNullOrEmpty(external)) return null;
        var path = Path.Combine(data, "secret.key");
        if (!RuntimeRetention.HasKind(path, 0))
            throw new IOException("The Switchboard encryption key (secret.key) is unavailable. Restore it before continuing.");
        var value = File.ReadAllText(path).Trim();
        if (value.Length != 64 || !value.All(Uri.IsHexDigit))
            throw new IOException("The Switchboard encryption key (secret.key) is invalid. Restore it before continuing.");
        return value.ToUpperInvariant();
    }

    private static bool HasDatabase(string data) => new[] { "switchboard.db", "hub.db" }
        .Any(name => RuntimeRetention.HasKind(Path.Combine(data, name), 0));

    internal static bool TrySnapshot(string state, string path, out Dictionary<string, string> files) {
        files = new();
        var root = Path.Combine(state, "backups");
        var name = Path.GetFileName(path);
        if (!Guid.TryParseExact(name, "D", out _) || !Maintenance.Same(Path.Combine(root, name), path) ||
            !RuntimeRetention.HasKind(root, FileAttributes.Directory) ||
            !RuntimeRetention.HasKind(path, FileAttributes.Directory)) return false;
        var record = Read(Path.Combine(root, name + ".native.json"));
        if (record.ValueKind != JsonValueKind.Object || record.Deserialize<Snapshot>() is not { } snapshot ||
            snapshot.Kind != SnapshotKind || snapshot.Name != name ||
            snapshot.Created != Directory.GetCreationTimeUtc(path) || snapshot.Files is not { Count: > 0 }) return false;
        files = snapshot.Files;
        return true;
    }

    internal static void RemoveSnapshotSidecar(string root, string name, DateTime created) {
        var file = Path.Combine(root, name + ".native.json");
        var record = Read(file);
        if (record.ValueKind == JsonValueKind.Object && record.Deserialize<Snapshot>() is { } snapshot &&
            snapshot.Kind == SnapshotKind && snapshot.Name == name && snapshot.Created == created)
            File.Delete(file);
    }

    internal static void Select(Settings settings, Pending pending, Action<Settings>? saveSettings) {
        ValidatePending(settings, pending);
        var selected = EnsureExpectedSelection(settings, pending);
        if (selected == null || !Maintenance.Same(selected, pending.Settings.RuntimePath!) ||
            !Path.Exists(Path.Combine(settings.StatePath, "current.json")))
            PreviewLifecycle.RecoverSelection(settings, pending.Settings);
        saveSettings?.Invoke(pending.Settings);
    }

    private static string? EnsureExpectedSelection(Settings settings, Pending pending, bool replacing = false) {
        if (pending.Baseline is not { IntentId: var id, StagedSelection: not null } baseline || id == Guid.Empty)
            throw new IOException("The pending installation has no controller baseline. Preserve its files and reconcile the selection before retrying.");

        var state = settings.StatePath;
        var pointer = Read(Path.Combine(state, "current.json"));
        var success = Read(Path.Combine(state, LastSuccess));
        var core = Read(Path.Combine(state, "journal.json"));
        var rawPointer = Raw(pointer);
        var selected = Field(pointer, "release") ?? settings.RuntimePath;
        var candidate = pending.Settings.RuntimePath;
        var isCandidate = selected != null && candidate != null && Maintenance.Same(selected, candidate);
        var isSource = selected == null ? pending.Source == null :
            pending.Source != null && Maintenance.Same(selected, pending.Source);
        var ownCommit = isCandidate && pending.Rollback is { } rollback &&
            Field(success, "settingsIntentId") == id.ToString("D") &&
            Field(success, "release") == candidate && Field(success, "previous") == rollback.Previous &&
            Field(success, "backup") == rollback.Backup;
        var matchesPointer = (isSource && rawPointer == baseline.SourceSelection) ||
            (isCandidate && rawPointer == baseline.StagedSelection) ||
            (ownCommit && rawPointer == PreviewLifecycle.SelectionJson(candidate!, default));

        if (Raw(core) != baseline.CoreJournal || !matchesPointer || (Raw(success) != baseline.Success && !ownCommit))
            throw new IOException("The controller state conflicts with a pending install. Preserve both for recovery.");
        if (replacing && ownCommit)
            throw new IOException("Finish confirming the committed runtime before replacing it. The rollback state was preserved.");
        return selected;
    }

    private static string? Raw(JsonElement metadata) =>
        metadata.ValueKind == JsonValueKind.Undefined ? null : metadata.GetRawText();

    private static ConfirmationStamp ReadConfirmationStamp(string state) {
        string? ReadText(string name) {
            var metadata = Read(Path.Combine(state, name));
            return metadata.ValueKind == JsonValueKind.Undefined ? null : metadata.GetRawText();
        }
        return new ConfirmationStamp(
            ReadText(Journal) ?? throw new IOException("The runtime installation journal is unavailable."),
            ReadText("current.json") ?? throw new IOException("The runtime selection is unavailable."),
            ReadText(LastSuccess), ReadText("journal.json"));
    }

    internal static ConfirmationStamp CaptureConfirmation(Settings settings, string runtime) {
        ValidateConfirmation(settings, runtime);
        return ReadConfirmationStamp(settings.StatePath);
    }

    private static Pending ValidateConfirmation(Settings settings, string runtime) {
        var pending = ReadPending(settings) ?? throw new IOException("The runtime installation journal disappeared before confirmation.");
        ValidatePending(settings, pending);
        EnsureExpectedSelection(settings, pending);
        var core = Read(Path.Combine(settings.StatePath, "journal.json"));
        if (core.ValueKind != JsonValueKind.Undefined && !RuntimeRetention.Terminal(core))
            throw new IOException("Resolve the controller recovery journal before confirming the runtime.");
        var selected = Field(Read(Path.Combine(settings.StatePath, "current.json")), "release");
        if (selected == null || !Maintenance.Same(selected, runtime) || !Maintenance.Same(pending.Settings.RuntimePath!, runtime))
            throw new IOException("The runtime selection changed before startup confirmation.");
        return pending;
    }

    internal static void Confirm(Settings settings, string runtime, ConfirmationStamp? expected = null) {
        if (expected != null && expected != ReadConfirmationStamp(settings.StatePath))
            throw new IOException("Updater state changed while the runtime was serving. The pending rollback state was preserved.");
        var pending = ValidateConfirmation(settings, runtime);
        RuntimeRetention.ValidateRecovery(settings.StatePath);
        if (pending.Rollback is { } rollback) {
            var pointer = Path.Combine(settings.StatePath, "current.json");
            var selection = Read(pointer);
            var retain = rollback.Retain.Concat(References(selection)).Distinct(StringComparer.Ordinal).ToArray();
            rollback = rollback with { Retain = retain };
            RuntimeRetention.Schedule(settings.StatePath, runtime, rollback, pending.Baseline!.IntentId.ToString("D"));
            Write(Path.Combine(settings.StatePath, LastSuccess), new {
                release = runtime, previous = rollback.Previous, backup = rollback.Backup,
                settingsIntentId = pending.Baseline!.IntentId.ToString("D"),
                completedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            if (Field(selection, "previous") != null || Field(selection, "backup") != null)
                Write(pointer, new { release = runtime });
            File.Delete(Path.Combine(settings.StatePath, Journal));
            RuntimeRetention.Prune(settings.StatePath, runtime, rollback);
        } else {
            File.Delete(Path.Combine(settings.StatePath, Journal));
        }
    }

    internal static void Write<T>(string path, T data) => Settings.Atomic(path, JsonSerializer.Serialize(data));
}
