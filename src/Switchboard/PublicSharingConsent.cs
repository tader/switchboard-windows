using System.Diagnostics;
using System.IO;

namespace Switchboard;

internal sealed partial class PublicSharing {
    private readonly ExperimentalSharingPolicy policy;
    private readonly string recoveryRoot;
    private readonly string recoveryData;
    private readonly HashSet<SharingProcess> legacyProcesses = [];
    private readonly HashSet<SharingProcess> provisionalLegacyProcesses = [];
    private readonly Func<SharingProcess, bool> inspectProvisionalExit;
    internal Func<SharingProcess?>? ReplacementIdentityFixture { get; set; }
    private bool legacyOwnerInspected;
    private bool originalIdentityInvalid;
    private bool legacyEvidenceRequired;
    private int legacyRecordsPending;
    private int legacyRecordsInspected;
    private bool ingressRetired;
    private bool connectorRetired;
    private bool verifiedDamagedConnector;
    private long consentEpoch;
    private bool eligibilityPending;
    private bool eligibilityFailed;
    internal long EligibilityFailureEpisode { get; private set; }
    private bool reconciled;
    private bool savedOff;
    private bool needsStartupRecovery;
    private string? lastRecoveryInstance;

    internal bool Enabled { get; private set; }
    internal bool Interrupted { get; private set; }
    internal bool SavePending { get; private set; }
    internal bool Saving { get; private set; }
    internal long ConsentEpoch => consentEpoch;
    internal bool Allows(long epoch) => Enabled && epoch == consentEpoch;
    internal bool ShutdownPending { get; private set; }
    internal bool Recovering { get; private set; }
    internal bool ShutdownVerified { get; private set; }
    internal bool PreferenceSaved { get; private set; }
    internal bool OptInFailed { get; private set; }
    internal bool AutoRequiresStart => !policy.State.AutoEligible;
    internal bool EligibilityFailed => eligibilityFailed && Links != null;
    internal bool CanOptIn => !ShutdownPending && !SavePending && !Recovering;

    internal PublicSharing(Manager manager, string preferenceFolder, Func<SharingProcess, bool>? inspectProvisionalExit) {
        this.manager = manager;
        this.inspectProvisionalExit = inspectProvisionalExit ?? (candidate => candidate.Exited());
        recoveryRoot = Root;
        recoveryData = manager.Settings.DataPath;
        var legacy = manager.Settings.InstantSharingAuto || manager.Settings.StableSharingAuto ||
            RecoveryPathExists(Root) || RecoveryPathExists(Path.Combine(recoveryData, "public-ingress.json"));
        policy = new ExperimentalSharingPolicy(preferenceFolder, legacy);
        var state = policy.State;
        originalIdentityInvalid = state.OriginalIdentityInvalid;
        legacyEvidenceRequired = state.LegacyOwnerUnresolved;
        legacyRecordsPending = state.LegacyRecordsPending;
        legacyRecordsInspected = state.LegacyRecordsInspected;
        Interrupted = state.SessionOpen;
        ShutdownPending = Interrupted || state.ShutdownPending;
        needsStartupRecovery = ShutdownPending;
        if (ShutdownPending) {
            SavePending = true;
            if (state.LegacyProcess != null) legacyProcesses.Add(state.LegacyProcess);
            if (state.LegacyProcesses != null) legacyProcesses.UnionWith(state.LegacyProcesses);
            if (state.ProvisionalLegacyProcesses != null) provisionalLegacyProcesses.UnionWith(state.ProvisionalLegacyProcesses);
            if (state.Process == null || legacyEvidenceRequired || legacyRecordsPending != 0 || provisionalLegacyProcesses.Count != 0) InspectLegacyOwners();
        } else if (state.Enabled) {
            Enable(state.AutoEligible);
        }
    }

    private void Enable(bool eligible) {
        try {
            policy.Write(policy.State with { Enabled = true, SessionOpen = true, AutoEligible = eligible });
            Enabled = true;
            ingressRetired = connectorRetired = verifiedDamagedConnector = false;
            Interrupted = OptInFailed = ShutdownVerified = PreferenceSaved = false;
            suppressAuto = false;
        } catch { OptInFailed = true; }
    }

    internal async Task SetExperimental(bool enabled) {
        if (Enabled == enabled) return;
        if (enabled) {
            if (CanOptIn) {
                consentEpoch++;
                Enable(false);
                manager.Notify();
            }
            return;
        }
        consentEpoch++;
        Enabled = false;
        Links = null;
        active?.Cancel();
        restartPending?.Cancel();
        eligibilityPending = eligibilityFailed = false;
        SavePending = ShutdownPending = true;
        reconciled = savedOff = ShutdownVerified = PreferenceSaved = false;
        await Task.WhenAll(RetrySaving(), RetryShutdown());
    }

    internal async Task RetrySaving() {
        if (!SavePending || Enabled || Saving) return;
        Saving = true;
        manager.Notify();
        await Task.Yield();
        try {
            policy.Write(policy.State with {
                Enabled = false, AutoEligible = false, ShutdownPending = !reconciled,
                Core = reconciled ? null : policy.State.Core, Process = reconciled ? null : policy.State.Process,
                Connector = reconciled ? null : policy.State.Connector,
                ConnectorFile = reconciled ? null : policy.State.ConnectorFile,
                ConnectorNotBefore = reconciled ? 0 : policy.State.ConnectorNotBefore,
                ConnectorProcess = reconciled ? null : policy.State.ConnectorProcess,
                LegacyProcess = null,
                LegacyProcesses = reconciled ? null : legacyProcesses.ToArray(),
                ProvisionalLegacyProcesses = reconciled ? null : provisionalLegacyProcesses.ToArray(),
                LegacyOwnerUnresolved = !reconciled && !legacyOwnerInspected &&
                    (legacyEvidenceRequired || (needsStartupRecovery && policy.State.Process == null)),
                OriginalIdentityInvalid = !reconciled && originalIdentityInvalid,
                UnresolvedOriginalPid = reconciled ? null : policy.State.UnresolvedOriginalPid,
                LegacyRecordsPending = reconciled ? 0 : legacyRecordsPending,
                LegacyRecordsInspected = reconciled ? 0 : legacyRecordsInspected,
                ConnectorEvidenceUnresolved = !reconciled && policy.State.ConnectorEvidenceUnresolved
            });
            SavePending = false;
            savedOff = PreferenceSaved = true;
        } catch { }
        finally {
            Saving = false;
            manager.Notify();
        }
    }

    internal async Task RetryShutdown() {
        if (!ShutdownPending || Recovering || Enabled) return;
        Recovering = true;
        lastRecoveryInstance = Pipe.Instance;
        manager.Notify();
        try {
            if (stopTask is { } running) await running;
            if (!await Stop()) return;
            needsStartupRecovery = false;
            legacyProcesses.Clear();
            legacyRecordsInspected = 0;
            legacyEvidenceRequired = false;
            provisionalLegacyProcesses.Clear();
            originalIdentityInvalid = false;
            reconciled = ShutdownVerified = true;
            ShutdownPending = false;
        } finally {
            Recovering = false;
            if (reconciled && savedOff) {
                // RetrySaving publishes confirmed shutdown together with save progress.
                SavePending = true;
                await RetrySaving();
            } else {
                manager.Notify();
            }
        }
    }

    internal void BeginRecovery() {
        if (!ShutdownPending) return;
        _ = RetrySaving();
        _ = RetryShutdown();
    }

    internal void FinishSession() {
        if (SavePending || ShutdownPending || stopping || providerBusy || !policy.State.SessionOpen) return;
        try {
            policy.Write(policy.State with {
                SessionOpen = false, Core = null, Process = null, Connector = null,
                ConnectorFile = null, ConnectorNotBefore = 0, ConnectorProcess = null, LegacyProcess = null, LegacyOwnerUnresolved = false, LegacyProcesses = null, OriginalIdentityInvalid = false, UnresolvedOriginalPid = null,
                LegacyRecordsPending = 0, LegacyRecordsInspected = 0, ConnectorEvidenceUnresolved = false, ProvisionalLegacyProcesses = null
            });
        } catch { }
    }

    internal void RetryEligibility() {
        if (!Enabled || !eligibilityPending || Links == null) return;
        try {
            policy.Write(policy.State with { AutoEligible = true });
            eligibilityPending = eligibilityFailed = false;
        } catch {
            if (!eligibilityFailed) EligibilityFailureEpisode++;
            eligibilityFailed = true;
        }
        manager.Notify();
    }

    private void RequireConsent(CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        if (!Enabled || owner == null || owner != Pipe.Instance)
            throw new OperationCanceledException("Public Sharing consent or the owning runtime changed.", cancellation);
    }

    private void RememberCore(CancellationToken cancellation) {
        RequireConsent(cancellation);
        var current = manager.SharingProcessIdentity();
        if (current == null || owner == null) throw new IOException("The owning Switchboard runtime is unavailable.");
        var state = policy.State;
        if (state.Process is { } previous && previous != current && !previous.Exited())
            throw new IOException("The previous Switchboard runtime has not exited.");
        policy.Write(state with { Core = owner, Process = current });
        ingressRetired = connectorRetired = false;
        eligibilityPending = eligibilityFailed = false;
    }

    private async Task RetireIngress() {
        if (ingressRetired && !needsStartupRecovery) return;
        var state = policy.State;
        // A missing PID file can appear between attempts, even after another owner was identified.
        if (needsStartupRecovery && (state.Process == null || legacyEvidenceRequired ||
            legacyRecordsPending != 0 || provisionalLegacyProcesses.Count != 0)) {
            InspectLegacyOwners();
            if (savedOff && (legacyRecordsPending != state.LegacyRecordsPending || legacyRecordsInspected != state.LegacyRecordsInspected ||
                !legacyProcesses.SetEquals(state.LegacyProcesses ?? []) ||
                !provisionalLegacyProcesses.SetEquals(state.ProvisionalLegacyProcesses ?? [])))
                policy.Write(state with { LegacyProcesses = legacyProcesses.ToArray(), LegacyRecordsPending = legacyRecordsPending,
                    ProvisionalLegacyProcesses = provisionalLegacyProcesses.ToArray(), LegacyRecordsInspected = legacyRecordsInspected });
        }
        if (!ingressRetired && state.Process is { } original && !original.Exited()) {
            if (Pipe.Instance != state.Core || manager.SharingProcessIdentity() != original)
                throw new IOException("The original Switchboard runtime has not confirmed shutdown.");
            await Pipe.Request(Mode, "stop");
        }
        if (legacyRecordsPending != 0 || provisionalLegacyProcesses.Count != 0 ||
            (originalIdentityInvalid && state.Process == null && state.UnresolvedOriginalPid is not > 0) ||
            (needsStartupRecovery && (state.Process == null || legacyEvidenceRequired) && !legacyOwnerInspected) ||
            legacyProcesses.Any(process => !process.Exited()) ||
            (state.UnresolvedOriginalPid is > 0 and var pid && ProcessStillPresent(pid)))
            throw new IOException("The original Switchboard runtime has not confirmed shutdown.");
        ingressRetired = true;
    }

    private static bool ProcessStillPresent(int pid) {
        if (pid <= 0) throw new IOException("The runtime process ID was invalid.");
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return false; }
        using (process) return !process.HasExited;
    }

    private void InspectLegacyOwners() {
        var replacement = ReplacementIdentityFixture ?? (manager.Running ? manager.SharingProcessIdentity : (Func<SharingProcess?>?)null);
        foreach (var candidate in provisionalLegacyProcesses.ToArray()) {
            try {
                if (inspectProvisionalExit(candidate)) {
                    provisionalLegacyProcesses.Remove(candidate);
                    continue;
                }
            } catch (Exception error) when (ProcessInspectionFailed(error)) {
                continue;
            }
            if (replacement == null) continue;
            var classification = ClassifyLegacyCandidate(candidate, replacement);
            if (classification == null) continue;
            provisionalLegacyProcesses.Remove(candidate);
            if (classification == true) legacyProcesses.Add(candidate);
        }
        Inspect(Path.Combine(recoveryData, ".server-lock"), 1);
        Inspect(Path.Combine(Path.GetDirectoryName(recoveryRoot)!, "child.json"), 2);
        // Missing files or a replacement cannot erase earlier ambiguous evidence.
        legacyOwnerInspected = legacyRecordsPending == 0 && (legacyRecordsInspected != 0 ||
            (!legacyEvidenceRequired && (legacyProcesses.Count != 0 ||
                (!manager.Running && (!originalIdentityInvalid || policy.State.UnresolvedOriginalPid is > 0)))));
        return;

        void Inspect(string path, int record) {
            SharingProcess? candidate = null;
            try {
                using var stream = File.OpenRead(path);
                using var entry = System.Text.Json.JsonDocument.Parse(stream);
                var pid = SharingProcess.ReadPid(entry.RootElement);
                var timestamp = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
                candidate = ProcessAt(pid, timestamp);
            } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
                return;
            } catch (Exception error) when (error is System.Text.Json.JsonException || ProcessInspectionFailed(error)) {
                legacyRecordsPending |= record;
                legacyEvidenceRequired = true;
                return;
            }
            if (candidate != null) {
                if (provisionalLegacyProcesses.Contains(candidate)) return;
                var original = ClassifyLegacyCandidate(candidate, replacement);
                if (original == false) return;
                if (original == null) {
                    provisionalLegacyProcesses.Add(candidate);
                    return;
                }
                legacyProcesses.Add(candidate);
            }
            legacyRecordsPending &= ~record;
            legacyRecordsInspected |= record;
        }
    }

    private static SharingProcess? ProcessAt(int pid, long timestamp) {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        using (process) {
            if (process.HasExited) return null;
            var identity = SharingProcess.Capture(process);
            return identity.Created <= timestamp ? identity : null;
        }
    }

    internal static bool? ClassifyLegacyCandidate(SharingProcess candidate, Func<SharingProcess?>? replacement) {
        if (replacement == null) return true;
        try {
            var current = replacement();
            return current == null ? null : current != candidate;
        } catch (Exception error) when (error is KeyNotFoundException or System.Text.Json.JsonException || ProcessInspectionFailed(error)) {
            return null;
        }
    }

    private static bool ProcessInspectionFailed(Exception error) =>
        error is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException or System.Security.SecurityException;

    private static bool RecoveryPathExists(string path) {
        try { File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private async Task RetireConnector(CloudflareHelper? connector) {
        if (connectorRetired) return;
        if (connector != null) await connector.Stop();
        await FinishPreviousConnector();
        var state = policy.State;
        if (state.ConnectorEvidenceUnresolved && (state.Connector == null || state.ConnectorFile == null))
            throw new IOException("The original connector launch could not be verified.");
        if (state.Connector is { } executable) {
            var image = await CloudflareHelper.RetireRecordedLaunch(Root, executable, state.ConnectorFile,
                state.ConnectorNotBefore, state.ConnectorProcess);
            if (state.ConnectorEvidenceUnresolved && image == null && !verifiedDamagedConnector)
                throw new IOException("The original connector image could not be verified.");
            if (image != null) {
                verifiedDamagedConnector = true;
                CloudflareHelper.RemoveRetiredLaunch(Root, executable, image);
            }
        }
        if (ShutdownPending)
            await CloudflareHelper.RetireLegacyConnectors(recoveryRoot, state.Connector);
        connectorRetired = true;
    }
}
