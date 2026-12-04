using System.IO;
using System.Text.Json;

namespace Switchboard;

// Read, request and reset are called on the manager's dispatcher.
internal sealed class SharingPipe(Func<object, CancellationToken, Task> send) {
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private string? instance;
    private long epoch;
    private HashSet<string> modes = new(StringComparer.Ordinal);

    internal static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    internal static string? ReadString(JsonElement value, string name) {
        var field = Field(value, name);
        return field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }

    private static bool SupportsV2(JsonElement capabilities) {
        var protocol = Field(capabilities, "protocol");
        return protocol.ValueKind == JsonValueKind.Number && protocol.TryGetDouble(out var number) && number == 2 &&
            Field(capabilities, "priorityStop").ValueKind == JsonValueKind.True;
    }

    internal bool AcceptStatus(JsonElement message) {
        if (ReadString(message, "event") != "status") return false;
        var core = Field(message, "sharing");
        var next = ReadString(core, "instance");
        if (!SupportsV2(Field(message, "sharingBridge")) || !SupportsV2(core) ||
            ReadString(core, "ingress") != "loopback-tls" || ReadString(core, "proof") != "manager-https-v2" ||
            Field(message, "ready").ValueKind != JsonValueKind.True ||
            ReadString(message, "lifecycle") != "open" || string.IsNullOrEmpty(next))
            return Reset();

        var advertised = Field(core, "modes");
        var supported = new HashSet<string>(StringComparer.Ordinal);
        if (advertised.ValueKind == JsonValueKind.Array)
            foreach (var mode in advertised.EnumerateArray())
                if (mode.ValueKind == JsonValueKind.String && mode.GetString() is "instant" or "stable")
                    supported.Add(mode.GetString()!);
        if (next == instance && modes.SetEquals(supported)) return false;
        Reset();
        instance = next;
        modes = supported;
        return true;
    }

    internal string? Instance => instance;

    internal bool Supports(string mode) => instance != null && modes.Contains(mode);

    internal bool AcceptResult(JsonElement message) {
        var id = ReadString(message, "requestId");
        if (id == null || !pending.TryGetValue(id, out var request)) return false;
        if (!SupportsV2(Field(message, "sharingBridge"))) {
            return Reset();
        }
        request.TrySetResult(message.Clone());
        return false;
    }

    internal bool Reset() {
        var changed = instance != null;
        instance = null;
        modes.Clear();
        CancelPending();
        return changed;
    }

    private void CancelPending() {
        epoch++;
        foreach (var request in pending.Values) request.TrySetCanceled();
        pending.Clear();
    }

    internal async Task<JsonElement> Request(string mode, string operation,
        IReadOnlyDictionary<string, string>? arguments = null, CancellationToken cancellation = default) {
        if (instance is not { } current || (operation != "stop" && !Supports(mode)))
            throw new InvalidOperationException("Public Sharing requires a compatible, ready Switchboard runtime.");
        cancellation.ThrowIfCancellationRequested();
        if (operation == "stop") CancelPending();
        var requestEpoch = epoch;
        var id = Guid.NewGuid().ToString("N");
        var payload = new Dictionary<string, object?> { ["protocol"] = 2, ["instance"] = current, ["operation"] = operation };
        if (arguments != null)
            foreach (var argument in arguments) payload.Add(argument.Key, argument.Value);

        var request = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.Add(id, request);
        try {
            await send(new { action = "public-sharing", requestId = id, payload }, cancellation);
            var reply = await request.Task.WaitAsync(TimeSpan.FromSeconds(35), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (requestEpoch != epoch) throw new OperationCanceledException();
            if (Field(reply, "error").ValueKind != JsonValueKind.Undefined) {
                if (ReadString(reply, "code") == "stable_endpoint_recovery_required")
                    throw new StableEndpointRecoveryException();
                throw new IOException("Public Sharing could not complete the request. Retry when Switchboard is idle.");
            }
            if (operation == "stop" && (ReadString(reply, "instance") != current || ReadString(reply, "state") != "off" ||
                Field(reply, "urls").ValueKind != JsonValueKind.Undefined))
                throw new IOException("Switchboard could not confirm that public access is off.");
            return reply;
        } finally {
            pending.Remove(id);
        }
    }
}

internal sealed class StableEndpointRecoveryException() :
    IOException("Custom Domain Link needs local recovery of its saved endpoint and TLS identity.");
