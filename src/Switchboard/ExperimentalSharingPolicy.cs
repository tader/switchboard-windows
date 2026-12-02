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
        Process process;
        try { process = Process.GetProcessById(Pid); }
        catch (ArgumentException) { return true; }
        using (process) return process.HasExited || Capture(process) != this;
    }
}

internal sealed record SharingConsent([property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool SessionOpen, [property: JsonRequired] bool AutoEligible,
    [property: JsonRequired] bool ShutdownPending, string? Core, SharingProcess? Process, string? Connector,
    WindowsRetentionTree.Identity? ConnectorFile = null, long ConnectorNotBefore = 0,
    SharingProcess? ConnectorProcess = null, SharingProcess? LegacyProcess = null,
    bool LegacyOwnerUnresolved = false, SharingProcess[]? LegacyProcesses = null, bool OriginalIdentityInvalid = false, int? UnresolvedOriginalPid = null, int LegacyRecordsPending = 0, bool ConnectorEvidenceUnresolved = false, SharingProcess[]? ProvisionalLegacyProcesses = null, int LegacyRecordsInspected = 0);

internal sealed class ExperimentalSharingPolicy {
    private readonly string file;
    internal SharingConsent State { get; private set; }

    internal ExperimentalSharingPolicy(string folder, bool legacy) {
        file = Path.Combine(folder, "experimental-sharing.json");
        var fallback = new SharingConsent(false, false, false, legacy, null, null, null);
        try {
            using var stream = File.OpenRead(file);
            using var document = JsonDocument.Parse(stream);
            State = Read(document.RootElement);
        } catch (FileNotFoundException) { State = fallback; }
        catch (DirectoryNotFoundException) { State = fallback; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) {
            State = fallback with {
                SessionOpen = true, ShutdownPending = true, OriginalIdentityInvalid = true,
                ConnectorEvidenceUnresolved = true
            };
        }
    }

    private static SharingConsent Read(JsonElement root) {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        bool damaged = false;
        T? Take<T>(string name) {
            if (!root.TryGetProperty(name, out var value)) return default;
            try { return value.Deserialize<T>(); }
            catch (JsonException) { damaged = true; return default; }
        }

        bool Unresolved(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.False;

        var enabled = Take<bool?>(nameof(SharingConsent.Enabled));
        var session = Take<bool?>(nameof(SharingConsent.SessionOpen));
        var eligible = Take<bool?>(nameof(SharingConsent.AutoEligible));
        var pending = Take<bool?>(nameof(SharingConsent.ShutdownPending));
        var core = Take<string>(nameof(SharingConsent.Core));
        var process = Take<SharingProcess>(nameof(SharingConsent.Process));
        var originalInvalid = Unresolved(nameof(SharingConsent.OriginalIdentityInvalid));
        var unresolvedPid = Take<int?>(nameof(SharingConsent.UnresolvedOriginalPid));
        bool Malformed(string name) => root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;
        bool invalidFallback = unresolvedPid is not > 0 && Malformed(nameof(SharingConsent.UnresolvedOriginalPid));
        if (invalidFallback) {
            originalInvalid = true;
            unresolvedPid = null;
        }
        if ((process?.Complete != true || string.IsNullOrWhiteSpace(core)) &&
            (Malformed(nameof(SharingConsent.Core)) || Malformed(nameof(SharingConsent.Process)))) {
            originalInvalid = true;
            if (!invalidFallback && process is { Pid: > 0, Complete: false }) unresolvedPid = process.Pid;
            else if (!invalidFallback && process == null && root.TryGetProperty(nameof(SharingConsent.Process), out var raw) && raw.ValueKind == JsonValueKind.Object &&
                raw.TryGetProperty(nameof(SharingProcess.Pid), out var pid) && pid.ValueKind == JsonValueKind.Number &&
                pid.TryGetInt32(out int parsed) && parsed > 0)
                unresolvedPid = parsed;
            if (process?.Complete != true) process = null;
            if (string.IsNullOrWhiteSpace(core)) core = null;
        }

        var connector = Take<string>(nameof(SharingConsent.Connector));
        var image = Take<WindowsRetentionTree.Identity>(nameof(SharingConsent.ConnectorFile));
        if (image != null && (image.FileId == null ||
            !System.Text.RegularExpressions.Regex.IsMatch(image.FileId, @"\A[0-9A-Fa-f]{32}\z"))) image = null;
        var launchTime = Take<long>(nameof(SharingConsent.ConnectorNotBefore));
        var connectorProcess = Take<SharingProcess>(nameof(SharingConsent.ConnectorProcess));
        var connectorUnknown = Unresolved(nameof(SharingConsent.ConnectorEvidenceUnresolved));
        if (connector != null && (!Path.IsPathFullyQualified(connector) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(connector), @"\Aowned-connector-[0-9a-f]{32}\.exe\z"))) {
            connectorUnknown = true;
            connector = null;
        }
        connectorUnknown |= (connector == null && (Malformed(nameof(SharingConsent.Connector)) || image != null ||
            Malformed(nameof(SharingConsent.ConnectorFile)) || connectorProcess != null ||
            Malformed(nameof(SharingConsent.ConnectorProcess)) || launchTime != 0)) ||
            (image == null && Malformed(nameof(SharingConsent.ConnectorFile)));
        if (connectorProcess is { Complete: false }) {
            connectorUnknown = true;
            connectorProcess = null;
        }
        if (connectorProcess == null && Malformed(nameof(SharingConsent.ConnectorProcess))) connectorUnknown = true;

        var recordBits = Take<int?>(nameof(SharingConsent.LegacyRecordsPending));
        var records = recordBits ?? (root.TryGetProperty(nameof(SharingConsent.LegacyRecordsPending), out _) ? 3 : 0);
        var legacyUnknown = Unresolved(nameof(SharingConsent.LegacyOwnerUnresolved));
        var inspectedBits = Take<int?>(nameof(SharingConsent.LegacyRecordsInspected));
        bool invalidInspection = root.TryGetProperty(nameof(SharingConsent.LegacyRecordsInspected), out _) &&
            inspectedBits is not (>= 0 and <= 3);
        bool unreadableLegacyFlag = root.TryGetProperty(nameof(SharingConsent.LegacyOwnerUnresolved), out var legacyFlag) &&
            legacyFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False);
        var inspected = invalidInspection || unreadableLegacyFlag ? 0 : inspectedBits ?? 0;
        legacyUnknown |= invalidInspection;
        if (records is < 0 or > 3) { records = 3; legacyUnknown = true; }
        var legacy = new HashSet<SharingProcess>();
        void AddLegacy(JsonElement entry, HashSet<SharingProcess> target) {
            SharingProcess? candidate = null;
            try { candidate = entry.Deserialize<SharingProcess>(); } catch (JsonException) { }
            if (candidate?.Complete == true) target.Add(candidate);
            else { damaged = true; legacyUnknown = true; records |= 3; }
        }
        if (Malformed(nameof(SharingConsent.LegacyProcess))) AddLegacy(root.GetProperty(nameof(SharingConsent.LegacyProcess)), legacy);
        var provisional = new HashSet<SharingProcess>();
        ReadOwners(nameof(SharingConsent.LegacyProcesses), legacy);
        ReadOwners(nameof(SharingConsent.ProvisionalLegacyProcesses), provisional);
        void ReadOwners(string name, HashSet<SharingProcess> target) {
            if (!Malformed(name)) return;
            var entries = root.GetProperty(name);
            if (entries.ValueKind == JsonValueKind.Array)
                foreach (var entry in entries.EnumerateArray()) AddLegacy(entry, target);
            else { damaged = true; legacyUnknown = true; records |= 3; }
        }

        bool recover = damaged || originalInvalid || connectorUnknown || enabled == null || session == null ||
            eligible == null || pending == null || (enabled == true && pending == true) ||
            (enabled == false && eligible == true) || records != 0 || legacyUnknown || provisional.Count != 0;
        return new SharingConsent(!recover && enabled == true, recover || session == true,
            !recover && eligible == true, recover || pending == true, core, process, connector, image, launchTime,
            connectorProcess, LegacyOwnerUnresolved: legacyUnknown, LegacyProcesses: legacy.ToArray(),
            OriginalIdentityInvalid: originalInvalid, UnresolvedOriginalPid: unresolvedPid,
            LegacyRecordsPending: records, ConnectorEvidenceUnresolved: connectorUnknown, ProvisionalLegacyProcesses: provisional.ToArray(),
            LegacyRecordsInspected: inspected);
    }

    internal void Write(SharingConsent value) {
        Settings.PrivateFolder(Path.GetDirectoryName(file)!);
        Settings.Atomic(file, JsonSerializer.Serialize(value));
        State = value;
    }
}
