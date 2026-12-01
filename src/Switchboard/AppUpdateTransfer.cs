using System.Diagnostics;
using System.IO;

namespace Switchboard;

internal sealed class AppUpdateTransfer : IDisposable {
    private const string DirectoryName = "UpdateDownloads";
    private readonly WindowsRetentionTree root;
    private readonly WindowsRetentionTree directory;
    private readonly string name;
    private bool disposed;

    private AppUpdateTransfer(WindowsRetentionTree root) {
        this.root = root;
        name = Guid.NewGuid().ToString("D");
        // Deny delete sharing from creation until Velopack finishes reading this transfer.
        directory = root.CreateDirectory(name, exclusive: true);
    }

    internal string Path => directory.Path;

    internal static AppUpdateTransfer Create(string appRoot) {
        var root = WindowsRetentionTree.Pin(System.IO.Path.Combine(appRoot, DirectoryName), create: true);
        try {
            var transfer = new AppUpdateTransfer(root);
            try {
                Settings.PrivateFolder(transfer.Path);
                return transfer;
            } catch {
                transfer.Dispose();
                throw;
            }
        } catch {
            root.Dispose();
            throw;
        }
    }

    internal static void Reclaim(string appRoot) {
        try {
            using var parent = WindowsRetentionTree.Pin(appRoot);
            using var root = parent.ChildDirectory(DirectoryName, optional: true);
            if (root == null) return;
            var candidates = root.Names();
            // The v0.4.2 app does not pin transfers and its single-instance mutex is
            // session-local. A legacy process might still own any enumerated candidate.
            var peers = Process.GetProcessesByName("Switchboard");
            try {
                if (peers.Any(process => process.Id != Environment.ProcessId)) return;
            } finally {
                foreach (var process in peers) process.Dispose();
            }
            foreach (var name in candidates) {
                if (Guid.TryParseExact(name, "D", out _)) Remove(root, name);
            }
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            // The staging root has never been created.
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) {
            Trace.TraceWarning("App update staging cleanup deferred: {0}", error.Message);
        }
    }

    private static void Remove(WindowsRetentionTree root, string name, WindowsRetentionTree.Identity? expected = null) {
        try {
            root.Remove(name, expected: expected);
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            // Another cleanup already removed the transfer.
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            Trace.TraceWarning("App update transfer cleanup deferred: {0}", error.Message);
        }
    }

    public void Dispose() {
        if (disposed) return;
        disposed = true;
        directory.Dispose();
        try { Remove(root, name, directory.Id); }
        finally { root.Dispose(); }
    }
}
