using System.Windows;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Velopack;
using Velopack.Locators;
namespace Switchboard;
public static class AppUpdates {
    private static readonly HttpClient client = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static bool busy;
#if RELEASE_BUILD
    private static readonly bool enabled=true;
#else
    private static readonly bool enabled=false;
#endif

    internal static bool CanCheck => enabled &&
        new UpdateManager("https://github.com/tader/switchboard-windows/releases/latest/download/").IsInstalled;

    public static bool VerifyFeed(byte[] data, byte[] signature, string pem) {using var key=ECDsa.Create();key.ImportFromPem(pem);return key.VerifyData(data,signature,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence);}

    public static async Task Check(Window owner, Manager manager, bool automatic = false) {
        if(!CanCheck){if(!automatic)System.Windows.MessageBox.Show(owner,"App updates are disabled in development builds.","Windows app updates");return;}
        if (busy || manager.Busy) return;
        busy = true;
        AppUpdateTransfer? transfer = null;
        try {
            var keyStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/update-public-key.pem"));
            if (keyStream == null) { if (!automatic) System.Windows.MessageBox.Show(owner,"App updates are not configured for this development build.","Windows app updates"); return; }
            var channel = "win-" + (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64");
#if APP_UPGRADE_FIXTURE
            var prefix = AppUpgradeFixture.Feed;
#else
            var prefix = "https://github.com/tader/switchboard-windows/releases/latest/download/";
#endif
            var feed = await client.GetByteArrayAsync(prefix + "releases." + channel + ".json");
            var signature = await client.GetByteArrayAsync(prefix + "releases." + channel + ".json.sig");
            using var reader = new StreamReader(keyStream.Stream);
            if (!VerifyFeed(feed, signature, await reader.ReadToEndAsync())) throw new Exception("The app update feed signature is invalid.");
            transfer = AppUpdateTransfer.Create(Settings.Root);
            var temporary = transfer.Path;
            await File.WriteAllBytesAsync(Path.Combine(temporary,"releases." + channel + ".json"), feed);
            var updater = new UpdateManager(temporary, new UpdateOptions { ExplicitChannel = channel, MaximumDeltasBeforeFallback = -1 });
            var update = await updater.CheckForUpdatesAsync();
            if (owner is MainWindow settingsWindow)
                settingsWindow.ShowAppUpdateResult(update?.TargetFullRelease.Version.ToString());
            else if (update == null && !automatic)
                System.Windows.MessageBox.Show(owner,"The Windows app is up to date.","Windows app updates");
            if (update == null) return;
#if !APP_UPGRADE_FIXTURE
            if(automatic){owner.Show();owner.Activate();}
            if (System.Windows.MessageBox.Show(owner,"Download and install the Windows app update? Switchboard will stop safely and the app will reopen.","Windows app update",MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
#endif
            var assets = JsonDocument.Parse(feed).RootElement.GetProperty("Assets").EnumerateArray().Where(a=>a.GetProperty("Type").GetString()=="Full").ToArray();
            if (assets.Length != 1) throw new Exception("Unexpected update feed contents.");
            var asset = assets[0]; var file = asset.GetProperty("FileName").GetString()!;
            if (Path.GetFileName(file)!=file || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !file.EndsWith(".nupkg",StringComparison.OrdinalIgnoreCase)) throw new Exception("Unsafe update package name.");
            if (!string.Equals(update.TargetFullRelease.FileName, file, StringComparison.Ordinal))
                throw new IOException("Velopack selected a package outside the signed feed.");
            var size = asset.GetProperty("Size").GetInt64();
            var sha256 = asset.GetProperty("SHA256").GetString();
            var bytes = await client.GetByteArrayAsync(prefix + Uri.EscapeDataString(file));
            if (bytes.LongLength != size || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha256,StringComparison.OrdinalIgnoreCase)) throw new Exception("The app update package failed verification.");
            await File.WriteAllBytesAsync(Path.Combine(temporary,file),bytes);
            await updater.DownloadUpdatesAsync(update);
            // Velopack also returns successfully when a package already exists at this path.
            // Keep the verified file open without write or delete sharing through handoff.
            var packages = VelopackLocator.Current.PackagesDir ?? throw new IOException("Velopack's package directory is unavailable.");
            using var package = File.OpenRead(Path.Combine(packages, file));
            if (package.Length != size ||
                !Convert.ToHexString(await SHA256.HashDataAsync(package)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The local Velopack package failed verification.");
            // Velopack now owns its local package. ApplyUpdatesAndRestart exits the process.
            transfer.Dispose();
            transfer = null;
#if APP_UPGRADE_FIXTURE
            AppUpgradeFixture.Record("stop-runtime");
#endif
            if (!await manager.Shutdown()) return;
#if APP_UPGRADE_FIXTURE
            AppUpgradeFixture.Record("apply");
#endif
            updater.ApplyUpdatesAndRestart(update);
        } catch (Exception e) {
#if APP_UPGRADE_FIXTURE
            AppUpgradeFixture.Record("error", e.ToString(), manager.Running);
#endif
            if (!automatic) System.Windows.MessageBox.Show(owner,e.Message,"Windows app update unavailable");
        }
        finally { transfer?.Dispose(); busy = false; }
    }
}
