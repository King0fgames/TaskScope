using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TaskScope;

/// <summary>A TCP connection or a UDP/TCP endpoint, with the process that owns it.</summary>
public sealed record SocketEntry(int Pid, bool Udp, bool V6, IPAddress LocalAddr, int LocalPort,
                                 IPAddress? RemoteAddr, int RemotePort, int State)
{
    public bool Listening => Udp || State == 2;

    public static string StateName(int state) => state switch
    {
        1 => "Closed", 2 => "Listening", 3 => "SYN sent", 4 => "SYN received", 5 => "Established",
        6 => "FIN wait 1", 7 => "FIN wait 2", 8 => "Close wait", 9 => "Closing", 10 => "Last ACK",
        11 => "Time wait", 12 => "Delete TCB", _ => "",
    };
}

/// <summary>
/// The TCP and UDP tables Windows keeps (what <c>netstat -ano</c> shows). Reading them needs no special rights.
/// </summary>
public static unsafe class SocketTables
{
    const int AF_INET = 2, AF_INET6 = 23;
    const int TCP_TABLE_OWNER_PID_ALL = 5, UDP_TABLE_OWNER_PID = 1;

    public static List<SocketEntry> Read()
    {
        var list = new List<SocketEntry>(512);
        ReadTcp(AF_INET, list);
        ReadTcp(AF_INET6, list);
        ReadUdp(AF_INET, list);
        ReadUdp(AF_INET6, list);
        return list;
    }

    static int Port(uint p) => (int)(((p & 0xFF) << 8) | ((p >> 8) & 0xFF));

    static void ReadTcp(int af, List<SocketEntry> list)
    {
        var buf = Get((IntPtr b, ref int size) => GetExtendedTcpTable(b, ref size, false, af, TCP_TABLE_OWNER_PID_ALL, 0));
        if (buf == IntPtr.Zero) return;
        try
        {
            uint n = *(uint*)buf;
            byte* row = (byte*)buf + 4;
            for (int i = 0; i < n; i++)
            {
                if (af == AF_INET)
                {
                    // MIB_TCPROW_OWNER_PID: state, local addr, local port, remote addr, remote port, pid
                    uint* r = (uint*)(row + i * 24);
                    list.Add(new SocketEntry((int)r[5], false, false, new IPAddress(r[1]), Port(r[2]),
                                             new IPAddress(r[3]), Port(r[4]), (int)r[0]));
                }
                else
                {
                    // MIB_TCP6ROW_OWNER_PID: local addr[16], scope, port, remote addr[16], scope, port, state, pid
                    byte* r = row + i * 56;
                    list.Add(new SocketEntry(*(int*)(r + 52), false, true,
                        new IPAddress(new ReadOnlySpan<byte>(r, 16), *(uint*)(r + 16)), Port(*(uint*)(r + 20)),
                        new IPAddress(new ReadOnlySpan<byte>(r + 24, 16), *(uint*)(r + 40)), Port(*(uint*)(r + 44)),
                        *(int*)(r + 48)));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static void ReadUdp(int af, List<SocketEntry> list)
    {
        var buf = Get((IntPtr b, ref int size) => GetExtendedUdpTable(b, ref size, false, af, UDP_TABLE_OWNER_PID, 0));
        if (buf == IntPtr.Zero) return;
        try
        {
            uint n = *(uint*)buf;
            byte* row = (byte*)buf + 4;
            for (int i = 0; i < n; i++)
            {
                if (af == AF_INET)
                {
                    uint* r = (uint*)(row + i * 12); // local addr, local port, pid
                    list.Add(new SocketEntry((int)r[2], true, false, new IPAddress(r[0]), Port(r[1]), null, 0, 0));
                }
                else
                {
                    byte* r = row + i * 28;          // local addr[16], scope, port, pid
                    list.Add(new SocketEntry(*(int*)(r + 24), true, true,
                        new IPAddress(new ReadOnlySpan<byte>(r, 16), *(uint*)(r + 16)), Port(*(uint*)(r + 20)), null, 0, 0));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    delegate uint TableCall(IntPtr buf, ref int size);

    static IntPtr Get(TableCall call)
    {
        int size = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            call(IntPtr.Zero, ref size); // ERROR_INSUFFICIENT_BUFFER, sets size
            if (size <= 0) return IntPtr.Zero;
            size += 4096; // the table can grow between the two calls
            IntPtr b = Marshal.AllocHGlobal(size);
            uint st = call(b, ref size);
            if (st == 0) return b;
            Marshal.FreeHGlobal(b);
            if (st != 122) return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
}

/// <summary>
/// Turns the network trace's per-connection byte counts into local/remote endpoints. The trace logs
/// "source" and "destination"; which of them is the local side, and the byte order of the ports, are
/// checked against the socket tables, so they come out right whichever way Windows logs them.
/// </summary>
public sealed class FlowResolver
{
    // Orientation 0: source is local, ports in network order. 1: destination is local.
    // 2 and 3: the same with ports already in host order.
    readonly int[] _votes = new int[4];
    int _default;

    public readonly record struct Resolved(IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort);

    public Resolved Resolve(NetFlowKey k, HashSet<(int pid, bool udp, int port)> localPorts)
    {
        int found = -1;
        for (int o = 0; o < 4 && found < 0; o++)
        {
            int cand = (_default + o) % 4;
            if (localPorts.Contains((k.Pid, k.Udp, LocalPort(k, cand)))) found = cand;
        }
        if (found >= 0)
        {
            _votes[found]++;
            if (_votes[found] > _votes[_default] + 3) _default = found;
        }
        int use = found >= 0 ? found : _default;
        bool srcLocal = use is 0 or 2;
        var s = NetFlowKey.ToIp(k.SAddr, k.V6);
        var d = NetFlowKey.ToIp(k.DAddr, k.V6);
        int sp = Port(k.SPort, use), dp = Port(k.DPort, use);
        return srcLocal ? new Resolved(s, sp, d, dp) : new Resolved(d, dp, s, sp);
    }

    static int Port(ushort raw, int orientation) => orientation < 2 ? NetFlowKey.Swap(raw) : raw;
    static int LocalPort(NetFlowKey k, int o) => Port(o is 0 or 2 ? k.SPort : k.DPort, o);
}

/// <summary>Reverse DNS names for remote addresses, looked up in the background and cached.</summary>
public static class HostNames
{
    static readonly ConcurrentDictionary<IPAddress, string> Cache = new();
    static readonly SemaphoreSlim Gate = new(4);

    /// <summary>The cached name, "" while it is being looked up or when there is none.</summary>
    public static string Get(IPAddress? ip)
    {
        if (ip == null || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return "";
        if (IPAddress.IsLoopback(ip)) return "localhost";
        if (Cache.TryGetValue(ip, out var name)) return name;
        Cache[ip] = "";
        _ = Task.Run(async () =>
        {
            await Gate.WaitAsync();
            try
            {
                var lookup = Dns.GetHostEntryAsync(ip);
                if (await Task.WhenAny(lookup, Task.Delay(5000)) == lookup && lookup.Result.HostName is { Length: > 0 } h &&
                    h != ip.ToString())
                    Cache[ip] = h;
            }
            catch (SocketException) { }
            catch (Exception) { }
            finally { Gate.Release(); }
        });
        return "";
    }

    /// <summary>"1.2.3.4" or "[::1]" with the port, as Resource Monitor shows addresses.</summary>
    public static string Format(IPAddress? ip) =>
        ip == null ? "" : ip.AddressFamily == AddressFamily.InterNetworkV6 ? ip.ToString() : ip.ToString();
}
