using System.Diagnostics;
using System.IO;

namespace Switchboard;

internal sealed partial class PublicSharing {
    private readonly ExperimentalSharingPolicy policy;
    private readonly string recoveryRoot;
    private readonly string recoveryData;
    private bool ingressRetired;
    private bool connectorRetired;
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

    internal PublicSharing(Manager manager, string preferenceFolder) {
        this.manager = manager;
        recoveryRoot = Root;
        recoveryData = manager.Settings.DataPath;
        var legacy = manager.Settings.InstantSharingAuto || manager.Settings.StableSharingAuto ||
            Directory.Exists(Root) || File.Exists(Path.Combine(manager.Settings.DataPath, "public-ingress.json"));
        policy = new ExperimentalSharingPolicy(preferenceFolder, legacy);
        var state = policy.State;
        Interrupted = state.SessionOpen;
        ShutdownPending = Interrupted || state.ShutdownPending;
        needsStartupRecovery = ShutdownPending;
        if (ShutdownPending) {
            SavePending = true;
        } else if (state.Enabled) {
            Enable(state.AutoEligible);
        }
    }

    private void Enable(bool eligible) {
        try {
            policy.Write(policy.State with { Enabled = true, SessionOpen = true, AutoEligible = eligible });
            Enabled = true;
            ingressRetired = connectorRetired = false;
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
                Connector = reconciled ? null : policy.State.Connector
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
                SessionOpen = false, Core = null, Process = null, Connector = null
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
        if (ingressRetired) return;
        var state = policy.State;
        if (state.Process?.Exited() != true) {
            var expected = state.Core ?? owner;
            if (expected == null && needsStartupRecovery) expected = Pipe.Instance;
            if (expected == null) {
                if (state.Process != null || (needsStartupRecovery && (manager.Running || LegacyCoreMayBeAlive())))
                    throw new IOException("Switchboard could not confirm that public access is off.");
            } else {
                if (Pipe.Instance != expected)
                    throw new IOException("The owning Switchboard runtime has not confirmed shutdown.");
                await Pipe.Request(Mode, "stop");
            }
        }
        ingressRetired = true;
    }

    private bool LegacyCoreMayBeAlive() {
        var path = Path.Combine(recoveryData, ".server-lock");
        try {
            using var stream = File.OpenRead(path);
            using var entry = System.Text.Json.JsonDocument.Parse(stream);
            var pid = entry.RootElement.GetProperty("pid").GetInt32();
            using var process = Process.GetProcessById(pid);
            // The core writes the lock after process creation. A later process with this
            // PID cannot be the original core, even if it is also a Node process.
            return !process.HasExited && process.StartTime.ToUniversalTime() <= File.GetLastWriteTimeUtc(path);
        } catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private async Task RetireConnector(CloudflareHelper? connector) {
        if (connectorRetired) return;
        if (connector != null) await connector.Stop();
        await FinishPreviousConnector();
        if (policy.State.Connector is { } executable) {
            await CloudflareHelper.RetireOwnedExecutable(executable);
            File.Delete(executable);
        }
        if (ShutdownPending)
            await Task.WhenAll(CloudflareHelper.RecoveryExecutables(recoveryRoot).Select(CloudflareHelper.RetireOwnedExecutable));
        connectorRetired = true;
    }
}
