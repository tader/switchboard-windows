using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Switchboard;

internal static class WindowsTcpListeners {
    private const uint InsufficientBuffer = 122;
    private const int OwnerPidListener = 3;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref uint size, int sorted,
        int addressFamily, int tableClass, uint reserved);

    internal static SharingProcess? VerifiedOwner(Func<IEnumerable<int>> snapshot, Job job, int supervisorPid) {
        var before = snapshot().Distinct().Take(2).ToArray();
        if (before.Length != 1 || before[0] == supervisorPid) return null;
        Process candidate;
        try { candidate = Process.GetProcessById(before[0]); }
        catch (ArgumentException) { return null; }
        using (candidate) {
            // Job.Owns opens the process handle and Process holds it until disposal.
            if (!job.Owns(candidate) || candidate.HasExited) return null;
            var identity = SharingProcess.Capture(candidate);
            var after = snapshot().Distinct().Take(2).ToArray();
            return after.Length == 1 && after[0] == identity.Pid && !candidate.HasExited ? identity : null;
        }
    }

    internal static IEnumerable<int> Owners(string host, int port) {
        var addresses = IPAddress.TryParse(host, out var address) ? [address] : Dns.GetHostAddresses(host);
        foreach (var group in addresses.GroupBy(value => value.AddressFamily))
            foreach (var owner in Read(group.Key, group.ToHashSet(), port)) yield return owner;
    }

    private static IEnumerable<int> Read(AddressFamily family, HashSet<IPAddress> addresses, int port) {
        bool ipv6 = family == AddressFamily.InterNetworkV6;
        // The native tables have a DWORD count followed by MIB_TCP[6]ROW_OWNER_PID rows.
        int rowSize = ipv6 ? 56 : 24;
        int localAddressOffset = ipv6 ? 0 : 4;
        int localPortOffset = ipv6 ? 20 : 8;
        int stateOffset = ipv6 ? 48 : 0;
        int pidOffset = ipv6 ? 52 : 20;
        uint size = 0;
        byte[]? bytes = null;
        for (int attempt = 0; attempt < 4; attempt++) {
            var result = GetExtendedTcpTable(bytes, ref size, 0, (int)family, OwnerPidListener, 0);
            if (result == 0 && bytes != null) {
                int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                if (count < 0 || count > (bytes.Length - 4) / rowSize) throw new IOException("Invalid Windows TCP listener table.");
                for (int index = 0; index < count; index++) {
                    int offset = 4 + index * rowSize;
                    if (BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + stateOffset)) != 2 ||
                        BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + localPortOffset)) != port) continue;
                    var localAddress = bytes.AsSpan(offset + localAddressOffset, ipv6 ? 16 : 4);
                    var listener = ipv6
                        ? new IPAddress(localAddress, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 16)))
                        : new IPAddress(localAddress);
                    if (!addresses.Contains(listener)) continue;
                    int pid = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + pidOffset));
                    if (pid > 0) yield return pid;
                }
                yield break;
            }
            if (result != InsufficientBuffer || size < 4 || size > 16 * 1024 * 1024) throw new Win32Exception((int)result);
            bytes = new byte[size];
        }
        throw new IOException("Windows TCP listener ownership changed during inspection.");
    }
}
