#if APP_UPGRADE_FIXTURE
using System.IO;
using System.Text.Json;

namespace Switchboard;

internal static class AppUpgradeFixture {
    internal static string Feed {
        get {
            var port = ushort.Parse(File.ReadAllText(Path.Combine(Settings.Root, "feed-port")));
            return $"http://127.0.0.1:{port}/";
        }
    }

    internal static void Record(string phase, string? error = null) {
        var staging = Path.Combine(Settings.Root, "UpdateDownloads");
        var transfers = Directory.Exists(staging)
            ? Directory.GetFileSystemEntries(staging).Select(Path.GetFileName).Order().ToArray()
            : [];
        var entry = new {
            phase,
            version = typeof(App).Assembly.GetName().Version!.ToString(3),
            pid = Environment.ProcessId,
            executable = Environment.ProcessPath,
            transfers,
            error,
        };
        File.AppendAllText(Path.Combine(Settings.Root, "events.jsonl"), JsonSerializer.Serialize(entry) + Environment.NewLine);
    }
}
#endif
