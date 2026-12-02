using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Switchboard;

internal sealed record SharingProcess(int Pid, long Created) {
    internal static SharingProcess Capture(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks);

    internal bool Complete => Pid > 0 && Created > DateTime.UnixEpoch.Ticks && Created <= DateTime.UtcNow.Ticks;

    internal static int ReadPid(JsonElement value) {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("pid", out var pid) ||
            pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out var result) || result <= 0)
            throw new IOException("The runtime process ID was invalid.");
        return result;
    }

    internal bool Exited() {
        if (!Complete) throw new IOException("The recorded process identity is incomplete.");
        try {
            using var process = Process.GetProcessById(Pid);
            return process.HasExited || Capture(process) != this;
        } catch (ArgumentException) { return true; }
    }
}

internal sealed record SharingConsent([property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool SessionOpen, [property: JsonRequired] bool AutoEligible,
    [property: JsonRequired] bool ShutdownPending, string? Core, SharingProcess? Process, string? Connector,
    WindowsRetentionTree.Identity? ConnectorFile = null, long ConnectorNotBefore = 0,
    SharingProcess? ConnectorProcess = null, SharingProcess? LegacyProcess = null,
    bool LegacyOwnerUnresolved = false, SharingProcess[]? LegacyProcesses = null, bool OriginalIdentityInvalid = false, int? UnresolvedOriginalPid = null);

internal sealed class ExperimentalSharingPolicy {
    private readonly string file;
    internal SharingConsent State { get; private set; }

    internal ExperimentalSharingPolicy(string folder, bool legacy) {
        file = Path.Combine(folder, "experimental-sharing.json");
        var fallback = new SharingConsent(false, false, false, legacy, null, null, null);
        try {
            using var stream = File.OpenRead(file);
            State = JsonSerializer.Deserialize<SharingConsent>(stream) ?? throw new JsonException();
            if ((State.Enabled && State.ShutdownPending) ||
                (!State.Enabled && State.AutoEligible) || (State.Connector != null &&
                    (!Path.IsPathFullyQualified(State.Connector) ||
                        !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(State.Connector),
                            @"\Aowned-connector-[0-9a-f]{32}\.exe\z"))))
                throw new JsonException();
            if ((State.Core != null || State.Process != null) &&
                (string.IsNullOrWhiteSpace(State.Core) || State.Process?.Complete != true)) {
                State = State with {
                    Enabled = false, SessionOpen = true, AutoEligible = false, ShutdownPending = true,
                    Core = null, Process = null, OriginalIdentityInvalid = true,
                    UnresolvedOriginalPid = State.Process is { Pid: > 0 } process ? process.Pid : State.UnresolvedOriginalPid
                };
            }
            if (State.ConnectorProcess is { Complete: false } || State.LegacyProcess is { Complete: false } ||
                State.LegacyProcesses?.Any(process => process?.Complete != true) == true)
                throw new JsonException();
        } catch (FileNotFoundException) { State = fallback; }
        catch (DirectoryNotFoundException) { State = fallback; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) {
            State = fallback with { SessionOpen = true, ShutdownPending = true };
        }
    }

    internal void Write(SharingConsent value) {
        Settings.PrivateFolder(Path.GetDirectoryName(file)!);
        Settings.Atomic(file, JsonSerializer.Serialize(value));
        State = value;
    }
}
