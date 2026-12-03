using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Switchboard;

// Enumeration and child opens are relative to the actual directory object.
// Cleanup descendants deny write/delete sharing while walking. Publication parents
// permit writes, but are always addressed by their checked handles.
internal sealed class WindowsRetentionTree : IDisposable {
    private readonly SafeFileHandle handle;
    private readonly List<WindowsRetentionTree> ancestors = new();
    internal string Path { get; private set; }
    internal FileAttributes Attributes { get; }
    internal record Identity(ulong Volume, string FileId);
    internal record Entry(Identity Parent, string Name, Identity Object);
    private StringComparer? entryComparer;
    private StringComparer EntryComparer {
        get {
            if (entryComparer != null) return entryComparer;
            Check(NtQueryInformationFile(handle, out _, out var flags, 4, 71), Path);
            return entryComparer = (flags & 1) != 0 ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        }
    }
    internal Identity Id { get; }
    internal static Action<string>? BeforeOpen;
    internal static Action<string>? Removed;
    internal static Action<string>? Enumerated;

    private WindowsRetentionTree(string path, SafeFileHandle opened) {
        Path = path; handle = opened;
        try {
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8)) throw Error(path);
            Attributes = (FileAttributes)info.Attributes;
            var identity = new byte[24];
            if (!GetIdentity(handle, 18, identity, 24)) throw Error(path);
            Id = new Identity(BitConverter.ToUInt64(identity, 0), Convert.ToHexString(identity.AsSpan(8, 16)));
        } catch { handle.Dispose(); throw; }
    }

    internal static WindowsRetentionTree Pin(string path, bool create = false, bool freeze = false, bool allowFinalDeleteSharing = false) {
        var full = System.IO.Path.GetFullPath(path);
        var chain = new List<WindowsRetentionTree>();
        try {
            var drive = System.IO.Path.GetPathRoot(full)!;
            var first = new WindowsRetentionTree(drive, OpenAbsolute(drive, 0x100081, false));
            first.RequireDirectory(); chain.Add(first);
            var parts = full[drive.Length..].Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
                chain.Add(create ? chain[^1].CreateDirectory(parts[i], share: 3) :
                    chain[^1].ChildDirectory(parts[i], share: freeze ? (i == parts.Length - 1 && allowFinalDeleteSharing ? 5u : 1u) : 3u)!);
            var result = chain[^1];
            result.ancestors.AddRange(chain.Take(chain.Count - 1));
            return result;
        } catch { foreach (var entry in chain.AsEnumerable().Reverse()) entry.Dispose(); throw; }
    }

    private void RequireDirectory() {
        if ((Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Unsafe cleanup directory: {Path}");
    }

    private string ChildPath(string name) {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            throw new IOException("Invalid updater child name.");
        return System.IO.Path.Combine(Path, name);
    }

    private WindowsRetentionTree Child(string name, uint access = 0x100081, uint disposition = 1, uint options = 0, uint share = 1) =>
        new(ChildPath(name), OpenRelative(name, access, disposition, options, share));

    internal WindowsRetentionTree? ChildDirectory(string name, bool optional = false, uint share = 3) {
        WindowsRetentionTree? child = null;
        try { child = Child(name, share: share); child.RequireDirectory(); return child; }
        catch (FileNotFoundException) when (optional) { child?.Dispose(); return null; }
        catch (DirectoryNotFoundException) when (optional) { child?.Dispose(); return null; }
        catch { child?.Dispose(); throw; }
    }

    internal WindowsRetentionTree CreateDirectory(string name, bool publishable = false, uint share = 3, bool exclusive = false) {
        var child = Child(name, publishable ? 0x110081u : 0x100081u, exclusive ? 2u : 3u, 1, publishable ? 1u : share);
        try { child.RequireDirectory(); return child; } catch { child.Dispose(); throw; }
    }

    // FILE_NAMES_INFORMATION; enumeration is attached to this handle, not Path.
    internal string[] Names() {
        RequireDirectory();
        var names = new List<string>();
        var buffer = Marshal.AllocHGlobal(65536);
        try {
            var restart = true;
            for (;;) {
                var status = NtQueryDirectoryFile(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var io,
                    buffer, 65536, 12, false, IntPtr.Zero, restart);
                restart = false;
                if (status == unchecked((int)0x80000006)) break;
                Check(status, Path);
                var size = checked((int)io.Information);
                for (var offset = 0; offset < size;) {
                    var next = Marshal.ReadInt32(buffer, offset);
                    var length = Marshal.ReadInt32(buffer, offset + 8);
                    if (length < 0 || (length & 1) != 0 || offset + 12 + length > size) throw new IOException("Invalid directory enumeration.");
                    var name = Marshal.PtrToStringUni(IntPtr.Add(buffer, offset + 12), length / 2)!;
                    if (name is not ("." or "..")) { ChildPath(name); names.Add(name); }
                    if (next == 0) break;
                    if (next < 12 || offset + next >= size) throw new IOException("Invalid directory offset.");
                    offset += next;
                }
            }
        } finally { Marshal.FreeHGlobal(buffer); }
        Enumerated?.Invoke(Path);
        return names.ToArray();
    }

    internal void Remove(string name, IReadOnlyCollection<Entry>? protectedEntries = null, Identity? expected = null) {
        var path = ChildPath(name);
        BeforeOpen?.Invoke(path);
        using var child = Child(name, 0x110081);
        if (expected != null && child.Id != expected) throw new IOException("The cleanup entry was replaced.");
        if (IsProtected(name, child.Id, protectedEntries)) return;
        if ((child.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            foreach (var entry in child.Names()) child.Remove(entry, protectedEntries);
        child.DeleteOpened();
        child.Dispose(); Removed?.Invoke(path);
    }

    internal Entry? Protect(string name) => ChildIdentity(name) is { } id ? new Entry(Id, name, id) : null;

    internal bool IsProtected(string name, Identity id, IReadOnlyCollection<Entry>? entries) {
        var required = entries?.FirstOrDefault(entry => entry.Parent == Id && EntryComparer.Equals(entry.Name, name));
        if (required == null) return false;
        if (required.Object != id) throw new IOException("A required retention entry was replaced; cleanup remains pending.");
        return true;
    }

    // A verified metadata file is never passed to the recursive payload walker.
    internal void RemoveFile(string name, Identity expected, bool retiredImage = false) {
        var path = ChildPath(name);
        BeforeOpen?.Invoke(path);
        WindowsRetentionTree child;
        try { child = Child(name, 0x110081, options: 0x40); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
        using (child) {
            if ((child.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || child.Id != expected)
                throw new IOException("The verified metadata file was replaced; the replacement was preserved.");
            child.DeleteOpened(retiredImage);
        }
        Removed?.Invoke(path);
    }

    private void DeleteOpened(bool retiredImage = false) {
        // Only a connector whose process exit was verified may unlink a residual image section.
        // Opening the same file with DELETE access still honors sharing restrictions.
        uint flags = retiredImage ? 0x13u : 0x11u;
        if (!SetFileInformationByHandle(handle, 21, ref flags, 4)) throw Error(Path);
    }

    internal JsonElement ReadJson(string name) => ReadJson(name, out _);

    internal JsonElement ReadJson(string name, out Identity? identity) {
        identity = null;
        WindowsRetentionTree? file = null;
        try { file = Child(name); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return default; }
        using (file) {
            if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("Unsafe updater metadata.");
            using var input = new FileStream(file.handle, FileAccess.Read);
            using var document = JsonDocument.Parse(input);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new IOException("Invalid updater metadata.");
            identity = file.Id;
            return document.RootElement.Clone();
        }
    }

    internal Identity? ChildIdentity(string name) {
        try { using var child = Child(name); return child.Id; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal WindowsRetentionTree? PinImage(string name) {
        WindowsRetentionTree file;
        try { file = Child(name, options: 0x40); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0) return file;
        file.Dispose();
        throw new IOException("The connector image is not a regular file.");
    }

    internal FileStream OpenRead(string name) => new(OpenRelative(name, 0x100081, 1, 0x40), FileAccess.Read);
    internal FileStream CreateFile(string name) => new(OpenRelative(name, 0x100182, 2, 0x40), FileAccess.Write);
    internal WindowsRetentionTree CopyPendingImage(string name, Stream input, CancellationToken cancellation) {
        var image = Child(name, 0x110182, 2, 0x42);
        try {
            var buffer = new byte[65536];
            long offset = 0;
            int count;
            while ((count = input.Read(buffer)) != 0) {
                cancellation.ThrowIfCancellationRequested();
                RandomAccess.Write(image.handle, buffer.AsSpan(0, count), offset);
                offset += count;
            }
            return image;
        } catch {
            using (image) image.DiscardPendingImage();
            throw;
        }
    }

    internal void DiscardPendingImage() => DeleteOpened();
    internal void WriteText(string name, string text) {
        using var stream = CreateFile(name);
        var bytes = Encoding.UTF8.GetBytes(text); stream.Write(bytes); stream.Flush(true);
    }

    internal void Extract(string[] parts, Stream input) {
        if (parts.Length == 1) { using var output = CreateFile(parts[0]); input.CopyTo(output); output.Flush(true); return; }
        using var folder = CreateDirectory(parts[0]); folder.Extract(parts[1..], input);
    }
    internal void MakeDirectories(string[] parts) {
        if (parts.Length == 0) return;
        using var folder = CreateDirectory(parts[0]); folder.MakeDirectories(parts[1..]);
    }

    internal void Publish(WindowsRetentionTree destination, string name, bool replace = false) {
        destination.ChildPath(name);
        var bytes = Encoding.Unicode.GetBytes(name);
        var buffer = Marshal.AllocHGlobal(20 + bytes.Length);
        try {
            Marshal.WriteInt64(buffer, replace ? 1L : 0L); Marshal.WriteIntPtr(buffer, 8, destination.handle.DangerousGetHandle());
            Marshal.WriteInt32(buffer, 16, bytes.Length); Marshal.Copy(bytes, 0, IntPtr.Add(buffer, 20), bytes.Length);
            Check(NtSetInformationFile(handle, out _, buffer, (uint)(20 + bytes.Length), 10), Path);
            Path = System.IO.Path.Combine(destination.Path, name);
        } finally { Marshal.FreeHGlobal(buffer); }
    }

    internal void Atomic(string name, string text) {
        var temporary = name + "." + Guid.NewGuid() + ".tmp";
        Identity? temporaryId = null;
        try {
            using var file = Child(temporary, 0x110182, 2, 0x42);
            temporaryId = file.Id;
            RandomAccess.Write(file.handle, Encoding.UTF8.GetBytes(text), 0);
            RandomAccess.FlushToDisk(file.handle);
            file.Publish(this, name, replace: true);
            RandomAccess.FlushToDisk(file.handle);
        } finally {
            if (temporaryId != null) RemoveFile(temporary, temporaryId);
        }
    }

    private SafeFileHandle OpenRelative(string name, uint access, uint disposition, uint options, uint share = 1) {
        ChildPath(name);
        var chars = Marshal.StringToHGlobalUni(name);
        var unicode = new UnicodeString { Length = checked((ushort)(name.Length * 2)), MaximumLength = checked((ushort)(name.Length * 2)), Buffer = chars };
        var stringPointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try {
            Marshal.StructureToPtr(unicode, stringPointer, false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = handle.DangerousGetHandle(), ObjectName = stringPointer };
            // No OBJ_CASE_INSENSITIVE: the directory's real NTFS name rules apply.
            var status = NtCreateFile(out var raw, access, ref attributes, out _, IntPtr.Zero, 0, share, disposition,
                options | 0x00204020, IntPtr.Zero, 0);
            if (status < 0) { if (raw != IntPtr.Zero && raw != new IntPtr(-1)) new SafeFileHandle(raw, true).Dispose(); Check(status, ChildPath(name)); }
            return new SafeFileHandle(raw, true);
        } finally { Marshal.FreeHGlobal(stringPointer); Marshal.FreeHGlobal(chars); }
    }

    // Resolution is only for protection; never a deletion or enumeration target.
    internal static string Resolve(string path) {
        var full = System.IO.Path.GetFullPath(path);
        try {
            using var file = OpenAbsolute(full, 0, true);
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(file, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) throw Error(full);
            var result = buffer.ToString();
            return result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + result[8..] : result.StartsWith(@"\\?\", StringComparison.Ordinal) ? result[4..] : result;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            var parent = System.IO.Path.GetDirectoryName(full);
            return parent == null ? full : System.IO.Path.Combine(Resolve(parent), System.IO.Path.GetFileName(full));
        }
    }

    private static SafeFileHandle OpenAbsolute(string path, uint access, bool follow) {
        var literal = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var file = CreateFileW(literal, access, follow ? 7u : 3u, IntPtr.Zero, 3, 0x02000000u | (follow ? 0u : 0x00200000u), IntPtr.Zero);
        if (!file.IsInvalid) return file;
        var error = Error(path); file.Dispose(); throw error;
    }
    private static void Check(int status, string path) { if (status < 0) throw Error(path, (int)RtlNtStatusToDosError(status)); }
    private static IOException Error(string path, int? error = null) {
        var code = error ?? Marshal.GetLastWin32Error(); var message = $"{path}: {new Win32Exception(code).Message}";
        return code switch { 2 => new FileNotFoundException(message, path), 3 => new DirectoryNotFoundException(message), _ => new IOException(message, unchecked((int)(0x80070000u | (uint)code))) };
    }
    public void Dispose() { handle.Dispose(); foreach (var parent in ancestors.AsEnumerable().Reverse()) parent.Dispose(); ancestors.Clear(); }

    [StructLayout(LayoutKind.Sequential)] private struct AttributeTagInfo { public uint Attributes, ReparseTag; }
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public IntPtr Status; public nuint Information; }
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out IntPtr file, uint access, ref ObjectAttributes attributes, out IoStatus io, IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("ntdll.dll")] private static extern int NtQueryDirectoryFile(SafeFileHandle file, IntPtr ev, IntPtr apc, IntPtr context, out IoStatus io, IntPtr buffer, uint length, int kind, [MarshalAs(UnmanagedType.U1)] bool single, IntPtr pattern, [MarshalAs(UnmanagedType.U1)] bool restart);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus io, out uint flags, uint length, int kind);
    [DllImport("ntdll.dll")] private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus io, IntPtr buffer, uint length, int kind);
    [DllImport("ntdll.dll")] private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTagInfo info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetIdentity(SafeFileHandle file, int kind, byte[] info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref uint info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
