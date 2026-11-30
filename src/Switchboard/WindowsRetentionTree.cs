using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Switchboard;

// Each ancestor stays open without FILE_SHARE_DELETE. Thus the pathname used
// for enumeration cannot be renamed or replaced while a descendant is opened.
// Reparse points are opened as objects and never traversed by the deletion walk.
internal sealed class WindowsRetentionTree : IDisposable {
    private readonly SafeFileHandle handle;
    private readonly List<WindowsRetentionTree> ancestors = new();
    internal string Path { get; }
    private readonly FileAttributes attributes;
    internal static Action<string>? BeforeOpen; // Smoke fault injection, before pinning.
    internal static Action<string>? Removed;

    private WindowsRetentionTree(string path, bool delete) {
        Path = path;
        // FILE_READ_DATA / FILE_LIST_DIRECTORY makes this a data-access handle.
        // Windows can exempt metadata-only opens from sharing checks.
        // https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-fsa/82b364ce-6d7b-422f-8d88-4db32eea809a
        handle = Open(path, delete ? 0x10081u : 0x81u, follow: false);
        try {
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8)) throw Error(path);
            attributes = (FileAttributes)info.Attributes;
        } catch { handle.Dispose(); throw; }
    }

    internal static WindowsRetentionTree Pin(string path) {
        var full = System.IO.Path.GetFullPath(path);
        var chain = new List<WindowsRetentionTree>();
        try {
            var current = System.IO.Path.GetPathRoot(full)!;
            var root = new WindowsRetentionTree(current, false);
            chain.Add(root);
            root.RequireDirectory();
            foreach (var part in full[current.Length..].Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
                current = System.IO.Path.Combine(current, part);
                var next = new WindowsRetentionTree(current, false);
                chain.Add(next);
                next.RequireDirectory();
            }
            var result = chain[^1];
            result.ancestors.AddRange(chain.Take(chain.Count - 1));
            return result;
        } catch {
            foreach (var item in chain.AsEnumerable().Reverse()) item.Dispose();
            throw;
        }
    }

    private void RequireDirectory() {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Unsafe cleanup directory: {Path}");
    }

    internal WindowsRetentionTree? ChildDirectory(string name, bool optional = false) {
        WindowsRetentionTree? child = null;
        try {
            child = new WindowsRetentionTree(ChildPath(name), false);
            child.RequireDirectory();
            return child;
        } catch (FileNotFoundException) when (optional) { child?.Dispose(); return null; }
        catch (DirectoryNotFoundException) when (optional) { child?.Dispose(); return null; }
        catch { child?.Dispose(); throw; }
    }

    private string ChildPath(string name) {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            throw new IOException("Invalid cleanup child name.");
        return System.IO.Path.Combine(Path, name);
    }

    internal void Remove(string name) {
        var path = ChildPath(name);
        BeforeOpen?.Invoke(path);
        using var child = new WindowsRetentionTree(path, true);
        if ((child.attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory) {
            foreach (var entry in Directory.GetFileSystemEntries(Literal(path))) child.Remove(System.IO.Path.GetFileName(entry));
        }
        // FILE_DISPOSITION_INFO.DeleteFile is a one-byte BOOLEAN, not Win32 BOOL.
        byte disposition = 1;
        if (!SetFileInformationByHandle(child.handle, 4, ref disposition, 1)) throw Error(path);
        child.Dispose();
        Removed?.Invoke(path);
    }

    internal static string Resolve(string path) {
        var full = System.IO.Path.GetFullPath(path);
        try {
            using var file = Open(full, 0, follow: true);
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(file, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) throw Error(full);
            var resolved = buffer.ToString();
            if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + resolved[8..];
            return resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved[4..] : resolved;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            // Missing leaves (including dangling links) still pin their lexical child.
            var parent = System.IO.Path.GetDirectoryName(full);
            return parent == null ? full : System.IO.Path.Combine(Resolve(parent), System.IO.Path.GetFileName(full));
        }
    }

    private static SafeFileHandle Open(string path, uint access, bool follow) {
        // READ | WRITE sharing permits an active server, but excludes DELETE sharing.
        // Enumerated names must be opened literally, including trailing dots/spaces
        // and device-like names. Win32 normalization could otherwise select a sibling.
        var handle = CreateFile(Literal(path), access, 3, IntPtr.Zero, 3, 0x02000000u | (follow ? 0u : 0x00200000u), IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Error(path);
        handle.Dispose();
        throw error;
    }

    private static string Literal(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static IOException Error(string path) {
        var code = Marshal.GetLastWin32Error();
        var message = $"{path}: {new Win32Exception(code).Message}";
        return code switch {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            _ => new IOException(message, unchecked((int)(0x80070000u | (uint)code)))
        };
    }

    public void Dispose() {
        handle.Dispose();
        foreach (var ancestor in ancestors.AsEnumerable().Reverse()) ancestor.Dispose();
        ancestors.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTagInfo info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
