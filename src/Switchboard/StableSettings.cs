using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Switchboard;

internal sealed partial class PublicSharing {
    private sealed record SettingsTransaction(StableReservation Original, StableReservation Draft, Guid Version, string? ProbeRecord = null);

    private string SettingsTransactionFile => Path.Combine(Root, "stable-settings.json");
    private string AbandonedSettingsFile(Guid version) => Path.Combine(Root, $"stable-abandoned-{version:N}.json");
    internal sealed record AbandonedStableChange(Guid Version, StableReservation Draft);

    internal bool CanEditStableSettings => Available && Mode == Stable && !providerBusy && !stopping &&
        (!InUse || Links != null) &&
        Reservation is { Tunnel: not null, Current.Record: not null, Candidate: null, Retired: null, PriorOwner: null };

    internal async Task<bool> StopForStableReplacement(StableReservation expected) {
        if (!Enabled || Mode != Stable || stopping || providerBusy || Reservation != expected) return false;
        PublishReservation(expected with { ExplicitStart = true });
        return await Stop();
    }

    private static GithubTokenStore ManagementCredential(StableReservation saved, Guid version) =>
        new($"Switchboard/CloudflareManagement/{saved.Name}/{saved.Account}/{saved.Zone}/{version:N}");

    internal static string? ReadManagementCredential(StableReservation saved) {
        if (saved.ManagementVersion is not Guid version) return null;
        return ManagementCredential(saved, version).Read() ??
            throw new IOException("The saved Cloudflare management token is missing. Enter a token to recover access.");
    }

    internal async Task UpdateStableSettings(StableReservation expected, string account, string zone, string token,
        string domain, CancellationToken cancellation, HttpClient? transport = null) {
        if (!Enabled || Mode != Stable || stopping || providerBusy || (InUse && Links == null) ||
            expected is not { Tunnel: not null, Current.Record: not null, Candidate: null, Retired: null, PriorOwner: null } ||
            Reservation != expected)
            throw new IOException("The reserved link changed. Reopen Cloudflare settings.");
        account = account.ToLowerInvariant();
        zone = zone.ToLowerInvariant();
        var replace = !string.Equals(expected.Account, account, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(expected.Zone, zone, StringComparison.OrdinalIgnoreCase);
        if (replace && (InUse || !expected.ExplicitStart || !ingressRetired || !connectorRetired))
            throw new IOException("Confirm Stop sharing before replacing the reserved address.");

        var epoch = ConsentEpoch;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var tokenCancellation = operation.Token;
        void CheckCurrent() {
            tokenCancellation.ThrowIfCancellationRequested();
            if (!Allows(epoch) || Reservation != expected || Mode != Stable || !ReferenceEquals(providerOperation, operation))
                throw new IOException("The reserved link changed. Reopen Cloudflare settings.");
        }
        void Record(SettingsTransaction value) {
            CheckCurrent();
            WriteSettingsTransaction(value);
        }

        BeginProviderOperation(operation);
        try {
            var api = CloudflareAccount.Connect(account, zone, token, transport, CheckCurrent);
            if (await api.Domain(tokenCancellation) != domain || (!replace && domain != expected.Domain))
                throw new IOException("The verified Cloudflare domain changed. Verify it again.");
            var transaction = LoadSettingsTransaction();
            if (transaction != null && transaction.Version == expected.ManagementVersion &&
                transaction.Draft.Name == expected.Name) {
                RetireRotatedManagementCredential(transaction);
                File.Delete(SettingsTransactionFile);
                transaction = null;
            }
            if (transaction != null && ((transaction.Original with { ExplicitStart = expected.ExplicitStart }) != expected ||
                !string.Equals(transaction.Draft.Account, account, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(transaction.Draft.Zone, zone, StringComparison.OrdinalIgnoreCase) || transaction.Draft.Domain != domain))
                throw new IOException("Retry the pending Cloudflare settings change with its original account and zone.");
            if (transaction == null) {
                var version = Guid.NewGuid();
                var draft = replace
                    ? new StableReservation(account, zone, domain, "switchboard-" + Guid.NewGuid().ToString("N"),
                        expected.Target, null, NewAddress(domain), ManagementVersion: version,
                        ConnectorVersion: version, ExplicitStart: true, PriorOwner: expected)
                    : expected with { ManagementVersion = version };
                transaction = new(expected, draft, version);
                Record(transaction);
            }

            var candidate = transaction.Draft;
            if (replace) {
                if (!File.Exists(CaPath)) throw new StableEndpointRecoveryException();
                if (candidate.Tunnel == null) {
                    candidate = candidate with { Tunnel = await api.EnsureTunnel(candidate.Name, tokenCancellation) };
                    Record(transaction = transaction with { Draft = candidate });
                }
                await api.VerifyTunnel(candidate, tokenCancellation);
                await api.Configure(candidate, [candidate.Current], CaFile, tokenCancellation);
                await api.VerifyDedicatedRoute(candidate, CaFile, tokenCancellation);
                candidate = candidate with { Current = candidate.Current with {
                    Record = await api.EnsureRecord(candidate, candidate.Current, tokenCancellation)
                } };
                Record(transaction = transaction with { Draft = candidate });
                var connectorToken = await api.Connector(candidate.Tunnel!, tokenCancellation);
                StageCredential(Credential(candidate), connectorToken);
            } else {
                await api.VerifyTunnel(expected, tokenCancellation);
                await api.EnsureRecord(expected, expected.Current, tokenCancellation);
                await api.Connector(expected.Tunnel!, tokenCancellation);
                var marker = "switchboard-verify-" + transaction.Version.ToString("N");
                await api.WriteProbe(marker + "." + domain, marker, transaction.ProbeRecord,
                    id => Record(transaction = transaction with { ProbeRecord = id }), tokenCancellation);
            }

            CheckCurrent();
            StageCredential(ManagementCredential(candidate, transaction.Version), token);
            CheckCurrent();
            PublishReservation(candidate);
            try {
                RetireRotatedManagementCredential(transaction);
                File.Delete(SettingsTransactionFile);
            } catch (Exception) {
                // The selected version records publication even if journal removal fails.
            }
            if (replace) Report("New address reserved. Select Start to share it.");
            else Report("Cloudflare settings saved.", Links);
        } finally {
            FinishProviderOperation(operation);
            manager.Notify();
        }
    }

    private SettingsTransaction? LoadSettingsTransaction(string? path = null) {
        string json;
        try { json = File.ReadAllText(path ?? SettingsTransactionFile); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        var saved = JsonSerializer.Deserialize<SettingsTransaction>(json);
        if (saved == null || !ValidReservation(saved.Original) || !ValidReservation(saved.Draft) ||
            saved.Draft.ManagementVersion != saved.Version ||
            (saved.ProbeRecord != null && !CloudflareAccount.Id(saved.ProbeRecord)))
            throw new IOException("The pending Cloudflare settings change could not be read.");
        return saved;
    }

    internal bool CanAbandonStableSettings => Enabled && Mode == Stable && !providerBusy && !stopping &&
        PendingStableSettingsChange;

    internal void AbandonStableSettings() {
        if (!CanAbandonStableSettings) throw new IOException("The pending Cloudflare change is no longer available.");
        var transaction = LoadSettingsTransaction() ?? throw new IOException("The pending Cloudflare change could not be read.");
        if (Reservation is not { } current || (transaction.Original with { ExplicitStart = current.ExplicitStart }) != current ||
            transaction.Version == current.ManagementVersion)
            throw new IOException("The pending change no longer matches the reserved address. Its recovery record was kept.");

        // Rename in the same directory so a restart sees either the editable change or its cleanup record.
        File.Move(SettingsTransactionFile, AbandonedSettingsFile(transaction.Version));
        Report("Pending Cloudflare change abandoned. The reserved address was kept.", Links);
        manager.Notify();
    }

    internal IEnumerable<AbandonedStableChange> AbandonedStableChanges() {
        if (!Directory.Exists(Root)) yield break;
        foreach (var path in Directory.EnumerateFiles(Root, "stable-abandoned-*.json")) {
            SettingsTransaction? transaction;
            try { transaction = LoadSettingsTransaction(path); }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { continue; }
            if (transaction != null && path == AbandonedSettingsFile(transaction.Version))
                yield return new(transaction.Version, transaction.Draft);
        }
    }

    internal async Task CleanAbandonedStableChange(Guid version, string token, HttpClient? transport = null) {
        if (!Enabled || Mode != Stable || providerBusy || stopping || Reservation is not { Tunnel: not null } current)
            throw new IOException("Cloudflare cleanup is unavailable. Try again from Public sharing.");
        var path = AbandonedSettingsFile(version);
        var transaction = LoadSettingsTransaction(path);
        if (transaction == null || transaction.Version != version)
            throw new IOException("The abandoned Cloudflare change could not be read.");
        var draft = transaction.Draft;
        var replacement = transaction.Original.Name != draft.Name;
        var selected = new[] { current, current.PriorOwner }.OfType<StableReservation>().ToArray();
        if (selected.Any(saved => saved.ManagementVersion == version || saved.ConnectorVersion == version ||
            (replacement && (saved.Name == draft.Name || (draft.Tunnel != null &&
                string.Equals(saved.Tunnel, draft.Tunnel, StringComparison.OrdinalIgnoreCase))))))
            throw new IOException("The abandoned change overlaps with a reserved link. Its recovery record was kept.");

        using var operation = new CancellationTokenSource();
        var cancellation = operation.Token;
        var epoch = ConsentEpoch;
        void CheckCurrent() {
            cancellation.ThrowIfCancellationRequested();
            if (!Allows(epoch) || Mode != Stable || Reservation != current || !ReferenceEquals(providerOperation, operation))
                throw new IOException("The reserved link changed. Try Cloudflare cleanup again.");
        }
        BeginProviderOperation(operation);
        try {
            var api = CloudflareAccount.Connect(draft.Account, draft.Zone, token, transport, CheckCurrent);
            if (await api.Domain(cancellation) != draft.Domain)
                throw new IOException("Cloudflare could not verify the abandoned change’s original domain.");
            if (replacement) {
                if (draft.ConnectorVersion != version || draft.PriorOwner != transaction.Original)
                    throw new IOException("The abandoned replacement ownership could not be verified.");
                await api.RetireTunnel(draft, current.Tunnel, CaFile, cancellation, unpublished: true);
                CheckCurrent();
                if (draft.Tunnel != null) Credential(draft).Remove();
            } else {
                var marker = "switchboard-verify-" + version.ToString("N");
                await api.RemoveProbe(marker + "." + draft.Domain, marker, transaction.ProbeRecord,
                    id => {
                        CheckCurrent();
                        Settings.Atomic(path, JsonSerializer.Serialize(transaction with { ProbeRecord = id }));
                    }, cancellation);
            }
            CheckCurrent();
            ManagementCredential(draft, version).Remove();
            File.Delete(path);
            Report("Abandoned Cloudflare change cleaned up.", Links);
        } finally {
            FinishProviderOperation(operation);
            manager.Notify();
        }
    }

    private void WriteSettingsTransaction(SettingsTransaction transaction) =>
        Settings.Atomic(SettingsTransactionFile, JsonSerializer.Serialize(transaction));

    internal bool PendingStableSettingsChange {
        get {
            try {
                var journal = LoadSettingsTransaction();
                return journal != null && (Reservation is not { } saved ||
                    journal.Version != saved.ManagementVersion || journal.Draft.Name != saved.Name);
            } catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) {
                return true;
            }
        }
    }

    private void PublishReservation(StableReservation value) {
        try { Save(value); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            if (Reservation != value) throw;
        }
    }

    private static void RetireRotatedManagementCredential(SettingsTransaction transaction) {
        if (transaction.Original.Name == transaction.Draft.Name &&
            transaction.Original.ManagementVersion is Guid previous && previous != transaction.Version)
            ManagementCredential(transaction.Original, previous).Remove();
    }

    private static void StageCredential(GithubTokenStore store, string token) {
        try {
            store.SaveCredential(token);
            if (!string.Equals(store.Read(), token, StringComparison.Ordinal))
                throw new IOException("Could not verify the token in Windows Credential Manager.");
        } catch (Exception error) {
            throw new IOException("Could not save and verify the token in Windows Credential Manager. Retry the change.", error);
        }
    }

    internal async Task FinishStableCleanup(string token) {
        if (!Available || providerBusy || Mode != Stable || Reservation is not { } saved ||
            (saved.PriorOwner == null && saved.Retired == null))
            return;
        var previous = saved.PriorOwner ?? saved;
        using var operation = new CancellationTokenSource();
        var cancellation = operation.Token;
        var epoch = ConsentEpoch;
        void CheckCurrent() {
            cancellation.ThrowIfCancellationRequested();
            if (!Allows(epoch) || Reservation != saved || Mode != Stable)
                throw new IOException("The reserved link changed. Reopen Public sharing.");
        }
        BeginProviderOperation(operation);
        try {
            var api = CloudflareAccount.Connect(previous.Account, previous.Zone, token, authorize: CheckCurrent);
            if (await api.Domain(cancellation) != previous.Domain)
                throw new IOException("The previous Cloudflare domain could not be verified.");
            if (saved.PriorOwner != null) {
                await api.RetireTunnel(previous, saved.Tunnel!, CaFile, cancellation);
                CheckCurrent();
                Save(saved with { PriorOwner = null });
                Credential(previous).Remove();
                if (previous.ManagementVersion is Guid version) ManagementCredential(previous, version).Remove();
            } else {
                await Cleanup(api, saved, cancellation);
            }
            Report("Cloudflare cleanup complete.", Links);
        } catch (Exception error) when (!cancellation.IsCancellationRequested) {
            Report(Message(error), Links);
        } finally {
            FinishProviderOperation(operation);
            manager.Notify();
        }
    }
}
