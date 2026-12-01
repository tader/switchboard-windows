using System.IO;
using System.Text.Json;

namespace Switchboard;

internal static class SharingRecovery {
    internal sealed record Outcome(SharingLinks? Links, bool SuspensionConfirmed, Exception? Failure);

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
