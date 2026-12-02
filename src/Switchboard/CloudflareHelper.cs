using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Switchboard;

internal sealed class CloudflareHelper : IAsyncDisposable {
    private const string Version = "2026.11.2";
    private const string Digest = "555B46C85582461D189CAC30D14AD05480D612613801BE9F110B8CE08C5B2113";
    private static readonly HttpClient Downloads = new();
    private readonly Job job = new();
    private readonly TaskCompletionSource<string> announcement = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? process;
    private string? tokenFile;
    private string? origin;
    private bool expectingOrigin;
    private volatile bool lost;
    private volatile bool conflict;
    internal static bool Supported => RuntimeInformation.OSArchitecture == Architecture.X64;
    internal static bool Installed(string directory) => File.Exists(Path.Combine(directory, "cloudflared-" + Version + ".exe"));
    internal bool Alive => process is { HasExited: false } && !conflict;
    internal bool Lost => lost;
    internal SharingProcess? ProcessIdentity => process == null ? null : SharingProcess.Capture(process);
    internal Task<string> Origin => announcement.Task;

    internal static async Task<string> Install(string directory, CancellationToken cancellation, HttpClient? download = null) {
        if (!Supported) throw new IOException("The Cloudflare helper is supported on Windows x64. Windows ARM64 qualification is pending.");
        var exe = Path.Combine(directory, "cloudflared-" + Version + ".exe");
        if (File.Exists(exe) && await HasDigest(exe, cancellation)) {
            await VerifyVersion(exe, directory, cancellation);
            return exe;
        }
        var pending = Path.Combine(directory, $"cloudflared-{Guid.NewGuid():N}.exe");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try {
            using var response = await (download ?? Downloads).GetAsync(
                $"https://github.com/cloudflare/cloudflared/releases/download/{Version}/cloudflared-windows-amd64.exe",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token))
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                var buffer = new byte[65536];
                int read;
                while ((read = await input.ReadAsync(buffer, deadline.Token)) != 0) {
                    if (output.Length + read > 150 * 1024 * 1024) throw new IOException("The Cloudflare helper download was too large.");
                    await output.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                }
            }
            if (!await HasDigest(pending, deadline.Token)) throw new IOException("Cloudflare helper integrity verification failed.");
            await VerifyVersion(pending, directory, deadline.Token);
            cancellation.ThrowIfCancellationRequested();
            File.Move(pending, exe, overwrite: true);
            return exe;
        } finally { File.Delete(pending); }
    }

    private static async Task<bool> HasDigest(string exe, CancellationToken cancellation) {
        await using var file = File.OpenRead(exe);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation)) == Digest;
    }

    private static async Task VerifyVersion(string exe, string directory, CancellationToken cancellation) {
        using var job = new Job();
        using var child = Process.Start(Command(exe, directory, "--version")) ?? throw new IOException("The Cloudflare helper could not run.");
        try { if (!child.HasExited) job.Attach(child); }
        catch (InvalidOperationException) when (child.HasExited) { }
        var stdout = child.StandardOutput.ReadToEndAsync(cancellation);
        var stderr = child.StandardError.ReadToEndAsync(cancellation);
        await child.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(10), cancellation);
        if (child.ExitCode != 0 || !Regex.IsMatch(await stdout + await stderr, @"\bcloudflared version " + Regex.Escape(Version) + @"(?:\s|$)"))
            throw new IOException("The Cloudflare helper reported an unexpected version.");
    }

    private static ProcessStartInfo Command(string exe, string directory, params string[] arguments) {
        var info = new ProcessStartInfo(exe) {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.ToArray())
            if (key.StartsWith("TUNNEL_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("CLOUDFLARED_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("SWITCHBOARD_", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("SSL_CERT_FILE", StringComparison.OrdinalIgnoreCase) || key.Equals("SSL_CERT_DIR", StringComparison.OrdinalIgnoreCase))
                info.Environment.Remove(key);
        info.Environment["HOME"] = directory;
        info.Environment["USERPROFILE"] = directory;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    internal void Start(string exe, string directory, string target, string caPath, string? connectorToken) {
        var config = Path.Combine(directory, "cloudflared.yml");
        Settings.Atomic(config, "{}\n");
        var args = new List<string> { "tunnel", "--config", config, "--no-autoupdate", "--metrics", "127.0.0.1:0", "--output", "json" };
        if (connectorToken == null)
            args.AddRange(["--url", target, "--origin-server-name", SharingProof.OriginServerName, "--origin-ca-pool", caPath]);
        else {
            tokenFile = Path.Combine(directory, "connector-" + Guid.NewGuid().ToString("N") + ".token");
            using (var token = new FileStream(tokenFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(token)) writer.Write(connectorToken);
            args.AddRange(["run", "--token-file", tokenFile]);
        }
        process = Process.Start(Command(exe, directory, args.ToArray())) ?? throw new IOException("The Cloudflare helper could not start.");
        job.Attach(process);
        _ = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        _ = ReadEvents(process);
    }

    private async Task ReadEvents(Process child) {
        try {
            while (await child.StandardError.ReadLineAsync() is { } line) {
                if (line.Length > 16384) continue;
                try {
                    using var document = JsonDocument.Parse(line);
                    var message = SharingPipe.ReadString(document.RootElement, "message");
                    if (message == null) continue;
                    if (message.StartsWith("Unregistered tunnel connection", StringComparison.Ordinal)) lost = true;
                    if (message.Trim('|', ' ').StartsWith("Your quick Tunnel has been created!", StringComparison.Ordinal)) {
                        expectingOrigin = true;
                        continue;
                    }
                    var found = SharingProof.InstantAnnouncement(message);
                    if (expectingOrigin && found == null || origin != null && found != null && found != origin) {
                        conflict = true;
                        break;
                    }
                    if (!expectingOrigin) continue;
                    expectingOrigin = false;
                    origin = found;
                    announcement.TrySetResult(found!);
                } catch (JsonException) { }
            }
        } catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally { announcement.TrySetException(new IOException("The Cloudflare helper did not announce a temporary address.")); }
    }

    internal async Task Stop() {
        job.Dispose();
        if (process != null) {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            process.Dispose();
            process = null;
        }
        if (tokenFile != null) { File.Delete(tokenFile); tokenFile = null; }
    }

    internal static async Task<WindowsRetentionTree.Identity?> RetireRecordedLaunch(string root, string executable,
        WindowsRetentionTree.Identity? expectedFile, long earliestStart, SharingProcess? expectedProcess) {
        var name = RecordedLaunchName(root, executable);
        using var directory = PinRecoveryDirectory(root);
        using var image = directory?.PinImage(name);
        if (image != null && image.Id != expectedFile)
            throw new IOException("The recorded connector executable was replaced.");
        await RetireOwnedExecutable(executable, image?.Id, earliestStart, expectedProcess);
        return image?.Id;
    }

    internal static void RemoveRetiredLaunch(string root, string executable, WindowsRetentionTree.Identity image) {
        var name = RecordedLaunchName(root, executable);
        using var directory = PinRecoveryDirectory(root);
        directory?.RemoveFile(name, image, retiredImage: true);
    }

    private static string RecordedLaunchName(string root, string executable) {
        var parent = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        if (!string.Equals(parent, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The recorded connector is outside this installation.");
        using var installation = PinRecoveryDirectory(root);
        using var recordedDirectory = PinRecoveryDirectory(parent);
        if (installation?.Id != recordedDirectory?.Id)
            throw new IOException("The recorded connector is outside this installation.");
        var name = Path.GetFileName(executable);
        if (!Regex.IsMatch(name, @"\Aowned-connector-[0-9a-f]{32}\.exe\z"))
            throw new IOException("The recorded connector has an invalid launch name.");
        return name;
    }

    internal static async Task RetireLegacyConnectors(string root, string? recordedLaunch) {
        using var directory = PinRecoveryDirectory(root);
        var legacy = "cloudflared-" + Version + ".exe";
        foreach (var name in directory?.Names() ?? []) {
            if (Regex.IsMatch(name, @"\Aowned-connector-[0-9a-f]{32}\.exe\z") &&
                !string.Equals(Path.Combine(root, name), recordedLaunch, StringComparison.OrdinalIgnoreCase))
                throw new IOException("A connector launch in this installation has no ownership record.");
        }
        using var image = directory?.PinImage(legacy);
        await RetireOwnedExecutable(Path.Combine(root, legacy), image?.Id,
            legacyConfig: Path.Combine(root, "cloudflared.yml"));
    }

    private static WindowsRetentionTree? PinRecoveryDirectory(string root) {
        try { return WindowsRetentionTree.Pin(root); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static async Task RetireOwnedExecutable(string executable, WindowsRetentionTree.Identity? expectedImage,
        long earliestStart = 0, SharingProcess? expectedProcess = null, string? legacyConfig = null) {
        foreach (var candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable))) {
            using (candidate) {
                try {
                    // Hold the original kernel process handle from the path check through termination.
                    _ = candidate.Handle;
                    if (candidate.HasExited) continue;
                    var image = candidate.MainModule?.FileName ?? throw new IOException("A connector process could not be inspected.");
                    if (!string.Equals(image, executable, StringComparison.OrdinalIgnoreCase)) continue;
                    if (legacyConfig != null && !HasLegacyCommand(candidate.Handle, legacyConfig)) continue;
                    using var candidateDirectory = PinRecoveryDirectory(Path.GetDirectoryName(image)!);
                    using var candidateImage = candidateDirectory?.PinImage(Path.GetFileName(image));
                    if (candidateImage == null || expectedImage == null)
                        throw new IOException("The connector image identity could not be verified.");
                    if (candidateImage.Id != expectedImage) continue;
                    var identity = SharingProcess.Capture(candidate);
                    if (identity.Created < earliestStart ||
                        (expectedProcess != null && expectedProcess != identity))
                        throw new IOException("A running connector could not be matched to the recorded launch.");
                    candidate.Kill();
                    await candidate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                } catch (InvalidOperationException) when (candidate.HasExited) { }
            }
        }
        if (expectedProcess?.Exited() == false)
            throw new IOException("The recorded connector process has not exited.");
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int kind, IntPtr output, int size, out int required);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static bool HasLegacyCommand(IntPtr process, string config) {
        const int commandLineInformation = 60;
        NtQueryInformationProcess(process, commandLineInformation, IntPtr.Zero, 0, out var size);
        if (size <= 0 || size > 128 * 1024) throw new IOException("The legacy connector command could not be inspected.");
        var memory = Marshal.AllocHGlobal(size);
        try {
            if (NtQueryInformationProcess(process, commandLineInformation, memory, size, out _) < 0)
                throw new IOException("The legacy connector command could not be inspected.");
            var length = (ushort)Marshal.ReadInt16(memory);
            var buffer = Marshal.ReadIntPtr(memory, IntPtr.Size);
            var offset = buffer.ToInt64() - memory.ToInt64();
            if (length % 2 != 0 || offset < 0 || offset > size - length)
                throw new IOException("The legacy connector command was invalid.");
            var command = Marshal.PtrToStringUni(buffer, length / 2)!;
            var arguments = CommandLineToArgvW(command, out var count);
            if (arguments == IntPtr.Zero) throw new IOException("The legacy connector command was invalid.");
            try {
                string? Arg(int index) => Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, index * IntPtr.Size));
                return count >= 4 && Arg(1) == "tunnel" && Arg(2) == "--config" &&
                    string.Equals(Arg(3), config, StringComparison.OrdinalIgnoreCase);
            } finally { LocalFree(arguments); }
        } finally { Marshal.FreeHGlobal(memory); }
    }

    internal void MarkVerified() => lost = false;
    public async ValueTask DisposeAsync() => await Stop();
    internal void CloseJob() => job.Dispose();
}
