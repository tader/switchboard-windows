using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Switchboard;

internal static class SharingRecovery {
    internal sealed record Outcome(SharingLinks? Links, bool SuspensionConfirmed, Exception? Failure);

    internal static async Task<(bool CandidateActive, SharingLinks Links)> ResolveCutover(SharingPipe pipe,
        StableCutover pending, StableAddress previous, StableAddress candidate, Action requireOwner,
        CancellationToken cancellation, HttpClient? client = null) {
        const string mode = "stable";
        requireOwner();
        var status = await pipe.Request(mode, "status", cancellation: cancellation);
        requireOwner();
        if (SharingPipe.ReadString(status, "instance") != pending.Instance ||
            SharingPipe.ReadString(status, "state") != "online" ||
            SharingPipe.ReadString(status, "mode") != mode ||
            pending.PreviousGeneration == pending.CandidateGeneration)
            throw new IOException("The active Cloudflare address could not be identified.");
        var generation = SharingPipe.ReadString(status, "generation");
        if (generation == pending.CandidateGeneration) {
            var links = await SharingProof.VerifyDiscovery(status, "https://" + candidate.Host, mode, generation,
                cancellation, client);
            requireOwner();
            return (true, links);
        }
        if (generation == pending.PreviousGeneration &&
            SharingPipe.ReadString(SharingPipe.Field(status, "urls"), "web") == "https://" + previous.Host + "/")
            return (false, await PreservePrevious(pipe, pending.CandidateGeneration, generation,
                "https://" + previous.Host, requireOwner, cancellation, client));
        throw new IOException("The runtime reported an unknown public address.");
    }

    internal static async Task<SharingLinks> PreservePrevious(SharingPipe pipe, string? candidate, string generation,
        string origin, Action requireOwner, CancellationToken cancellation, HttpClient? client = null) {
        const string mode = "stable";
        requireOwner();
        var instance = pipe.Instance;
        if (candidate == generation) throw new IOException("The candidate matches the active Stable Link.");
        if (candidate != null) {
            try {
                await pipe.Request(mode, "revoke", new Dictionary<string, string> { ["generation"] = candidate }, cancellation);
            } catch (IOException) {
                // The core can expire the candidate before its revoke arrives.
            }
        }
        requireOwner();
        var status = await pipe.Request(mode, "status", cancellation: cancellation);
        if (SharingPipe.ReadString(status, "instance") != instance)
            throw new IOException("Switchboard returned a different runtime during rotation recovery.");
        var links = await SharingProof.VerifyDiscovery(status, origin, mode, generation, cancellation, client);
        requireOwner();
        return links;
    }

    internal static async Task<Outcome> Run(SharingPipe pipe, string mode, string generation,
        Func<JsonElement, Action, Task<SharingLinks>> proveAndCommit, CancellationToken cancellation) {
        var args = new Dictionary<string, string> { ["generation"] = generation };
        var suspended = false;
        var commitAttempted = false;
        async Task Suspend() {
            var reply = await pipe.Request(mode, "suspend", args, cancellation);
            if (SharingPipe.ReadString(reply, "state") != "suspended" ||
                SharingPipe.ReadString(reply, "generation") != generation ||
                SharingPipe.ReadString(reply, "mode") != mode ||
                SharingPipe.Field(reply, "urls").ValueKind != JsonValueKind.Undefined)
                throw new IOException("Switchboard did not acknowledge suspension of this link.");
            suspended = true;
        }

        try {
            await Suspend();
            var proof = await pipe.Request(mode, "recover", args, cancellation);
            var links = await proveAndCommit(proof, () => {
                commitAttempted = true;
                suspended = false;
            });
            cancellation.ThrowIfCancellationRequested();
            return new(links, false, null);
        } catch (Exception failure) {
            cancellation.ThrowIfCancellationRequested();
            if (commitAttempted) {
                try { await Suspend(); }
                catch (Exception) { cancellation.ThrowIfCancellationRequested(); }
            }
            return new(null, suspended, failure);
        }
    }
}
