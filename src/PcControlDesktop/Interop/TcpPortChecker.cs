using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace PcControlDesktop.Interop;

internal static class TcpPortChecker
{
    private const int AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    private const uint LOOPBACK_ADDR = 0x0100007Fu; // 127.0.0.1

    public static bool IsLoopbackPortOccupied(int port)
    {
        try
        {
            IPEndPoint[] listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            foreach (IPEndPoint ep in listeners)
            {
                if (ep.Port == port &&
                    (ep.Address.Equals(IPAddress.Loopback) || ep.Address.Equals(IPAddress.Any)))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Fall through
        }

        return false;
    }

    public static bool IsProcessListeningOnLoopbackPort(int pid, int port)
    {
        int bufferSize = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
        if (bufferSize <= 0) return false;

        IntPtr tcpTablePtr = Marshal.AllocHGlobal(bufferSize);
        try
        {
            uint result = GetExtendedTcpTable(tcpTablePtr, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (result != 0) return false;

            int rowCount = Marshal.ReadInt32(tcpTablePtr);
            IntPtr rowPtr = IntPtr.Add(tcpTablePtr, sizeof(int));
            int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

            for (int i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                int localPort = ((int)(row.LocalPort & 0xFF) << 8) | ((int)(row.LocalPort >> 8) & 0xFF);
                if (row.OwningPid == pid && localPort == port && row.LocalAddr == LOOPBACK_ADDR)
                {
                    return true;
                }

                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }

            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(tcpTablePtr);
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public int OwningPid;
    }
}
