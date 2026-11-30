using System.IO;
using System.IO.Compression;
using System.Formats.Tar;
using System.Net.Http;
using System.Text.Json;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
namespace Switchboard;
public static class RuntimeInstaller {
    public static string Arch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    private static readonly HttpClient client = new() { Timeout = TimeSpan.FromMinutes(10), DefaultRequestHeaders = { { "User-Agent", "switchboard-windows" } } };
    public static async Task<JsonElement[]> Releases(int page=1,CancellationToken cancellation=default) => JsonSerializer.Deserialize<JsonElement[]>(await GithubApi.Get("https://api.github.com/repos/tader/switchboard/releases?per_page=100&page="+page,cancellation))!;
    public static SqliteConnection Lease(string file) {
        var db = new SqliteConnection($"Data Source={file};Default Timeout=1;Pooling=False");
        try {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS lease(id INTEGER); BEGIN EXCLUSIVE;";
            cmd.ExecuteNonQuery();
            return db;
        } catch {
            db.Dispose();
            throw;
        }
    }
    internal static async Task<string> SelectedTag(string channel, string? pin, CancellationToken cancellation = default) {
        var releases = await Releases(1,cancellation);
        var name = $"runtime-win32-{Arch}.json";
        var release = releases.FirstOrDefault(r => !r.GetProperty("draft").GetBoolean() && (pin != null ? r.GetProperty("tag_name").GetString() == pin : r.GetProperty("prerelease").GetBoolean() == (channel == "development")) && r.GetProperty("assets").EnumerateArray().Any(a => a.GetProperty("name").GetString() == name));
        if (release.ValueKind == JsonValueKind.Undefined) throw new Exception("No compatible Windows runtime is published for this selection yet.");
        return release.GetProperty("tag_name").GetString()!;
    }
    public static Task<string> Install(Settings settings, Action<string> progress, CancellationToken cancellation = default) =>
        Install(settings, progress, cancellation, null);

    internal static async Task<string> Install(Settings settings, Action<string> progress, CancellationToken cancellation, Action<Settings>? saveSettings) {
        settings.Validate();
        using var stagingState = WindowsRetentionTree.Pin(settings.StatePath, create: true);
        Settings.PrivateFolder(settings.StatePath);
        var tag = await SelectedTag(settings.Channel, settings.Pin, cancellation);
        var name = $"runtime-win32-{Arch}.json";
        var prefix = "https://github.com/tader/switchboard/releases/download/" + Uri.EscapeDataString(tag) + "/";
        var manifest = JsonDocument.Parse(await client.GetStringAsync(prefix + name)).RootElement.Clone();
        var revision = manifest.GetProperty("revision").GetString()!;
        var archiveName = $"switchboard-runtime-win32-{Arch}.tar.gz";
        if (manifest.GetProperty("origin").GetString() != "tader/switchboard" || manifest.GetProperty("platform").GetString() != "win32" || manifest.GetProperty("arch").GetString() != Arch || manifest.GetProperty("version").GetString() != tag.TrimStart('v') || manifest.GetProperty("protocol").GetInt32() != 1 || manifest.GetProperty("archive").GetString() != archiveName || !System.Text.RegularExpressions.Regex.IsMatch(revision, "^[a-f0-9]{40}$")) throw new Exception("Incompatible runtime metadata.");
        var commit = JsonDocument.Parse(await GithubApi.Get("https://api.github.com/repos/tader/switchboard/commits/" + Uri.EscapeDataString(tag), cancellation)).RootElement;
        if (commit.GetProperty("sha").GetString() != revision) throw new Exception("Release revision does not match its runtime.");
        using var stagingRoot = stagingState.CreateDirectory(".runtime-staging");
        using var transfer = stagingRoot.CreateDirectory(Guid.NewGuid() + ".partial", publishable: true);
        var stage = transfer.Path;
        try {
            var archive = Path.Combine(stage, "download.tar.gz");
            using (var response = await client.GetAsync(prefix + archiveName, HttpCompletionOption.ResponseHeadersRead,cancellation)) {
                response.EnsureSuccessStatusCode();
                var host = response.RequestMessage!.RequestUri!.Host;
                if (host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com")) throw new Exception("Untrusted runtime origin.");
                await using var input = await response.Content.ReadAsStreamAsync(cancellation); await using var output = transfer.CreateFile("download.tar.gz");
                var buffer = new byte[65536]; long received = 0; int count;
                while ((count = await input.ReadAsync(buffer, cancellation)) > 0) { received += count; if (received > 512L*1024*1024) throw new Exception("Runtime exceeds download limit."); await output.WriteAsync(buffer.AsMemory(0,count)); progress(response.Content.Headers.ContentLength is long total ? $"Downloading… {received*100/total}% · {received/1048576} MB" : $"Downloading… {received/1048576} MB"); }
            }
            using (var downloaded = transfer.OpenRead("download.tar.gz"))
                if (Convert.ToHexString(SHA256.HashData(downloaded)).ToLowerInvariant() != manifest.GetProperty("sha256").GetString()) throw new Exception("Runtime checksum mismatch.");
            progress("Verifying and unpacking…");
            using (var file = transfer.OpenRead("download.tar.gz")) using (var gzip = new GZipStream(file, CompressionMode.Decompress)) using (var tar = new TarReader(gzip)) {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long size=0;
                while (tar.GetNextEntry() is { } entry) {
                    cancellation.ThrowIfCancellationRequested();
                    var parts = entry.Name.TrimEnd('/').Split('/');
                    if (parts.Any(p => p.Length==0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || System.Text.RegularExpressions.Regex.IsMatch(p, "^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:[.]|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) || !names.Add(entry.Name.TrimEnd('/')) || entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile)) throw new Exception("Unsafe runtime archive.");
                    size += entry.Length; if(size>1024L*1024*1024) throw new Exception("Expanded runtime exceeds limit.");
                    if(entry.EntryType==TarEntryType.Directory) transfer.MakeDirectories(parts);
                    else { using var input = entry.DataStream ?? Stream.Null; transfer.Extract(parts, input); }
                }
            }
            transfer.Remove("download.tar.gz");
            var info=transfer.ReadJson("build-info.json");
            var package=transfer.ReadJson("package.json");
            if(package.GetProperty("managedUpgradeProtocol").GetInt32()!=1 || package.GetProperty("version").GetString()!=manifest.GetProperty("version").GetString() || info.GetProperty("version").GetString()!=manifest.GetProperty("version").GetString())throw new Exception("Incompatible runtime build metadata.");
            if(info.GetProperty("revision").GetString()!=revision || info.GetProperty("platform").GetString()!="win32" || info.GetProperty("arch").GetString()!=Arch || !File.Exists(Path.Combine(stage,"bin","node.exe"))) throw new Exception("Runtime identity mismatch.");
            using var controller=Lease(Path.Combine(settings.StatePath,"controller-lease.db"));
            using var boundary = WindowsRetentionTree.Pin(settings.StatePath);
            Settings.PrivateFolder(Path.Combine(settings.StatePath, "releases"));
            Settings.PrivateFolder(Path.Combine(settings.StatePath, "backups"));
            using var releaseRoot = boundary.ChildDirectory("releases", share: 3);
            using var backupRoot = boundary.ChildDirectory("backups", share: 3);
            RuntimeSelection.EnsureData(settings);
            using var server=Lease(Path.Combine(settings.DataPath,".server-lease.db"));
            if(File.Exists(Path.Combine(settings.DataPath,".server-lock"))) throw new Exception("A server lock remains. Preserve the folders and resolve the previous instance before installing.");
            var coreJournal=Path.Combine(settings.StatePath,"journal.json");
            if(File.Exists(coreJournal) && JsonDocument.Parse(File.ReadAllText(coreJournal)).RootElement.GetProperty("phase").GetString() is not ("succeeded" or "rolled-back" or "failed" or "cancelled")) throw new Exception("Resolve the updater recovery journal before selecting a runtime.");
            var control=Path.Combine(settings.DataPath,"update-control.json");
            if(File.Exists(control)) {
                var state=JsonDocument.Parse(File.ReadAllText(control)).RootElement;
                if(state.TryGetProperty("job",out var job)&&job.ValueKind==JsonValueKind.Object&&job.TryGetProperty("state",out var phase)&&phase.GetString() is not ("succeeded" or "rolled-back" or "failed" or "cancelled"))throw new Exception("Cancel or recover the existing server update before installing another runtime.");
            }
            var rollback = RuntimeSelection.PrepareRollback(settings);
            using var rehearsalBoundary = WindowsRetentionTree.Pin(stage, freeze: true, allowFinalDeleteSharing: true);
            if (rehearsalBoundary.Id != transfer.Id) throw new IOException("Staging path changed during download.");
            var rehearsal = Path.Combine(settings.StatePath, "rehearsal-" + Guid.NewGuid());
            try {
                Copy(settings.DataPath, rehearsal);
                var psi=new ProcessStartInfo(Path.Combine(stage,"bin","node.exe")) {WorkingDirectory=stage,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
                psi.Environment["SWITCHBOARD_DATA_DIR"]=rehearsal; psi.Environment.Remove("NODE_OPTIONS");
                foreach(var arg in new[]{"--input-type=module","-e","const m=await import('./server/db.ts');m.initDb();m.db.close()"}) psi.ArgumentList.Add(arg);
                using var probe=Process.Start(psi)!; _=probe.StandardOutput.ReadToEndAsync(); _=probe.StandardError.ReadToEndAsync();
                try { await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)); } catch { probe.Kill(true); throw; }
                if(probe.ExitCode!=0) throw new Exception("This runtime cannot open a copy of your database. Your data and backup are preserved.");
            } finally { await Settings.RemoveFolder(rehearsal); }
            progress("Finishing installation…");
            cancellation.ThrowIfCancellationRequested();
            transfer.WriteText("runtime.json",manifest.GetRawText()); transfer.WriteText(".prepared","");
            var nameOnDisk = revision+"-"+Guid.NewGuid();
            rehearsalBoundary.Dispose();
            transfer.Publish(releaseRoot!, nameOnDisk);
            var final=transfer.Path;
            RuntimeSelection.Stage(settings, final, rollback, saveSettings);
            return final;
        } finally {
            transfer.Dispose();
            // The staging parent is still pinned, even on cancellation/failure.
            try { if (stagingRoot.ChildIdentity(Path.GetFileName(stage)) != null) stagingRoot.Remove(Path.GetFileName(stage)); }
            catch (IOException error) { RuntimeRetention.Report(settings.StatePath, error); }
        }
    }
    public static void Copy(string source,string target,bool root=true) {
        Settings.PrivateFolder(target);
        foreach(var file in Directory.EnumerateFileSystemEntries(source)) {
            if(Path.GetFileName(file).StartsWith("Singleton")) continue;
            if(root && Maintenance.RelocationMetadata(Path.GetFileName(file))) continue;
            if(root && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file),@"^(?:[.]server-lease|controller-lease)[.]db(?:-|$)")) continue;
            var attrs=File.GetAttributes(file); if(attrs.HasFlag(FileAttributes.ReparsePoint)) throw new Exception("Snapshots require folders without reparse points.");
            var dest=Path.Combine(target,Path.GetFileName(file));
            if(attrs.HasFlag(FileAttributes.Directory)) Copy(file,dest,false); else {File.Copy(file,dest); using var saved=new FileStream(dest,FileMode.Open,FileAccess.ReadWrite,FileShare.Read);saved.Flush(true);using var original=File.OpenRead(file);if(!SHA256.HashData(original).SequenceEqual(SHA256.HashData(saved))) throw new Exception("Backup verification failed.");}
        }
    }
}
