#if APP_UPGRADE_FIXTURE
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;

namespace Switchboard;

internal static class AppUpgradeFixture {
    private static readonly object eventLogLock = new();
    internal static string Feed {
        get {
            var port = ushort.Parse(File.ReadAllText(Path.Combine(Settings.Root, "feed-port")));
            return $"http://127.0.0.1:{port}/";
        }
    }

    internal static void StartLegacyTransfer(string root) {
        var staging = Path.Combine(root, "UpdateDownloads", Guid.NewGuid().ToString());
        Settings.PrivateFolder(staging);
        File.WriteAllText(Path.Combine(staging, "partial.nupkg"), "legacy transfer without a directory handle");
        Record("legacy-transfer", root: root);
    }

    internal static void Record(string phase, string? error = null, bool? runtimeRunning = null, string? root = null) {
        root ??= Settings.Root;
        var staging = Path.Combine(root, "UpdateDownloads");
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var transfers = Directory.Exists(staging)
            ? Directory.GetFileSystemEntries(staging).Select(Path.GetFileName).Order().ToArray()
            : [];
        var entry = new {
            phase,
            version = typeof(App).Assembly.GetName().Version!.ToString(3),
            pid = Environment.ProcessId,
            session = process.SessionId,
            userSid = identity.User!.Value,
            executable = Environment.ProcessPath,
            transfers,
            error,
            runtimeRunning,
        };
        lock (eventLogLock) File.AppendAllText(Path.Combine(root, "events.jsonl"), JsonSerializer.Serialize(entry) + Environment.NewLine);
    }
}
#endif
