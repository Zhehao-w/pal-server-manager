using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

internal static class RestListener
{
    internal static bool IsPortInUse(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);

    // REST always connects to 127.0.0.1. Reject ambiguous owners before sending credentials.
    internal static void RequireOwner(ServerPaths paths, int port)
    {
        var owners = Owners(port).Distinct().ToArray();
        RequireUniqueOwner(owners, ServerProcessService.GetSnapshot(paths).ProcessIds);
    }

    internal static void RequireUniqueOwner(int[] owners, IReadOnlyList<int> processes)
    {
        if (owners.Length != 1 || !processes.Contains(owners[0]))
            throw new IOException("无法确认本机 REST 端口属于当前 PalServer。请检查端口和进程权限。");
    }

    internal static IEnumerable<int> Owners(int port)
    {
        const int addressFamilyInet = 2, ownerPidListener = 3, insufficientBuffer = 122;
        var size = 0;
        byte[] buffer = [];
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var result = GetExtendedTcpTable(buffer, ref size, false, addressFamilyInet, ownerPidListener, 0);
            if (result == insufficientBuffer) { buffer = new byte[size]; continue; }
            if (result != 0) break;
            // MIB_TCPTABLE_OWNER_PID: count followed by six DWORDs per MIB_TCPROW_OWNER_PID.
            var count = BitConverter.ToInt32(buffer);
            for (var i = 0; i < count; i++)
            {
                var row = 4 + i * 24;
                var address = BitConverter.ToUInt32(buffer, row + 4);
                if (address is 0 or 0x0100007f &&
                    (ushort)IPAddress.NetworkToHostOrder(BitConverter.ToInt16(buffer, row + 8)) == port)
                    yield return BitConverter.ToInt32(buffer, row + 20);
            }
            yield break;
        }
        throw new IOException("无法读取本机 TCP 监听端口。");
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort, int family, int kind, int reserved);
}
