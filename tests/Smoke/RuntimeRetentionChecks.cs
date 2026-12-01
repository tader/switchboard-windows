using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Switchboard;

internal static class RuntimeRetentionChecks {
    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }

    private static string Folder(string root, string name) =>
        Directory.CreateDirectory(Path.Combine(root, name)).FullName;

    private static string Prepared(string state, char digit, bool api = false) {
        var revision = new string(digit, 40);
        var path = Folder(Folder(state, "releases"), api ? revision : $"{revision}-{Guid.NewGuid()}");
        File.WriteAllText(Path.Combine(path, ".prepared"), "");
        RuntimeSelection.Write(Path.Combine(path, "runtime.json"), new { origin = "tader/switchboard", platform = "win32", revision });
        return path;
    }

    private const string FixtureSecret = "synthetic retained credential";

    private static void WriteKey(string data) =>
        File.WriteAllText(Path.Combine(data, "secret.key"), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    private static AesGcm OpenKey(string data) =>
        new(Convert.FromHexString(File.ReadAllText(Path.Combine(data, "secret.key"))), 16);

    private static void WriteEncryptedFixture(string data) {
        using var key = OpenKey(data);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(FixtureSecret);
        var envelope = new byte[12 + 16 + plaintext.Length];
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        key.Encrypt(envelope.AsSpan(0, 12), plaintext, envelope.AsSpan(28), envelope.AsSpan(12, 16));
        File.WriteAllText(Path.Combine(data, "fixture.enc"), Convert.ToBase64String(envelope));
    }

    private static string? DecryptFixture(string data) {
        using var key = OpenKey(data);
        var envelope = Convert.FromBase64String(File.ReadAllText(Path.Combine(data, "fixture.enc")));
        var plaintext = new byte[envelope.Length - 28];
        key.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), plaintext);
        return JsonSerializer.Deserialize<string>(plaintext);
    }

    private static Settings Fixture(string root, string? previous) {
        var state = Folder(root, "state");
        var data = Folder(root, "data");
        File.WriteAllText(Path.Combine(data, "switchboard.db"), "database");
        WriteKey(data);
        WriteEncryptedFixture(data);
        File.WriteAllText(Path.Combine(Folder(data, "browser-profile"), "profile"), "profile");
        return new Settings { DataPath = data, StatePath = state, RuntimePath = previous, Configured = previous != null };
    }

    private static void Leased(Settings settings, Action action) {
        using var controller = RuntimeInstaller.Lease(Path.Combine(settings.StatePath, "controller-lease.db"));
        using var server = RuntimeInstaller.Lease(Path.Combine(settings.DataPath, ".server-lease.db"));
        action();
    }

    private static string Success(Settings settings) => Path.Combine(settings.StatePath, "last-success.json");

    private static void ApiUpgrade(Settings settings, string previous, string release, char idDigit) {
        // Materialize the shared controller's durable records and snapshot layout.
        var id = new string(idDigit, 32);
        var snapshot = Path.Combine(settings.StatePath, "backups", id);
        RuntimeSelection.Write(Path.Combine(settings.DataPath, "update-control.json"), new { job = new { id, state = "succeeded" } });
        RuntimeInstaller.Copy(settings.DataPath, snapshot);
        var job = new { job = new { id }, phase = "succeeded", previous, target = release, backup = snapshot };
        RuntimeSelection.Write(Path.Combine(Folder(settings.StatePath, "history"), id + ".json"), job);
        RuntimeSelection.Write(Path.Combine(settings.StatePath, "journal.json"), job);
        RuntimeSelection.Write(Path.Combine(settings.StatePath, "current.json"), new { release });
        RuntimeSelection.Write(Success(settings), new { jobId = id, release, previous, backup = snapshot });
    }

    private static string Restore(Settings settings, string expected, string root) {
        var record = RuntimeSelection.Read(Success(settings));
        var previous = RuntimeSelection.Field(record, "previous");
        Require(previous == expected && File.Exists(Path.Combine(previous!, "runtime.json")), "Rollback runtime is missing.");
        var backup = RuntimeSelection.Field(record, "backup")!;
        var destination = Path.Combine(root, Guid.NewGuid().ToString());
        RuntimeInstaller.Copy(backup, destination);
        Require(File.ReadAllText(Path.Combine(destination, "switchboard.db")) == "database" &&
            DecryptFixture(destination) == FixtureSecret &&
            File.ReadAllText(Path.Combine(destination, "browser-profile", "profile")) == "profile",
            "The recorded snapshot did not restore its database, key and profile.");
        return backup;
    }

    internal static void CheckPruning(string root) {
        var state = Folder(root, "state");
        var initial = Prepared(state, 'a');
        var api = Prepared(state, 'b', api: true);
        var native = Prepared(state, 'c');
        var settings = Fixture(root, initial);
        var backups = Folder(state, "backups");
        var releases = Path.Combine(state, "releases");
        var ambiguousGuid = Folder(backups, Guid.NewGuid().ToString());
        var ambiguousLegacy = Folder(backups, new string('7', 32));
        File.WriteAllText(Path.Combine(ambiguousLegacy, "switchboard.db"), "manual export");
        RuntimeSelection.Write(Path.Combine(Folder(state, "history"), new string('7', 32) + ".json"),
            new { job = new { id = new string('7', 32) }, phase = "succeeded", backup = ambiguousLegacy });
        var fakeTombstone = Folder(releases, ".settings-retired-" + Guid.NewGuid().ToString("N"));
        Folder(fakeTombstone, "payload");
        var old = Prepared(state, 'f');
        var locked = Path.Combine(old, "locked.txt");
        File.WriteAllText(locked, "locked");
        Leased(settings, () => ApiUpgrade(settings, initial, api, '1'));
        var keyFile = Path.Combine(settings.DataPath, "secret.key");
        var key = File.ReadAllText(keyFile);
        var priorSuccess = File.ReadAllText(Success(settings));
        File.Delete(keyFile);
        try {
            Leased(settings, () => RuntimeSelection.PrepareRollback(settings));
            throw new Exception("Preparation accepted an existing database without secret.key.");
        } catch (IOException error) when (error.Message.Contains("secret.key")) {}
        Require(!File.Exists(keyFile) && File.ReadAllText(Success(settings)) == priorSuccess,
            "A missing key changed the prior confirmed rollback record.");
        Restore(settings, initial, root);
        File.WriteAllText(keyFile, key);

        string apiBackup = "";
        string nativeBackup = "";
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            apiBackup = Restore(settings, initial, root);
            Leased(settings, () => {
                RuntimeSelection.Stage(settings, native, RuntimeSelection.PrepareRollback(settings), null);
                RuntimeSelection.Confirm(settings, native);
            });
            nativeBackup = Restore(settings, api, root);
            Require(!Directory.Exists(apiBackup) && !Directory.Exists(initial), "Superseded API artifacts remain.");
            Require(File.Exists(Path.Combine(state, "runtime-cleanup.log")), "The sharing violation was not reported.");
        }

        var secondApi = Prepared(state, 'd', api: true);
        Leased(settings, () => ApiUpgrade(settings, native, secondApi, '2'));
        var secondApiBackup = Restore(settings, native, root);
        // Use a conflicting legacy pointer field and an unresolved history entry.
        var final = Prepared(state, 'e');
        var unresolved = Prepared(state, '9');
        RuntimeSelection.Write(Path.Combine(state, "current.json"), new { release = secondApi, previous = unresolved });
        RuntimeSelection.Write(Path.Combine(state, "history", "unresolved.json"), new { phase = "recovery-required", backup = nativeBackup });
        Leased(settings, () => {
            RuntimeSelection.Stage(settings, final, RuntimeSelection.PrepareRollback(settings), null);
            RuntimeSelection.Confirm(settings, final);
        });
        Restore(settings, secondApi, root);
        Require(!Directory.Exists(secondApiBackup) && !Directory.Exists(native) && !Directory.Exists(old) &&
            !Directory.EnumerateDirectories(releases, ".settings-retired-*").Any(path => path != fakeTombstone),
            "Cleanup failed to retry the Windows sharing violation.");
        Require(new[] { ambiguousGuid, ambiguousLegacy, fakeTombstone }.All(path => !Directory.Exists(path)),
            "Receiptless backups or unknown retired entries survived.");
        Require(new[] { unresolved, nativeBackup, secondApi, final }.All(Directory.Exists),
            "Cleanup removed a retained runtime or unresolved recovery reference.");
    }

    private sealed class InterruptedSweep : Exception {}

    internal static void Junction(string path, string target) {
        using var command = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{path}\" \"{target}\"") {
            UseShellExecute = false, CreateNoWindow = true
        })!;
        command.WaitForExit();
        Require(command.ExitCode == 0, "Could not create junction fixture.");
    }

    internal static void CheckDirectoryBoundary(string root) {
        var state = Folder(root, "state");
        var previous = Prepared(state, 'a');
        var active = Prepared(state, 'b');
        var settings = Fixture(root, previous);
        var releases = Path.Combine(state, "releases");
        var backups = Folder(state, "backups");
        var outside = Folder(root, "outside");
        var sentinel = Path.Combine(outside, "sentinel");
        File.WriteAllText(sentinel, "external bytes");
        var sibling = Folder(state, "sibling");
        File.WriteAllText(Path.Combine(sibling, "sentinel"), "state sibling");
        var staging = Folder(state, ".runtime-staging");
        File.WriteAllText(Path.Combine(staging, "in-flight.partial"), "concurrent download");
        RuntimeSelection.Rollback rollback = null!;
        Leased(settings, () => {
            rollback = RuntimeSelection.PrepareRollback(settings);
            RuntimeSelection.Stage(settings, active, rollback, null);
            RuntimeSelection.Confirm(settings, active);
        });
        void Sweep() => Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
        var loose = Path.Combine(backups, ".unknown");
        File.WriteAllText(loose, "receiptless bytes");
        File.WriteAllText(@"\\?\" + Path.Combine(backups, "receiptless."), "literal dotted name");
        File.WriteAllText(@"\\?\" + Path.Combine(backups, "AUX"), "literal device name");
        var dotted = Folder(@"\\?\" + backups, "dotted.");
        File.WriteAllText(Path.Combine(dotted, "payload"), "literal directory name");
        var manual = Folder(backups, "manual-copy");
        RuntimeInstaller.Copy(rollback.Backup!, manual);
        var abandoned = Folder(releases, "abandoned.partial");
        File.WriteAllText(Path.Combine(abandoned, "payload"), "stale transfer");
        Junction(Path.Combine(abandoned, "nested"), outside);
        Junction(Path.Combine(releases, "external-link"), outside);
        var missing = Folder(root, "missing");
        Junction(Path.Combine(backups, "dangling"), missing);
        Directory.Delete(missing);
        var replacement = Folder(releases, "replacement");
        WindowsRetentionTree.BeforeOpen = path => {
            if (path != replacement) return;
            Directory.Delete(path);
            Junction(path, outside);
        };
        try { Sweep(); } finally { WindowsRetentionTree.BeforeOpen = null; }
        Require(Directory.GetFileSystemEntries(releases).Select(Path.GetFileName).Order().SequenceEqual(
            new[] { Path.GetFileName(previous), Path.GetFileName(active) }.Order()), "Unexpected release survivors.");
        Require(Directory.GetFileSystemEntries(backups).Select(Path.GetFileName).Order().SequenceEqual(
            new[] { Path.GetFileName(rollback.Backup!), Path.GetFileName(rollback.Backup!) + ".native.json" }.Order()),
            "Unexpected backup survivors or retained snapshot sidecar missing.");
        Require(File.ReadAllText(sentinel) == "external bytes" && File.Exists(Path.Combine(sibling, "sentinel")) &&
            File.Exists(Path.Combine(staging, "in-flight.partial")), "Sweep crossed its storage boundary.");
        Restore(settings, previous, root);

        // Stop inside one payload. A new recovery record must protect its remaining
        // bytes when the next process recomputes the protected set.
        var interrupted = Folder(backups, "interrupted");
        File.WriteAllText(Path.Combine(interrupted, "first"), "first");
        File.WriteAllText(Path.Combine(interrupted, "remaining"), "remaining");
        WindowsRetentionTree.Removed = path => {
            if (Path.GetDirectoryName(path) == interrupted) throw new InterruptedSweep();
        };
        try { Sweep(); throw new Exception("Sweep did not interrupt."); }
        catch (InterruptedSweep) {}
        finally { WindowsRetentionTree.Removed = null; }
        var remaining = Directory.GetFiles(interrupted).Single();
        var recovery = Path.Combine(Folder(state, "history"), "recovery.json");
        RuntimeSelection.Write(recovery, new { phase = "recovery-required", backup = interrupted });
        using (var restarted = new Manager(settings, _ => {})) {}
        Require(File.Exists(remaining), "Retry ignored a newly published recovery reference.");
        File.Delete(recovery);
        using (var restarted = new Manager(settings, _ => {})) {}
        Sweep();
        Require(!Directory.Exists(interrupted), "Interrupted sweep did not finish on retry.");

        var recoveryTarget = Folder(releases, "recovery-target");
        File.WriteAllText(Path.Combine(recoveryTarget, "payload"), "recovery");
        var alias = Path.Combine(backups, "recovery-alias");
        Junction(alias, recoveryTarget);
        RuntimeSelection.Write(recovery, new { phase = "recovery-required", target = Path.Combine(alias, "payload") });
        Sweep();
        Require(File.ReadAllText(Path.Combine(alias, "payload")) == "recovery" && Directory.Exists(recoveryTarget),
            "Recovery alias or its resolved target was removed.");
        File.Delete(recovery);
        Sweep();
        Require(!Directory.Exists(alias) && !Directory.Exists(recoveryTarget), "Resolved recovery entries remained after release.");
        var deferred = Path.Combine(releases, "defer-unreadable-state");
        File.WriteAllText(deferred, "preserve");
        File.WriteAllText(recovery, "invalid JSON");
        Sweep();
        Require(File.Exists(deferred), "Unreadable recovery metadata allowed cleanup.");
        File.Delete(recovery);
        Sweep();
        Require(!File.Exists(deferred), "Cleanup did not resume after metadata repair.");

        // Linked roots are skipped. Pinning also prevents a concurrent rename of
        // an actual root while enumeration/removal is in progress.
        var moved = backups + "-offline";
        Directory.Move(backups, moved);
        Junction(backups, outside);
        try { Sweep(); Require(File.ReadAllText(sentinel) == "external bytes", "Linked root was followed."); }
        finally { Directory.Delete(backups); Directory.Move(moved, backups); }
        using (var pinned = WindowsRetentionTree.Pin(state)) {
            using var pinnedRoot = pinned.ChildDirectory("releases");
            try { Directory.Move(releases, releases + "-replaced"); throw new Exception("Pinned root was renamed."); }
            catch (IOException) {}
        }
        Sweep();
        Restore(settings, previous, root);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectoryForMutation(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    internal static void CheckReviewRegressions(string root) {
        var state = Folder(root, "state");
        using (var command = Process.Start(new ProcessStartInfo("fsutil.exe", $"file setCaseSensitiveInfo \"{state}\" enable") { UseShellExecute = false, CreateNoWindow = true })!) {
            command.WaitForExit(); Require(command.ExitCode == 0, "Could not enable case-sensitive state fixture.");
        }
        var releases = Folder(state, "releases");
        // Case-sensitive NTFS directories contain distinct identities for these names.
        using (var command = Process.Start(new ProcessStartInfo("fsutil.exe", $"file setCaseSensitiveInfo \"{releases}\" enable") { UseShellExecute = false, CreateNoWindow = true })!) {
            command.WaitForExit(); Require(command.ExitCode == 0, "Could not enable case-sensitive NTFS fixture.");
        }
        var previous = Prepared(state, 'a');
        var active = Prepared(state, 'b');
        var settings = Fixture(root, previous);
        RuntimeSelection.Write(Success(settings), new { release = previous, previous = (string?)null, backup = (string?)null });
        RuntimeSelection.Rollback rollback = null!;
        Leased(settings, () => {
            rollback = RuntimeSelection.PrepareRollback(settings);
            RuntimeSelection.Stage(settings, active, rollback, null);
        });
        var pending = Path.Combine(state, RuntimeSelection.Journal);
        var intent = File.ReadAllText(pending);
        var oldSuccess = File.Exists(Success(settings)) ? File.ReadAllText(Success(settings)) : null;
        var history = Folder(state, "history");
        var invalid = Path.Combine(history, "invalid.json");
        File.WriteAllText(invalid, "invalid JSON");
        try { Leased(settings, () => RuntimeSelection.Confirm(settings, active)); throw new Exception("Invalid recovery history was accepted."); }
        catch (JsonException) {}
        Require(File.ReadAllText(pending) == intent && (File.Exists(Success(settings)) ? File.ReadAllText(Success(settings)) : null) == oldSuccess,
            "Recovery validation changed the pending intent or prior success record.");
        File.Delete(invalid);
        var unreadableSnapshot = Folder(Path.Combine(state, "backups"), Guid.NewGuid().ToString());
        File.WriteAllText(Path.Combine(unreadableSnapshot, "payload"), "recovery bytes");
        var requiredSidecar = unreadableSnapshot + ".native.json";
        File.WriteAllText(requiredSidecar, "invalid JSON");
        RuntimeSelection.Write(invalid, new { phase = "recovery-required", backup = unreadableSnapshot });
        try { Leased(settings, () => RuntimeSelection.Confirm(settings, active)); throw new Exception("Invalid required native metadata was accepted."); }
        catch (JsonException) {}
        Require(File.ReadAllText(pending) == intent && File.ReadAllText(Success(settings)) == oldSuccess,
            "Required native recovery validation changed prior success or the pending intent.");
        File.Delete(invalid); File.Delete(requiredSidecar);
        var retry = Path.Combine(state, RuntimeRetention.RetryFile);
        Directory.CreateDirectory(retry);
        try { Leased(settings, () => RuntimeSelection.Confirm(settings, active)); throw new Exception("Unwritable retry intent was accepted."); }
        catch (IOException) {}
        Require(File.ReadAllText(pending) == intent && File.ReadAllText(Success(settings)) == oldSuccess, "Failed retry persistence cleared the pending install.");
        Directory.Delete(retry);
        Leased(settings, () => RuntimeSelection.Confirm(settings, active));
        Require(!File.Exists(retry), "Completed cleanup did not retire its retry intent.");

        var backups = Path.Combine(state, "backups");
        var locked = Path.Combine(backups, "locked");
        File.WriteAllText(locked, "retry without another install");
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
            Require(File.Exists(retry), "Locked cleanup lost its original retry intent.");
            var savedRetry = File.ReadAllText(retry);
            var savedRoot = releases + "-original";
            Directory.Move(releases, savedRoot);
            Directory.CreateDirectory(releases);
            var replacement = Path.Combine(releases, "replacement-sentinel");
            File.WriteAllText(replacement, "replacement");
            using (var restarted = new Manager(settings, _ => {})) {}
            Require(File.ReadAllText(replacement) == "replacement" && File.ReadAllText(retry) == savedRetry,
                "Restart swept substituted roots or discarded original identities.");
            Directory.Delete(releases, true); Directory.Move(savedRoot, releases);
        }
        var core = Path.Combine(state, "journal.json");
        RuntimeSelection.Write(core, new { phase = "applying", target = active, previous });
        using (var restarted = new Manager(settings, _ => {})) {}
        Require(File.Exists(locked) && File.Exists(retry), "Replay swept during an active API update.");
        File.Delete(core);
        using (var restarted = new Manager(settings, _ => {})) {}
        Require(!File.Exists(locked) && !File.Exists(retry), "Original-root retry required another install.");

        string snapshot = "";
        Leased(settings, () => snapshot = RuntimeSelection.PrepareRollback(settings).Backup!);
        var middle = Path.Combine(backups, "middle");
        var first = Path.Combine(releases, "first");
        Junction(middle, snapshot); Junction(first, middle);
        var recovery = Path.Combine(history, "recovery.json");
        RuntimeSelection.Write(recovery, new { phase = "recovery-required", backup = first });
        var decoy = active + ".native.json"; File.WriteAllText(decoy, "not a snapshot sidecar");
        var distinctRoot = Folder(state, "Releases");
        var outsideReference = Folder(distinctRoot, "inside");
        File.WriteAllText(Path.Combine(outsideReference, "sentinel"), "outside literal releases root");
        Folder(releases, "inside");
        RuntimeSelection.Write(Path.Combine(history, "root-case.json"), new { phase = "recovery-required", target = outsideReference });
        var composed = Folder(releases, "é");
        var decomposed = Folder(releases, "e\u0301");
        RuntimeSelection.Write(Path.Combine(history, "unicode.json"), new { phase = "recovery-required", target = composed });
        var readOnly = Path.Combine(backups, "readonly"); File.WriteAllText(readOnly, "obsolete"); File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var mutationChecked = false;
        WindowsRetentionTree.Enumerated = path => {
            if (path != releases) return;
            using var mutation = OpenDirectoryForMutation(path, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            Require(mutation.IsInvalid && System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 32,
                "A directory pinned for enumeration allowed a write handle for an in-place reparse change.");
            mutationChecked = true;
        };
        var aliasLock = Path.Combine(backups, "alias-locked"); File.WriteAllText(aliasLock, "retry aliases");
        using (File.Open(aliasLock, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            try { Leased(settings, () => RuntimeRetention.Prune(state, active, rollback)); }
            finally { WindowsRetentionTree.Enumerated = null; }
        }
        using (var restarted = new Manager(settings, _ => {})) {}
        Require(!File.Exists(retry) && !File.Exists(aliasLock), "Alias retry did not retire its intent.");
        Require(mutationChecked, "No handle-relative enumeration was exercised.");
        Require(File.ReadAllText(Path.Combine(first, "switchboard.db")) == "database" &&
            RuntimeSelection.TrySnapshot(state, snapshot, out _), "Chained recovery alias or resolved native sidecar was lost.");
        Require(!Directory.Exists(Path.Combine(releases, "inside")) && File.ReadAllText(Path.Combine(outsideReference, "sentinel")) == "outside literal releases root",
            "Case-distinct roots were conflated or the literal sweep boundary was crossed.");
        Require(!File.Exists(decoy) && Directory.Exists(composed) && !Directory.Exists(decomposed) && !File.Exists(readOnly),
            "Distinct Unicode names, decoy sidecars or obsolete read-only files survived.");

        var upper = Folder(releases, "Case"); var lower = Folder(releases, "case");
        RuntimeSelection.Write(Path.Combine(history, "case.json"), new { phase = "recovery-required", target = upper });
        Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
        Require(Directory.Exists(upper) && !Directory.Exists(lower), "Distinct case-sensitive NTFS sibling was retained.");
        File.Delete(recovery);
        Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
        Require(!Directory.Exists(first) && !Directory.Exists(middle), "Unreferenced recovery alias chain survived.");
        Require(Directory.GetFileSystemEntries(backups).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal).SetEquals(
            new[] { Path.GetFileName(rollback.Backup!), Path.GetFileName(rollback.Backup!) + ".native.json" }), "Review fixture backup survivors are not exact.");
        Require(Directory.GetFileSystemEntries(releases).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal).SetEquals(
            new[] { Path.GetFileName(previous), Path.GetFileName(active), "é", "Case" }), "Review fixture release survivors are not exact.");
        var successBeforeConflict = File.ReadAllText(Success(settings));
        RuntimeSelection.Write(Path.Combine(state, "current.json"), new { release = previous });
        try { Leased(settings, () => RuntimeSelection.PrepareRollback(settings)); throw new Exception("Conflicting current pointer was accepted."); }
        catch (IOException error) when (error.Message.Contains("conflicts")) {}
        Require(File.ReadAllText(Success(settings)) == successBeforeConflict, "Conflicting pointer changed confirmed rollback.");
        RuntimeSelection.Write(Path.Combine(state, "current.json"), new { release = active });


        var outside = Folder(root, "outside");
        File.WriteAllText(Path.Combine(outside, "sentinel"), "unchanged");
        var stagingParent = Path.Combine(state, ".runtime-staging"); Junction(stagingParent, outside);
        using (var boundary = WindowsRetentionTree.Pin(state)) {
            try { using var rejected = boundary.CreateDirectory(".runtime-staging"); throw new Exception("Linked staging parent was accepted."); }
            catch (IOException) {}
        }
        Require(Directory.GetFiles(outside).Select(Path.GetFileName).SequenceEqual(new[] { "sentinel" }) &&
            File.ReadAllText(Path.Combine(outside, "sentinel")) == "unchanged", "Staging wrote through an external junction.");
        Directory.Delete(stagingParent);
        using (var boundary = WindowsRetentionTree.Pin(state))
        using (var stageRoot = boundary.CreateDirectory(".runtime-staging"))
        using (var transfer = stageRoot.CreateDirectory("download.partial", publishable: true))
        using (var releaseRoot = boundary.ChildDirectory("releases", share: 3)) {
            transfer.WriteText("payload", "download bytes");
            transfer.Publish(releaseRoot!, "published");
            Require(File.ReadAllText(Path.Combine(releases, "published", "payload")) == "download bytes", "Handle-relative staging publication failed.");
        }
        Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
    }

    private static void HardLink(string path, string target) {
        using var command = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /H \"{path}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        command.WaitForExit(); Require(command.ExitCode == 0, "Could not create the hard-link regression fixture.");
    }

    internal static void CheckFinalCleanupRegressions(string root) {
        var state = Folder(root, "state");
        var previous = Prepared(state, 'a');
        var active = Prepared(state, 'b');
        var settings = Fixture(root, previous);
        RuntimeSelection.Write(Success(settings), new { release = previous });
        var prior = File.ReadAllText(Success(settings));
        RuntimeSelection.Rollback rollback = null!;
        string unresolved = "";
        Leased(settings, () => {
            unresolved = RuntimeSelection.PrepareRollback(settings).Backup!;
            rollback = RuntimeSelection.PrepareRollback(settings);
            RuntimeSelection.Stage(settings, active, rollback, null);
        });
        var pending = Path.Combine(state, RuntimeSelection.Journal);
        var pendingBytes = File.ReadAllText(pending);
        var history = Folder(state, "history");
        RuntimeSelection.Write(Path.Combine(history, "native-recovery.json"), new { phase = "recovery-required", backup = unresolved });
        var sidecar = unresolved + ".native.json";
        var validSidecar = File.ReadAllText(sidecar);
        var inconsistent = System.Text.Json.Nodes.JsonNode.Parse(validSidecar)!.AsObject();
        inconsistent["Created"] = "2000-01-01T00:00:00Z";
        var inconsistentBytes = inconsistent.ToJsonString();
        File.WriteAllText(sidecar, inconsistentBytes);
        for (var attempt = 0; attempt < 2; attempt++) {
            try { Leased(settings, () => RuntimeSelection.Confirm(settings, active)); throw new Exception("Inconsistent native sidecar allowed publication."); }
            catch (IOException error) when (error.Message.Contains("inconsistent")) {}
            Require(File.ReadAllText(Success(settings)) == prior && File.ReadAllText(pending) == pendingBytes && File.ReadAllText(sidecar) == inconsistentBytes,
                "Publication retry changed required recovery state.");
        }
        File.WriteAllText(sidecar, validSidecar);
        Leased(settings, () => RuntimeSelection.Confirm(settings, active));
        var retry = Path.Combine(state, RuntimeRetention.RetryFile);
        var releases = Path.Combine(state, "releases");
        var backups = Path.Combine(state, "backups");
        var locked = Path.Combine(backups, "locked-for-retry");
        void PlanRetry() {
            File.WriteAllText(locked, "locked");
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
            Require(File.Exists(retry), "Fixture did not retain a retry intent.");
        }
        void Restart() { using var manager = new Manager(settings, _ => {}); }
        var releaseSentinel = Path.Combine(releases, "must-wait");
        var backupSentinel = Path.Combine(backups, "must-wait");
        PlanRetry();
        var retryBytes = File.ReadAllText(retry);
        var successBytes = File.ReadAllText(Success(settings));
        File.WriteAllText(releaseSentinel, "release bytes"); File.WriteAllText(backupSentinel, "backup bytes");
        File.WriteAllText(sidecar, inconsistentBytes);
        for (var attempt = 0; attempt < 2; attempt++) {
            Restart();
            Require(File.ReadAllText(sidecar) == inconsistentBytes && File.ReadAllText(Success(settings)) == successBytes && File.ReadAllText(retry) == retryBytes &&
                File.ReadAllText(releaseSentinel) == "release bytes" && File.ReadAllText(backupSentinel) == "backup bytes",
                "Restart swept a root or lost recovery state with an inconsistent native sidecar.");
        }
        File.WriteAllText(sidecar, validSidecar); Restart();
        Require(!File.Exists(retry) && !File.Exists(locked), "Cleanup did not resume after recovery metadata repair.");
        Console.WriteLine("PASS: readable inconsistent native metadata preserves prior success, pending install, sidecar and retry before either sweep.");

        PlanRetry(); retryBytes = File.ReadAllText(retry);
        File.WriteAllText(backupSentinel, "wait for active");
        var movedActive = active + "-moved";
        Directory.Move(active, movedActive);
        Restart(); Restart();
        Require(Directory.Exists(movedActive) && File.Exists(Path.Combine(movedActive, "runtime.json")) &&
            File.Exists(backupSentinel) && File.ReadAllText(retry) == retryBytes,
            "Missing active runtime allowed a sweep or intent retirement.");
        var confirmedManifest = File.ReadAllText(Path.Combine(movedActive, "runtime.json"));
        var differentManifest = JsonSerializer.Serialize(new { origin = "tader/switchboard", platform = "win32", revision = new string('e', 40) });
        File.WriteAllText(releaseSentinel, "wait for confirmed active");
        var replacedActive = Folder(releases, Path.GetFileName(active));
        File.WriteAllText(Path.Combine(replacedActive, "runtime.json"), differentManifest);
        File.WriteAllText(Path.Combine(replacedActive, "replacement-payload"), "different release");
        void PreservesGeneration(string scenario) {
            var releaseInventory = Maintenance.Inventory(releases);
            var backupInventory = Maintenance.Inventory(backups);
            for (var attempt = 0; attempt < 2; attempt++) {
                Restart();
                Require(Maintenance.Matches(releases, releaseInventory) && Maintenance.Matches(backups, backupInventory) &&
                    File.ReadAllText(retry) == retryBytes && File.ReadAllText(Success(settings)) == successBytes,
                    "Replay changed a root or the retry/success record during " + scenario);
            }
        }
        var binding = RuntimeSelection.Read(retry);
        Require(binding.GetProperty("Version").GetInt32() == 3 &&
            binding.GetProperty("ActiveIdentity").GetProperty("FileId").GetString() != null &&
            RuntimeSelection.Field(binding, "ActiveRevision") == new string('b', 40), "Retry omitted the confirmed directory/revision binding.");
        PreservesGeneration("different-release substitution at the recorded active path");
        Require(File.ReadAllText(Path.Combine(movedActive, "runtime.json")) == confirmedManifest &&
            File.ReadAllText(Path.Combine(active, "runtime.json")) == differentManifest &&
            File.ReadAllText(releaseSentinel) == "wait for confirmed active" && File.ReadAllText(backupSentinel) == "wait for active",
            "Replay lost the confirmed release, replacement or root sentinels.");
        // A copied directory with the original revision must still fail the identity
        // check; a changed revision in the original directory must fail separately.
        File.WriteAllText(Path.Combine(active, "runtime.json"), confirmedManifest);
        PreservesGeneration("same-revision directory substitution");
        Directory.Delete(active, true); Directory.Move(movedActive, active);
        var manifest = Path.Combine(active, "runtime.json");
        File.WriteAllText(manifest, differentManifest);
        PreservesGeneration("in-place manifest revision substitution");
        File.WriteAllText(manifest, confirmedManifest);
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(retryBytes)!.AsObject();
        legacy["Version"] = 2; legacy.Remove("ActiveIdentity"); legacy.Remove("ActiveRevision");
        var legacyBytes = legacy.ToJsonString(); File.WriteAllText(retry, legacyBytes);
        var beforeLegacyReleases = Maintenance.Inventory(releases);
        var beforeLegacyBackups = Maintenance.Inventory(backups);
        Restart();
        Require(File.ReadAllText(retry) == legacyBytes && Maintenance.Matches(releases, beforeLegacyReleases) && Maintenance.Matches(backups, beforeLegacyBackups),
            "Replay upgraded an unbound legacy retry using the current path occupant.");
        File.WriteAllText(retry, retryBytes);

        var savedManifest = Path.Combine(state, "saved-active-manifest.json");
        File.Move(manifest, savedManifest);
        Restart();
        Require(File.Exists(backupSentinel) && File.ReadAllText(retry) == retryBytes, "Missing active manifest allowed cleanup.");
        File.Move(savedManifest, manifest); Restart();
        Require(!File.Exists(retry) && !File.Exists(backupSentinel) && !File.Exists(releaseSentinel) && !Directory.Exists(movedActive) &&
            File.ReadAllText(manifest) == confirmedManifest, "Cleanup did not finish after confirmed active runtime restoration.");
        Console.WriteLine("PASS: active directory identity and confirmed manifest revision reject substituted releases, preserve both roots/intent, and resume after restoration without another install.");
        Console.WriteLine("PASS: moved active runtime and missing manifest defer both roots and retain the original retry until restoration.");

        // The completion hook substitutes a directory for the verified intent.
        // State-root siblings and replacement contents are outside the sweep scope.
        PlanRetry();
        var savedIntent = Path.Combine(state, "saved-retention-intent.json");
        var outsideSentinel = Path.Combine(state, "outside-sweep-sentinel"); File.WriteAllText(outsideSentinel, "outside");
        var replaced = false;
        WindowsRetentionTree.BeforeOpen = path => {
            if (path != retry || replaced) return;
            replaced = true;
            var bytes = File.ReadAllText(retry);
            File.Delete(retry);
            File.WriteAllText(savedIntent, bytes);
            Directory.CreateDirectory(retry);
            File.WriteAllText(Path.Combine(retry, "sentinel"), "replacement directory");
        };
        try { Restart(); } finally { WindowsRetentionTree.BeforeOpen = null; }
        Require(replaced && File.ReadAllText(Path.Combine(retry, "sentinel")) == "replacement directory" && File.ReadAllText(outsideSentinel) == "outside",
            "Intent retirement recursively removed a replacement or state sibling.");
        Restart();
        Require(File.Exists(Path.Combine(retry, "sentinel")), "Restart removed a substituted intent directory.");
        Directory.Delete(retry, true); File.Move(savedIntent, retry);
        // Also replace the regular file with identical bytes but a different identity.
        replaced = false;
        WindowsRetentionTree.BeforeOpen = path => {
            if (path != retry || replaced) return;
            replaced = true;
            var bytes = File.ReadAllText(retry);
            File.Delete(retry); File.WriteAllText(savedIntent, bytes); File.WriteAllText(retry, bytes);
        };
        try { Restart(); } finally { WindowsRetentionTree.BeforeOpen = null; }
        Require(replaced && File.Exists(retry) && File.Exists(savedIntent), "Retirement removed an unverified replacement file.");
        Restart();
        Require(!File.Exists(retry) && File.ReadAllText(outsideSentinel) == "outside", "Verified non-recursive retirement did not complete.");
        Console.WriteLine("PASS: intent retirement preserves substituted directories/files and state-root sentinels, then retires only the verified regular file.");

        var retainedSidecar = rollback.Backup! + ".native.json";
        var retainedBytes = File.ReadAllText(retainedSidecar);
        var extra = Path.Combine(backups, "extra-sidecar-link");
        var obsolete = Folder(backups, "obsolete-with-link");
        var nested = Path.Combine(obsolete, "nested-extra-link");
        HardLink(extra, retainedSidecar); HardLink(nested, retainedSidecar);
        Leased(settings, () => RuntimeRetention.Prune(state, active, rollback));
        Require(!File.Exists(extra) && !Directory.Exists(obsolete) && File.ReadAllText(retainedSidecar) == retainedBytes &&
            RuntimeSelection.TrySnapshot(state, rollback.Backup!, out var files) && Maintenance.Matches(rollback.Backup!, files) && !File.Exists(retry),
            "Hard-link names survived or the retained native snapshot sidecar became invalid.");
        Require(Directory.GetFileSystemEntries(backups).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal).SetEquals(new[] {
            Path.GetFileName(rollback.Backup!), Path.GetFileName(rollback.Backup!) + ".native.json", Path.GetFileName(unresolved), Path.GetFileName(unresolved) + ".native.json"
        }), "Hard-link fixture backup survivors are not exact.");
        Console.WriteLine("PASS: extra direct/nested hard-link names are reclaimed while the required sidecar entry remains valid.");
    }

    internal static void CheckRollbackBoot(string root, string core, Action<Task> wait) {
        var state = Folder(root, "state");
        var data = Folder(root, "data");
        var initial = Prepared(state, 'a');
        var candidate = Prepared(state, 'c');
        var sessionFile = Path.Combine(root, "session");
        var start = new ProcessStartInfo(Path.Combine(core, "bin", "node.exe")) { WorkingDirectory = core, UseShellExecute = false, CreateNoWindow = true };
        start.Environment["SWITCHBOARD_DATA_DIR"] = data;
        start.Environment.Remove("NODE_OPTIONS"); start.Environment.Remove("NODE_PATH");
        foreach (var argument in new[] { "--input-type=module", "-e", """
            import { initDb, db } from './server/db.ts';
            import { initKey } from './server/crypto.ts';
            import { createUser, setPassword, createSession } from './server/users.ts';
            import { writeFileSync } from 'node:fs';
            initDb(); initKey();
            const owner = createUser('rollback-owner', 'admin');
            setPassword(owner.id, 'synthetic-password');
            writeFileSync(process.argv[1], createSession(owner.id));
            db.close();
            """, sessionFile }) start.ArgumentList.Add(argument);
        using (var child = Process.Start(start)!) { Require(child.WaitForExit(30000) && child.ExitCode == 0, "Could not seed the rollback session."); }
        var socket = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); socket.Start();
        var port = ((System.Net.IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        var settings = new Settings { StatePath = state, DataPath = data, RuntimePath = core, Configured = true, Port = port, BrowserUrl = $"http://127.0.0.1:{port}" };
        using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(settings.ControlUrl), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Add("Cookie", "switchboard_session=" + File.ReadAllText(sessionFile));
        http.DefaultRequestHeaders.Add("Origin", settings.ControlUrl);
        async Task Ready(Manager manager) {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!manager.ServerStarted) { if (manager.Error != null) throw new Exception(manager.Error); await Task.Delay(100, deadline.Token); }
            using var response = await http.GetAsync("/readyz", deadline.Token); Require(response.IsSuccessStatusCode, "Rollback runtime did not boot.");
        }
        async Task<JsonElement> Policy() => JsonDocument.Parse(await http.GetStringAsync("/api/admin/activity-retention")).RootElement.Clone();
        using (var manager = new Manager(settings, _ => {})) {
            wait(manager.Start()); wait(Ready(manager));
            var policy = Policy(); wait(policy);
            var save = http.PutAsync("/api/admin/activity-retention", System.Net.Http.Json.JsonContent.Create(new { hours = 9, revision = policy.Result.GetProperty("revision") })); wait(save);
            using var response = save.Result; Require(response.IsSuccessStatusCode, "Could not save the pre-update policy.");
            wait(manager.Stop());
        }
        // Model API A→B, then an older Settings instance still naming A while its
        // current pointer is missing. B is this real, source-built runtime.
        Leased(settings, () => {
            var apiSnapshot = Path.Combine(Folder(state, "backups"), new string('1', 32));
            RuntimeInstaller.Copy(data, apiSnapshot);
            RuntimeSelection.Write(Success(settings), new { release = core, previous = initial, backup = apiSnapshot });
            RuntimeSelection.Write(Path.Combine(state, "current.json"), new { release = core });
        });
        File.Delete(Path.Combine(state, "current.json")); settings.RuntimePath = initial;
        Leased(settings, () => {
            var rollback = RuntimeSelection.PrepareRollback(settings);
            Require(rollback.Previous == core, "Missing pointer paired B's data with stale Settings runtime A.");
            RuntimeSelection.Stage(settings, candidate, rollback, null);
            RuntimeSelection.Confirm(settings, candidate);
        });
        var record = RuntimeSelection.Read(Success(settings));
        var restored = Path.Combine(root, "restored-data");
        RuntimeInstaller.Copy(RuntimeSelection.Field(record, "backup")!, restored);
        var rollbackSettings = new Settings { StatePath = Folder(root, "restore-state"), DataPath = restored,
            RuntimePath = RuntimeSelection.Field(record, "previous"), Configured = true, Port = port, BrowserUrl = settings.BrowserUrl };
        using (var manager = new Manager(rollbackSettings, _ => {})) {
            wait(manager.Start()); wait(Ready(manager));
            var policy = Policy(); wait(policy);
            Require(policy.Result.GetProperty("hours").GetInt32() == 9, "Restored B lost its policy or the original authenticated session.");
            wait(manager.Stop());
        }
        Console.WriteLine("PASS: missing current pointer restored and booted confirmed B with original session and policy.");
    }

    internal static void CheckRestart(string root) {
        var setup = Folder(root, "first-install");
        var first = new Settings { DataPath = Path.Combine(setup, "data"), StatePath = Folder(setup, "state") };
        RuntimeSelection.EnsureData(first);
        var initial = Prepared(first.StatePath, 'a');
        Leased(first, () => {
            RuntimeSelection.Stage(first, initial, RuntimeSelection.PrepareRollback(first), null);
            Require(!File.Exists(Success(first)), "First install was confirmed before startup.");
            File.WriteAllText(Path.Combine(first.DataPath, "switchboard.db"), "created at startup");
            WriteKey(first.DataPath);
            RuntimeSelection.Confirm(first, initial);
        });
        var record = RuntimeSelection.Read(Success(first));
        Require(RuntimeSelection.Field(record, "release") == initial && RuntimeSelection.Field(record, "previous") == null &&
            RuntimeSelection.Field(record, "backup") == null, "First install published a spurious rollback pair.");

        var state = Folder(root, "state");
        var previous = Prepared(state, 'a');
        var candidate = Prepared(state, 'b');
        var settings = Fixture(root, previous);
        var journal = Path.Combine(state, RuntimeSelection.Journal);
        RuntimeSelection.Rollback rollback = null!;
        Leased(settings, () => {
            rollback = RuntimeSelection.PrepareRollback(settings);
            RuntimeSelection.Stage(settings, candidate, rollback, null);
        });
        var original = File.ReadAllText(journal);
        var movedData = settings.DataPath + "-offline";
        Directory.Move(settings.DataPath, movedData);
        using (var missing = new Manager(settings, _ => throw new Exception("Missing data saved settings.")))
            Require(missing.Error?.Contains("data folder") == true && !Directory.Exists(settings.DataPath), "Recovery recreated missing data.");
        Directory.Move(movedData, settings.DataPath);

        var movedSnapshot = rollback.Backup + "-offline";
        Directory.Move(rollback.Backup!, movedSnapshot);
        using (var missing = new Manager(settings, _ => throw new Exception("Missing snapshot saved settings.")))
            Require(missing.Error?.Contains("snapshot") == true, "Recovery accepted a missing snapshot.");
        Require(File.ReadAllText(journal) == original && !File.Exists(Success(settings)), "Recovery changed the pending or confirmed state.");
        Directory.Move(movedSnapshot, rollback.Backup!);

        var legacyIntent = System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject();
        legacyIntent.Remove("controllerBaseline");
        Settings.Atomic(journal, legacyIntent.ToJsonString());
        var pointer = Path.Combine(state, "current.json");
        var originalPointer = File.ReadAllText(pointer);
        using (var legacy = new Manager(settings, _ => throw new Exception("Legacy recovery persisted settings.")))
            Require(legacy.Error?.Contains("no controller baseline") == true, "Restart accepted a baseline-free journal.");
        try {
            Leased(settings, () => RuntimeSelection.PrepareRollback(settings));
            throw new Exception("Installer accepted a baseline-free journal.");
        } catch (IOException error) when (error.Message.Contains("no controller baseline")) {}
        Require(File.ReadAllText(pointer) == originalPointer && File.ReadAllText(journal) == legacyIntent.ToJsonString(),
            "Recovery changed the selection or legacy journal.");

        Settings.Atomic(journal, original);
        // Model an interruption after saving the intent and before publishing its first pointer.
        File.Delete(pointer);
        using var recovered = new Manager(settings, _ => {});
        Require(PreviewLifecycle.SelectedRuntime(settings) == candidate && recovered.Error == null && recovered.Settings.RuntimePath == candidate &&
            File.ReadAllText(journal) == original && !File.Exists(Success(settings)),
            "Restart did not replay the real journal while preserving the confirmation boundary.");

        Leased(settings, () => {
            var pending = RuntimeSelection.ReadPending(settings)!;
            // Model publication completing immediately before an interruption leaves the journal behind.
            RuntimeSelection.Write(Success(settings), new {
                release = candidate, previous, backup = rollback.Backup,
                settingsIntentId = pending.Baseline!.IntentId.ToString("D")
            });
            try {
                RuntimeSelection.PrepareRollback(settings);
                throw new Exception("Replacement accepted an already-published pending intent.");
            } catch (IOException error) when (error.Message.Contains("committed runtime")) {}
            var stamp = RuntimeSelection.CaptureConfirmation(settings, candidate);
            RuntimeSelection.Confirm(settings, candidate, stamp);
        });
        Require(!File.Exists(journal) && Restore(settings, previous, root) == rollback.Backup,
            "Recovery did not finish its own previously published confirmation.");

    }

    internal static void CheckFailedLaunch(string root, string core, Action<Task> wait, bool exitBeforeRestart = false, bool competingController = false, bool reselectSource = false) {
        var state = Folder(root, "state");
        var earlier = Prepared(state, 'a');
        var confirmed = Prepared(state, 'b', api: true);
        var failed = Prepared(state, 'c');
        var candidate = Prepared(state, 'd');
        var settings = Fixture(root, earlier);
        Leased(settings, () => ApiUpgrade(settings, earlier, confirmed, '1'));
        var prior = File.ReadAllText(Success(settings));
        string? nested = null;
        string? target = null;
        string? retired = null;
        string? owner = null;
        if (!exitBeforeRestart && !competingController) {
            Leased(settings, () => {
                var obsolete = RuntimeSelection.PrepareRollback(settings).Backup!;
                var profile = Path.Combine(obsolete, "browser-profile");
                target = Folder(root, "unrelated-junction-target");
                File.WriteAllText(Path.Combine(target, "sentinel"), "outside");
                nested = Path.Combine(profile, "junction");
                using var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{nested}\" \"{target}\"") {
                    UseShellExecute = false, CreateNoWindow = true
                })!;
                link.WaitForExit();
                Require(link.ExitCode == 0, "Could not create the nested junction fixture.");

                var gone = RuntimeSelection.PrepareRollback(settings).Backup!;
                var rootBackups = Path.GetDirectoryName(gone)!;
                var name = Path.GetFileName(gone);
                owner = Path.Combine(rootBackups, name + ".native.json");
                retired = Folder(rootBackups, ".settings-retired-" + Guid.NewGuid().ToString("N"));
                RuntimeSelection.Write(Path.Combine(retired, "retired.json"),
                    new { Kind = "backups", Name = name, Created = Directory.GetCreationTimeUtc(gone) });
                Directory.Delete(gone, true);
            });
        }


        void Supervisor(string runtime, bool fail) {
            File.Copy(Path.Combine(core, "bin", "node.exe"), Path.Combine(Folder(runtime, "bin"), "node.exe"));
            File.WriteAllText(Path.Combine(Folder(runtime, "updater"), "desktop.ts"), """
                import { createInterface } from 'node:readline';
                import { DatabaseSync } from 'node:sqlite';
                import { join } from 'node:path';
                import { appendFileSync } from 'node:fs';
                const emit = event => console.log(JSON.stringify({ event }));
                let lease, starts = 0;
                const lines = createInterface({ input: process.stdin });
                lines.on('line', line => {
                  const request = JSON.parse(line);
                  if (request.action === 'start') {
                    starts++;
                    appendFileSync(join(request.settings.stateDir, 'starts.log'), starts + '\n');
                    if (FAIL && starts === 2) { emit('error'); return; }
                    lease = new DatabaseSync(join(request.settings.stateDir, 'controller-lease.db'));
                    lease.exec('BEGIN EXCLUSIVE');
                    emit('started');
                  } else if (request.action === 'stop' || request.action === 'quit') {
                    lease?.close();
                    lease = undefined;
                    emit('stopped');
                    if (request.action === 'quit') process.exit(0);
                  }
                });
                """.Replace("FAIL", fail ? "true" : "false"));
        }
        Supervisor(failed, !competingController);
        Supervisor(candidate, false);
        void Install(Manager manager, string runtime) {
            manager.RuntimeInstallation = (value, _, _) => {
                Leased(value, () => RuntimeSelection.Stage(value, runtime, RuntimeSelection.PrepareRollback(value), null));
                return Task.FromResult(runtime);
            };
            wait(manager.InstallAndStart());
        }
        void Until(Func<bool> condition) => wait(Task.Run(async () => {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!condition()) {
                if (DateTime.UtcNow >= until) throw new Exception("Timed out waiting for the supervisor.");
                await Task.Delay(100);
            }
        }));
        if (competingController) {
            string? winner = null;
            string? winnerSuccess = null;
            var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RuntimeSelection.ConfirmationStamp? staleStamp = null;
            using (var manager = new Manager(settings, _ => {})) {
                manager.BeforeRuntimeRestart = () =>
                    Leased(settings, () => staleStamp = RuntimeSelection.CaptureConfirmation(settings, failed));
                manager.ServingRuntimeAcknowledged = process => {
                    try {
                        process.Kill(entireProcessTree: true);
                        Require(process.WaitForExit(10000), "The interrupted supervisor did not exit.");
                        winner = reselectSource ? confirmed : Prepared(state, 'e', api: true);
                        Leased(settings, () => ApiUpgrade(settings, reselectSource ? earlier : confirmed, winner, '2'));
                        winnerSuccess = File.ReadAllText(Success(settings));
                        interrupted.SetResult();
                    } catch (Exception error) { interrupted.SetException(error); }
                };
                Install(manager, failed);
                wait(interrupted.Task.WaitAsync(TimeSpan.FromSeconds(20)));
                Until(() => !manager.Running);
                wait(manager.Stop());
            }
            Require(File.ReadAllLines(Path.Combine(state, "starts.log")).Length == 2,
                "The contender fixture did not interrupt the serving acknowledgement.");
            var journal = Path.Combine(state, RuntimeSelection.Journal);
            var intent = File.ReadAllText(journal);
            Require(staleStamp != null, "The fixture did not capture the pre-takeover confirmation state.");
            try {
                Leased(settings, () => RuntimeSelection.Confirm(settings, failed, staleStamp));
                throw new Exception("Finalization accepted stale updater metadata after taking the lease.");
            } catch (IOException error) when (error.Message.Contains("Updater state changed")) {}
            using (var restarted = new Manager(settings, _ => {})) {
                Require(restarted.Error?.Contains("conflicts") == true, "Restart accepted a superseded pending selection.");
                wait(restarted.Start());
                Require(restarted.Error?.Contains("conflicts") == true, "Startup retry overwrote the competing selection.");
                Install(restarted, candidate);
                Require(restarted.Error?.Contains("conflicts") == true, "Install retry overwrote the competing selection.");
            }
            Require(PreviewLifecycle.SelectedRuntime(settings) == winner && File.ReadAllText(Success(settings)) == winnerSuccess &&
                File.ReadAllText(journal) == intent && Directory.Exists(winner), "A stale manager changed the winning controller's records.");
            var winnerBackup = Restore(settings, reselectSource ? earlier : confirmed, root);
            Require(Path.GetFileName(winnerBackup) == new string('2', 32), "Recovery did not restore the competing controller's new snapshot.");
            return;
        }
        string snapshot;
        using (var manager = new Manager(settings, _ => {})) {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (exitBeforeRestart) manager.BeforeRuntimeRestart = () => {
                manager.Dispose();
                exited.SetResult();
            };
            Install(manager, failed);
            if (exitBeforeRestart) wait(exited.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            else Until(() => manager.Error != null && !manager.Running);
            Require(File.ReadAllLines(Path.Combine(state, "starts.log")).Length == (exitBeforeRestart ? 1 : 2),
                "The fixture did not reach the intended restart boundary.");
            var pending = RuntimeSelection.ReadPending(manager.Settings);
            snapshot = pending!.Rollback!.Backup!;
            Require(File.ReadAllText(Success(settings)) == prior && Directory.Exists(earlier) && Directory.Exists(failed),
                "A failed launch changed its prior recovery records.");
        }
        File.WriteAllText(Path.Combine(settings.DataPath, "switchboard.db"), "modified by failed runtime");
        using (var restarted = new Manager(settings, _ => {})) {
            Install(restarted, candidate);
            Until(() => restarted.ServerStarted || restarted.Error != null);
            Require(restarted.ServerStarted, restarted.Error ?? "Replacement did not start.");
            Require(File.ReadAllText(Success(settings)) == prior && File.Exists(Path.Combine(state, RuntimeSelection.Journal)),
                "An older supervisor's readiness acknowledgement published or pruned without an owned lease.");
            wait(restarted.Stop());
            var cleanupLog = Path.Combine(state, "runtime-cleanup.log");
            var diagnostics = File.Exists(cleanupLog) ? File.ReadAllText(cleanupLog) : "No cleanup log.";
            Require(Restore(settings, confirmed, root) == snapshot && !Directory.Exists(failed) &&
                !File.Exists(Path.Combine(state, RuntimeSelection.Journal)), "The replacement did not publish the last working rollback pair under its lease. " + diagnostics);
            if (nested != null) {
                Require(!Directory.Exists(nested) && File.ReadAllText(Path.Combine(target!, "sentinel")) == "outside",
                    "Cleanup traversed a nested junction or left its obsolete payload.");
                Require(!File.Exists(owner) && !Directory.Exists(retired),
                    "Cleanup did not remove the ownership sidecar for an already removed payload.");

            }
        }
    }
}
