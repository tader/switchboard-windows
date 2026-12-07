using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Switchboard;

internal sealed partial class PublicSharing {
    private readonly Manager manager;
    private const string Instant = "instant";
    private const string Stable = "stable";
    private string Root => Path.Combine(manager.Settings.StatePath, "public-sharing");
    private string ReservationFile => Path.Combine(Root, "stable.json");
    private const string CaFile = "origin-ca.pem";
    private string CaPath => Path.Combine(Root, CaFile);
    private SharingPipe Pipe => manager.Sharing;
    private CloudflareHelper? helper;
    private CancellationTokenSource? active;
    private Task? connectorShutdown;
    private CloudflareHelper? closingConnector;
    private CancellationTokenSource? restartPending;
    private string? generation;
    private string? origin;
    private string? autoInstance;
    private string? owner;
    private bool suppressAuto;
    private bool retryOnReplacement;
    private CancellationTokenSource? monitoringOperation;
    private CancellationTokenSource? providerOperation;
    private CancellationTokenSource? committingRotation;
    private bool monitoring => monitoringOperation != null;
    private bool providerBusy => providerOperation != null;
    private bool stopping;
    private int failures;
    private int reconnectFailures;
    private long nextHealthCheck;
    private readonly SemaphoreSlim storageWorker = new(1);
    internal string Mode => manager.Settings.SharingMode == Stable ? Stable : Instant;
    internal bool Auto => Mode == Instant ? manager.Settings.InstantSharingAuto : manager.Settings.StableSharingAuto;
    internal SharingLinks? Links { get; private set; }
    internal string Status { get; private set; } = "Off";
    internal bool InUse => active != null || helper != null || owner != null || stopping || providerBusy || restartPending != null;
    internal bool Available => Enabled && CloudflareHelper.Supported && manager.ServerStarted && Pipe.Supports(Mode);
    internal bool CanStart => Available && !InUse && (Mode == Instant || Reservation is { Tunnel: not null, Current.Record: not null, PendingCutover: false });
    internal bool CanSwitch => Links != null && !providerBusy;
    internal bool CanStop => (active != null || helper != null || owner != null || restartPending != null) && !stopping;
    internal bool CanConfigureAuto => Auto || CloudflareHelper.Installed(Root) &&
        (Mode == Instant || Reservation?.Current.Record != null);
    internal StableReservation? Reservation {
        get {
            try {
                if (!File.Exists(ReservationFile)) return null;
                var saved = JsonSerializer.Deserialize<StableReservation>(File.ReadAllText(ReservationFile));
                return ValidReservation(saved) ? saved : null;
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return null; }
        }
    }

    private void Report(string status, SharingLinks? links = null) {
        if (!Enabled) links = null;
        if (Status == status && Links == links) return;
        Status = status;
        Links = links;
        manager.Notify();
    }

    internal void Select(string mode, bool clearAuto) {
        if (!Enabled || InUse || mode is not (Instant or Stable)) return;
        SavePreference(settings => {
            settings.SharingMode = mode;
            if (clearAuto) SetAuto(settings, mode, false);
        });
        suppressAuto = true;
        Report("Off");
    }

    internal void SetAuto(bool enabled) {
        if (!Enabled) return;
        SavePreference(settings => SetAuto(settings, Mode, enabled));
        suppressAuto = true;
    }

    private static void SetAuto(Settings settings, string mode, bool enabled) {
        if (mode == Instant) settings.InstantSharingAuto = enabled;
        else settings.StableSharingAuto = enabled;
    }

    private void SavePreference(Action<Settings> edit) {
        var settings = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(manager.Settings))!;
        edit(settings);
        manager.ApplySettings(settings);
    }

    internal void ReclaimConnectorFiles() {
        if (!Directory.Exists(Root) || helper != null) return;
        // Only this manager owns this private connector directory.
        foreach (var token in Directory.EnumerateFiles(Root, "connector-*.token")) File.Delete(token);
    }

    private void PrepareStorage() {
        Settings.PrivateFolder(Root);
        ReclaimConnectorFiles();
    }

    internal void BeginProviderOperation(CancellationTokenSource operation) {
        if (providerOperation != null) throw new InvalidOperationException("Another Cloudflare operation is active.");
        providerOperation = operation;
    }

    internal CancellationTokenSource BeginOperation() {
        if (active != null || stopping) throw new InvalidOperationException("Another Public Sharing operation is active.");
        owner = Pipe.Instance;
        return active = new CancellationTokenSource();
    }

    internal void FinishProviderOperation(CancellationTokenSource operation) {
        if (ReferenceEquals(providerOperation, operation)) providerOperation = null;
        if (ReferenceEquals(committingRotation, operation)) committingRotation = null;
    }

    internal void MarkRotationCommit(CancellationTokenSource operation) {
        operation.Token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(providerOperation, operation)) throw new OperationCanceledException();
        committingRotation = operation;
    }

    internal bool InterruptProviderOperation(CancellationTokenSource operation) {
        var requiresStop = ReferenceEquals(committingRotation, operation);
        operation.Cancel();
        return requiresStop;
    }

    internal Task<T> RunStorage<T>(Func<Task<T>> work, CancellationToken cancellation) => Task.Run(async () => {
        await storageWorker.WaitAsync(cancellation);
        try {
            cancellation.ThrowIfCancellationRequested();
            return await work();
        } finally { storageWorker.Release(); }
    }, cancellation);

    private async Task<(string Generation, string Target, long ExpiresAt)> Prepare(string mode, CancellationToken cancellation) {
        RequireConsent(cancellation);
        var root = Root;
        var caPath = CaPath;
        var endpoint = Path.Combine(manager.Settings.DataPath, "public-ingress.json");
        var identity = await RunStorage(() => {
            using var id = SharingIdentity.Load(root, File.Exists(endpoint));
            cancellation.ThrowIfCancellationRequested();
            var certificate = id.Certificate;
            Settings.Atomic(caPath, certificate);
            return Task.FromResult((Certificate: certificate, Key: id.Key, Fingerprint: id.Fingerprint));
        }, cancellation).WaitAsync(cancellation);
        RequireConsent(cancellation);
        var prepared = await Pipe.Request(mode, "prepare", Args(("cert", identity.Certificate), ("key", identity.Key), ("mode", mode)), cancellation);
        RequireConsent(cancellation);
        var target = SharingPipe.ReadString(prepared, "ingressUrl");
        var fingerprint = SharingPipe.ReadString(prepared, "fingerprint256")?.Replace(":", "", StringComparison.Ordinal);
        var idValue = SharingPipe.ReadString(prepared, "generation");
        var expiry = SharingPipe.Field(prepared, "expiresAt");
        if (target == null || !Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != IPAddress.Loopback.ToString() || target != "https://127.0.0.1:" + uri.Port ||
            !string.Equals(identity.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(idValue) ||
            expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt64(out var expiresAt) ||
            expiresAt < 0 || expiresAt > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            throw new IOException("Switchboard returned an unexpected private sharing endpoint.");
        return (idValue, target, expiresAt);
    }

    internal async Task Start(bool resetFailures = true, bool explicitStart = true) {
        if (!CanStart || (!explicitStart && Mode == Stable && Reservation?.ExplicitStart == true)) return;
        var mode = Mode;
        autoInstance = Pipe.Instance;
        retryOnReplacement = true;
        if (resetFailures) failures = 0;
        reconnectFailures = 0;
        var operation = BeginOperation();
        var cancellation = operation.Token;
        var core = owner;
        Report("Installing or checking the Cloudflare helper…");
        try {
            await RetireConnector(helper);
            RememberCore(cancellation);
            RequireConsent(cancellation);
            PrepareStorage();
            var root = Root;
            var exe = await RunStorage(() => CloudflareHelper.Install(root, cancellation), cancellation);
            var saved = mode == Stable ? Reservation : null;
            var token = saved == null ? null : await RunStorage(() => Task.FromResult(Credential(saved).Read()), cancellation);
            RequireConsent(cancellation);
            if (mode == Stable && (saved == null || string.IsNullOrEmpty(token)))
                throw new StableEndpointRecoveryException();
            var launch = Path.Combine(Root, $"owned-connector-{Guid.NewGuid():N}.exe");
            using var launchDirectory = WindowsRetentionTree.Pin(Root);
            var launchName = Path.GetFileName(launch);
            string candidate, target;
            long expiresAt;
            using (var pending = await RunStorage(() => {
                using var input = File.OpenRead(exe);
                return Task.FromResult(launchDirectory.CopyPendingImage(launchName + ".pending", input, cancellation));
            }, cancellation)) {
                var published = false;
                try {
                    (candidate, target, expiresAt) = await Prepare(mode, cancellation);
                    RequireOperation(operation, core, cancellation);
                    generation = candidate;
                    if (saved != null && saved.Target != target) throw new StableEndpointRecoveryException();
                    SharingProof.StageBudget(expiresAt);
                    policy.Write(policy.State with {
                        Connector = launch, ConnectorFile = pending.Id, ConnectorNotBefore = DateTime.UtcNow.Ticks,
                        ConnectorProcess = null
                    });
                    pending.Publish(launchDirectory, launchName);
                    published = true;
                } finally {
                    if (!published) pending.DiscardPendingImage();
                }
            }
            RequireOperation(operation, core, cancellation);
            var announcementBudget = Math.Min(30_000, SharingProof.StageBudget(expiresAt));
            var connector = helper = new CloudflareHelper();
            connector.Start(launch, Root, target, CaPath, token);
            policy.Write(policy.State with { ConnectorProcess = connector.ProcessIdentity });
            Report("Checking the public address…");
            var host = saved == null ? await connector.Origin.WaitAsync(TimeSpan.FromMilliseconds(announcementBudget), cancellation) : "https://" + saved.Current.Host;
            RequireConsent(cancellation);
            if (mode == Instant) RememberInstant(host);
            var links = await StageAndCommit(mode, candidate, host, expiresAt, connector, cancellation);
            RequireOwner(mode, connector, cancellation);
            origin = host;
            connector.MarkVerified();
            reconnectFailures = 0;
            nextHealthCheck = Environment.TickCount64 + 5000;
            Report("Online", links);
            if (explicitStart && saved is { ExplicitStart: true } && Reservation == saved) {
                try { Save(saved with { ExplicitStart = false }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                    Report("Online. Automatic start will stay off until the Start requirement can be saved.", links);
                }
            }
            if (explicitStart && !policy.State.AutoEligible) {
                eligibilityPending = true;
                RetryEligibility();
            }
        } catch (Exception error) {
            if (!ReferenceEquals(active, operation) || cancellation.IsCancellationRequested) return;
            retryOnReplacement = false;
            var retired = await Stop(manual: false);
            if (retired) Report(Message(error));
        }
    }

    private Task<bool>? stopTask;

    internal Task<bool> Stop(bool manual = true) {
        if (stopping) return stopTask ?? Task.FromResult(false);
        return stopTask = StopCore(manual);
    }

    private async Task<bool> StopCore(bool manual) {
        if (stopping) return false;
        if (manual) {
            suppressAuto = true;
            retryOnReplacement = false;
        }
        stopping = true;
        restartPending?.Cancel();
        restartPending = null;
        var operation = active;
        eligibilityPending = eligibilityFailed = false;
        active = null;
        operation?.Cancel();
        if (!ReferenceEquals(providerOperation, operation)) providerOperation?.Cancel();
        var connector = helper;
        Report("Stopping…");
        try {
            var ingress = RetireIngress();
            var exited = RetireConnector(connector);
            await Task.WhenAll(ingress, exited);
            helper = null;
            generation = origin = owner = null;
            providerOperation = monitoringOperation = committingRotation = null;
            return true;
        } catch (Exception error) {
            Report(Message(error) + " Retry Stop.");
            return false;
        } finally {
            operation?.Dispose();
            stopping = false;
            if (helper == null && owner == null && connectorShutdown == null) Report("Off");
            else manager.Notify();
        }
    }

    internal void PipeLost(bool closed) {
        Links = null;
        restartPending?.Cancel();
        restartPending = null;
        if (owner == null && active == null && helper == null) return;
        var operation = active;
        eligibilityPending = eligibilityFailed = false;
        active = null;
        operation?.Cancel();
        if (operation != null) FinishProviderOperation(operation);
        operation?.Dispose();
        if (closed) {
            if (helper is { } connector) {
                connector.CloseJob();
                closingConnector = connector;
                connectorShutdown ??= connector.Stop();
            }
            helper = null;
            generation = origin = null;
        }
        Report(closed ? "Off" : "Waiting for the Switchboard runtime…");
    }

    private async Task FinishPreviousConnector() {
        if (closingConnector == null) return;
        if (connectorShutdown == null || connectorShutdown.IsFaulted) connectorShutdown = closingConnector.Stop();
        await connectorShutdown;
        connectorShutdown = null;
        closingConnector = null;
    }

    internal void Observe(JsonElement status) {
        if (!Enabled) {
            if (ShutdownPending && !stopping && Pipe.Instance != lastRecoveryInstance) _ = RetryShutdown();
            return;
        }
        if (stopping) return;
        if (owner != null && Pipe.Instance != owner) {
            var replaced = manager.CoreReplacementConfirmed(owner);
            PipeLost(replaced);
            if (!replaced) return;
        }
        if (owner != null && active == null && !stopping) {
            _ = Stop(manual: false);
            return;
        }
        if (Links != null && generation != null && !monitoring && !providerBusy) {
            var snapshot = SharingPipe.Field(status, "sharing");
            if (SharingPipe.ReadString(snapshot, "state") != "online" ||
                SharingPipe.ReadString(snapshot, "generation") != generation ||
                SharingPipe.ReadString(SharingPipe.Field(snapshot, "urls"), "web") != origin + "/")
                _ = Stop(manual: false);
        }
        if (CanStart && Pipe.Instance != autoInstance && (retryOnReplacement && policy.State.AutoEligible || (policy.State.AutoEligible && Auto && !suppressAuto && CloudflareHelper.Installed(Root)))) {
            _ = Start(explicitStart: false);
        }
    }

    internal async Task Health() {
        if (!Enabled || monitoring || stopping || (Mode == Stable && Reservation?.PendingCutover == true) ||
            helper is not { } connector || active is not { } operation ||
            generation is not { } id || origin is not { } host) return;
        var cancellation = operation.Token;
        if (!connector.Alive) {
            if (await Stop(manual: false) && retryOnReplacement && ++failures <= 3 && CanStart) {
                using var wait = restartPending = new CancellationTokenSource();
                Report("The Cloudflare helper exited. Restarting…");
                try { await Task.Delay(TimeSpan.FromSeconds(failures * 2), wait.Token); }
                catch (OperationCanceledException) { return; }
                finally { if (ReferenceEquals(restartPending, wait)) restartPending = null; }
                if (!suppressAuto && !AutoRequiresStart && CanStart) await Start(resetFailures: false, explicitStart: false);
            }
            return;
        }
        var interruptedRotation = providerOperation != null;
        if (providerOperation is { } rotation) {
            if (!connector.Lost) return;
            if (InterruptProviderOperation(rotation)) {
                await Stop(manual: false);
                return;
            }
        }
        if (Pipe.Instance != owner ||
            (!interruptedRotation && (!connector.Lost || Links == null) && Environment.TickCount64 < nextHealthCheck)) return;
        monitoringOperation = operation;
        try {
            if (!connector.Lost && Links != null) {
                try {
                    var snapshot = await Pipe.Request(Mode, "status", cancellation: cancellation);
                    await SharingProof.VerifyDiscovery(snapshot, host, Mode, id, cancellation);
                    nextHealthCheck = Environment.TickCount64 + 5000;
                    return;
                } catch (Exception) when (!cancellation.IsCancellationRequested) { }
            }
            RequireConsent(cancellation);
            Report("Reconnecting. Public URLs are unavailable.");
            var outcome = await SharingRecovery.Run(Pipe, Mode, id,
                (proof, committing) => ProveAndCommit(Mode, id, host, connector, proof, cancellation, committing), cancellation);
            RequireConsent(cancellation);
            if (outcome.Links == null) {
                nextHealthCheck = Environment.TickCount64 + Math.Min(++reconnectFailures * 3000, 30000);
                var state = outcome.SuspensionConfirmed
                    ? "Public sharing is suspended."
                    : "Couldn’t confirm public sharing stopped. Public URLs are hidden. Use Stop sharing to retry.";
                Report(state + " " + Message(outcome.Failure!));
                return;
            }
            connector.MarkVerified();
            reconnectFailures = 0;
            nextHealthCheck = Environment.TickCount64 + 5000;
            Report("Online", outcome.Links);
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) {
            if (!cancellation.IsCancellationRequested) {
                nextHealthCheck = Environment.TickCount64 + Math.Min(++reconnectFailures * 3000, 30000);
                Report("Couldn’t confirm public sharing stopped. Public URLs are hidden. Use Stop sharing to retry. " + Message(error));
            }
        } finally {
            if (ReferenceEquals(monitoringOperation, operation)) monitoringOperation = null;
        }
    }

    internal async Task<string> VerifyDomain(string account, string zone, string token, CancellationToken cancellation) {
        var epoch = consentEpoch;
        if (!Enabled) throw new OperationCanceledException();
        var result = await CloudflareAccount.Connect(account, zone, token).Domain(cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (!Enabled || epoch != consentEpoch) throw new OperationCanceledException();
        return result;
    }

    internal async Task Setup(string account, string zone, string token, string domain) {
        if (!Available || InUse || Mode != Stable) return;
        var operation = BeginOperation();
        var cancellation = operation.Token;
        var core = owner;
        BeginProviderOperation(operation);
        Report("Setting up Custom Domain Link…");
        try {
            RememberCore(cancellation);
            var provider = CloudflareAccount.Connect(account, zone, token, authorize: () => RequireConsent(cancellation));
            if (await provider.Domain(cancellation) != domain) throw new IOException("The verified domain changed. Review it again.");
            RequireConsent(cancellation);
            PrepareStorage();
            var root = Root;
            await RunStorage(() => CloudflareHelper.Install(root, cancellation), cancellation);
            RequireConsent(cancellation);
            var existing = Reservation;
            if (existing == null && File.Exists(ReservationFile)) throw new StableEndpointRecoveryException();
            if (existing != null && (existing.Account != account || existing.Zone != zone || existing.Domain != domain))
                throw new IOException("Resume setup with the account and zone already reserved on this installation.");
            var (_, target, _) = await Prepare(Stable, cancellation);
            RequireOperation(operation, core, cancellation);
            await Pipe.Request(Stable, "stop", cancellation: cancellation);
            RequireConsent(cancellation);
            if (existing != null && existing.Target != target) throw new StableEndpointRecoveryException();
            var saved = existing ?? new(account, zone, domain, "switchboard-" + Guid.NewGuid().ToString("N"), target, null, NewAddress(domain));
            RequireConsent(cancellation);
            Save(saved);
            if (saved.Tunnel == null) {
                var tunnel = await provider.EnsureTunnel(saved.Name, cancellation);
                SaveProviderFact(operation, saved, saved with { Tunnel = tunnel });
                saved = saved with { Tunnel = tunnel };
            }
            RequireConsent(cancellation);
            await provider.Configure(saved, [saved.Current], CaFile, cancellation);
            RequireConsent(cancellation);
            if (saved.PendingSetupRecord != null && saved.Current.Record != null &&
                !string.Equals(saved.PendingSetupRecord, saved.Current.Record, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The saved setup DNS record conflicts with the current reservation.");
            var setupAddress = saved.Current with { Record = saved.PendingSetupRecord ?? saved.Current.Record };
            var record = await provider.EnsureRecord(saved, setupAddress, cancellation);
            SaveProviderFact(operation, saved, saved with { PendingSetupRecord = record });
            saved = saved with { PendingSetupRecord = record };
            RequireConsent(cancellation);
            var connectorToken = await provider.Connector(saved.Tunnel, cancellation);
            RequireConsent(cancellation);
            await RunStorage(() => {
                Credential(saved).SaveCredential(connectorToken);
                return Task.FromResult(true);
            }, cancellation);
            RequireOperation(operation, core, cancellation);
            Save(saved with { Current = saved.Current with { Record = record }, PendingSetupRecord = null });
            Report("Ready to start");
        } catch (Exception error) {
            if (cancellation.IsCancellationRequested) return;
            if (await Stop(manual: false)) Report(Message(error));
        } finally {
            FinishProviderOperation(operation);
            if (ReferenceEquals(active, operation)) {
                active = null;
                owner = null;
                operation.Dispose();
            }
            manager.Notify();
        }
    }

    internal async Task Regenerate(string? token) {
        if (!Enabled) return;
        var epoch = consentEpoch;
        if (Mode == Instant) {
            if (await Stop(manual: false) && Enabled && epoch == consentEpoch) await Start(explicitStart: false);
            return;
        }
        if (!Available || Reservation is not { Tunnel: not null } saved || token == null || stopping || providerBusy ||
            saved.PriorOwner != null || PendingStableSettingsChange ||
            (InUse && (Links == null || helper == null || monitoring))) return;
        var wasOnline = Links;
        var connector = helper;
        var previousOrigin = origin;
        var previousGeneration = generation;
        var operation = active ?? BeginOperation();
        using var rotation = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        var cancellation = rotation.Token;
        var previousOwner = owner;
        BeginProviderOperation(rotation);
        string? staged = null;
        var cutover = false;
        Report("Checking the replacement address…");
        try {
            RememberCore(cancellation);
            var api = CloudflareAccount.Connect(saved.Account, saved.Zone, token, authorize: () => RequireConsent(cancellation));
            if (await api.Domain(cancellation) != saved.Domain) throw new IOException("Review the Cloudflare domain before changing this link.");
            RequireConsent(cancellation);
            if (saved.Retired != null) {
                await Cleanup(api, saved, cancellation);
                RequireConsent(cancellation);
                Report(connector == null ? "Off" : "Online", wasOnline);
                return;
            }
            var candidate = saved.Candidate ?? NewAddress(saved.Domain);
            Save(saved = saved with { Candidate = candidate });
            await api.Configure(saved, [saved.Current, candidate], CaFile, cancellation);
            RequireConsent(cancellation);
            var record = await api.EnsureRecord(saved, candidate, cancellation);
            candidate = candidate with { Record = record };
            SaveProviderFact(rotation, saved, saved with { Candidate = candidate });
            RequireConsent(cancellation);
            saved = saved with { Candidate = candidate };
            SharingLinks? replacement = null;
            if (connector != null) {
                var prepared = await Prepare(Stable, cancellation);
                RequireOperation(operation, previousOwner, cancellation);
                staged = prepared.Generation;
                if (prepared.Target != saved.Target) throw new StableEndpointRecoveryException();
                var host = "https://" + candidate.Host;
                replacement = await StageAndCommit(Stable, staged, host, prepared.ExpiresAt, connector, cancellation, () => {
                    if (connector.Lost) throw new IOException("The Cloudflare helper lost its connection during rotation.");
                    if (previousOwner == null || previousGeneration == null)
                        throw new IOException("The previous public address could not be identified.");
                    MarkRotationCommit(rotation);
                    Save(saved = saved with { PendingCutover = true, Cutover = new(previousOwner, previousGeneration, staged) });
                });
                RequireOperation(operation, previousOwner, cancellation);
                RequireOwner(Stable, connector, cancellation);
                generation = staged;
                origin = host;
            }
            RequireConsent(cancellation);
            saved = PublishCutover(saved, candidate);
            if (ReferenceEquals(committingRotation, rotation)) committingRotation = null;
            cutover = true;
            Report("New address reserved. Update bookmarks and client settings.", replacement);
            try { await Cleanup(api, saved, cancellation); }
            catch (Exception) when (!cancellation.IsCancellationRequested) {
                Report("The previous address is blocked. Cloudflare cleanup is pending.", replacement);
            }
        } catch (Exception error) {
            if (cancellation.IsCancellationRequested) return;
            if (ReferenceEquals(committingRotation, rotation) && !cutover) {
                try {
                    if (connector == null || saved.Cutover is not { } pending || saved.Candidate is not { } candidate)
                        throw new IOException("The saved cutover could not be identified.");
                    void VerifyOwner() {
                        RequireOwner(Stable, connector, cancellation);
                        if (Pipe.Instance != pending.Instance || connector.Lost)
                            throw new IOException("The runtime changed during cutover.");
                    }
                    var result = await SharingRecovery.ResolveCutover(Pipe, pending, saved.Current, candidate, VerifyOwner, cancellation);
                    if (result.CandidateActive) {
                        PublishCutover(saved, candidate);
                        generation = pending.CandidateGeneration;
                        origin = "https://" + candidate.Host;
                        Report("New address reserved. Finish Cloudflare cleanup to retire the previous address.", result.Links);
                    } else {
                        Save(saved with { PendingCutover = false, Cutover = null });
                        Report("The previous address is still online. Retry Regenerate to replace it.", result.Links);
                    }
                } catch (Exception) when (!cancellation.IsCancellationRequested) {
                    Report("The active address could not be confirmed. Stop sharing before recovering the saved replacement.");
                }
            } else if (!cutover) {
                if (connector is { Alive: true, Lost: true }) {
                    await Health();
                    return;
                }
                if (connector != null && previousOrigin != null && previousGeneration != null) {
                    try {
                        void VerifyOwner() {
                            RequireOwner(Stable, connector, cancellation);
                            if (Pipe.Instance != previousOwner || generation != previousGeneration || origin != previousOrigin || connector.Lost)
                                throw new IOException("The original Stable Link changed during rotation.");
                        }
                        wasOnline = await SharingRecovery.PreservePrevious(Pipe, staged, previousGeneration, previousOrigin,
                            VerifyOwner, cancellation);
                    } catch (Exception) when (!cancellation.IsCancellationRequested) {
                        await Stop(manual: false);
                        return;
                    } catch (Exception) when (cancellation.IsCancellationRequested) { return; }
                }
                if (!cancellation.IsCancellationRequested) Report(Message(error), wasOnline);
            }
        } finally {
            FinishProviderOperation(rotation);
            if (helper == null && ReferenceEquals(active, operation)) {
                active = null;
                owner = null;
                operation.Dispose();
            }
            manager.Notify();
        }
    }

    private StableReservation PublishCutover(StableReservation saved, StableAddress candidate) {
        var published = saved with { Current = candidate, Candidate = null, Retired = saved.Current,
            PendingCutover = false, Cutover = null };
        PublishReservation(published);
        return published;
    }

    private async Task Cleanup(CloudflareAccount api, StableReservation saved, CancellationToken cancellation) {
        if (saved.Retired == null) return;
        await api.Configure(saved, [saved.Current], CaFile, cancellation);
        RequireConsent(cancellation);
        await api.DeleteRecord(saved, saved.Retired, cancellation);
        RequireConsent(cancellation);
        Save(saved with { Retired = null });
    }

    private async Task<SharingLinks> StageAndCommit(string mode, string id, string host, long expiresAt,
        CloudflareHelper connector, CancellationToken cancellation, Action? committing = null) {
        await SharingProof.AwaitPublication(host, expiresAt, cancellation);
        RequireOwner(mode, connector, cancellation);
        if (committing != null && connector.Lost)
            throw new IOException("The Cloudflare helper lost its connection during rotation.");
        SharingProof.StageBudget(expiresAt);
        var proof = await Pipe.Request(mode, "stage", Args(("generation", id), ("origin", host)), cancellation);
        return await ProveAndCommit(mode, id, host, connector, proof, cancellation, committing);
    }

    private async Task<SharingLinks> ProveAndCommit(string mode, string id, string host, CloudflareHelper connector,
        JsonElement staged, CancellationToken cancellation, Action? committing = null) {
        var proof = await SharingProof.Attest(staged, host, id, cancellation);
        RequireOwner(mode, connector, cancellation);
        committing?.Invoke();
        var status = await Pipe.Request(mode, "commit", Args(("generation", id), ("proof", proof)), cancellation);
        RequireConsent(cancellation);
        var verified = await SharingProof.VerifyDiscovery(status, host, mode, id, cancellation);
        RequireOwner(mode, connector, cancellation);
        return verified;
    }

    private void RequireOwner(string mode, CloudflareHelper connector, CancellationToken cancellation) {
        RequireConsent(cancellation);
        if (owner != Pipe.Instance || !ReferenceEquals(helper, connector) || Mode != mode || !connector.Alive)
            throw new IOException("The Cloudflare helper or Switchboard runtime changed during verification.");
    }

    internal void RequireOperation(CancellationTokenSource operation, string? core, CancellationToken cancellation) {
        RequireConsent(cancellation);
        if (!ReferenceEquals(active, operation) || owner != core)
            throw new OperationCanceledException("The owning Public Sharing operation changed.", cancellation);
    }

    private void RememberInstant(string host) {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(host)));
        var file = Path.Combine(Root, "used-instant.txt");
        var previous = File.Exists(file) ? File.ReadAllLines(file) : [];
        if (previous.Contains(digest, StringComparer.Ordinal)) throw new IOException("Cloudflare reused a previously seen Instant Link. Start again for a new address.");
        Settings.Atomic(file, string.Join("\n", previous.Append(digest)) + "\n");
    }

    private static bool ValidReservation(StableReservation? value) {
        if (value is not { Domain.Length: > 0, Name.Length: > 12, Current: not null } ||
            !CloudflareAccount.Id(value.Account) || !CloudflareAccount.Id(value.Zone) ||
            !value.Name.StartsWith("switchboard-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(value.Name[12..], "N", out _) ||
            (value.Tunnel != null && !Guid.TryParseExact(value.Tunnel, "D", out _)) ||
            (value.PendingCutover && value.Candidate?.Record == null) ||
            (value.Cutover != null && (!value.PendingCutover || string.IsNullOrEmpty(value.Cutover.Instance) ||
                string.IsNullOrEmpty(value.Cutover.PreviousGeneration) || string.IsNullOrEmpty(value.Cutover.CandidateGeneration))) ||
            (value.PriorOwner != null && (value.PriorOwner.PriorOwner != null ||
                !ValidReservation(value.PriorOwner) || value.PriorOwner.Tunnel == null ||
                value.PriorOwner.Current.Record == null || value.PriorOwner.Tunnel == value.Tunnel)) ||
            (value.PendingSetupRecord != null && !CloudflareAccount.Id(value.PendingSetupRecord)) ||
            !Uri.TryCreate(value.Target, UriKind.Absolute, out var url) || url.Port <= 0 ||
            value.Target != "https://127.0.0.1:" + url.Port)
            return false;
        var entries = new[] { value.Current, value.Candidate, value.Retired }.OfType<StableAddress>().ToArray();
        return entries.Select(entry => entry.Host).Distinct(StringComparer.Ordinal).Count() == entries.Length &&
            entries.All(entry => entry.Host != null && entry.Host.EndsWith("." + value.Domain, StringComparison.Ordinal) &&
                System.Text.RegularExpressions.Regex.IsMatch(entry.Host, @"^switchboard-[a-f0-9]{16}\.[a-z0-9.-]+\z") &&
                (entry.Record == null || CloudflareAccount.Id(entry.Record)));
    }

    private void SaveProviderFact(CancellationTokenSource operation, StableReservation expected, StableReservation value) {
        // A provider reply may arrive after opt-out. Attach the identity only to
        // the unchanged transaction so a later setup/recovery can resume it.
        if (ReferenceEquals(providerOperation, operation) && Reservation == expected) Save(value);
    }

    private void Save(StableReservation value) => Settings.Atomic(ReservationFile, JsonSerializer.Serialize(value));
    private static StableAddress NewAddress(string domain) => new("switchboard-" + Guid.NewGuid().ToString("N")[..16] + "." + domain);
    private static GithubTokenStore Credential(StableReservation saved) => saved.ConnectorVersion is Guid version
        ? new($"Switchboard/CloudflareConnectorVersion/{saved.Tunnel}/{version:N}")
        : new("Switchboard/CloudflareConnector/" + saved.Name);
    private static Dictionary<string, string> Args(params (string Name, string Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value);

    private static string Message(Exception error) => error switch {
        StableEndpointRecoveryException => "Custom Domain Link needs local recovery of its saved endpoint and TLS identity.",
        TimeoutException => "The public sharing request timed out.",
        System.Net.Http.HttpRequestException => "The public HTTPS or Cloudflare request failed. Check connectivity and retry.",
        IOException => error.Message,
        _ => "Public sharing could not complete. Check the Cloudflare settings and retry."
    };
}
