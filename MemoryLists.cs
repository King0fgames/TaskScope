using System;
using System.Runtime.InteropServices;

namespace TaskScope;

/// <summary>
/// How physical memory is split into in use / modified / standby / free, from the Memory performance
/// counters (no administrator rights needed), plus hardware-reserved memory.
/// </summary>
public sealed class MemoryLists : IDisposable
{
    public sealed class Result
    {
        public double Total, Installed, Reserved, Modified, Standby, Free;
    }

    IntPtr _q;
    readonly IntPtr _modified, _standbyCore, _standbyNormal, _standbyReserve, _free;
    readonly double _installed;

    public MemoryLists()
    {
        _q = Pdh.Open();
        _modified = Pdh.Add(_q, @"\Memory\Modified Page List Bytes");
        _standbyCore = Pdh.Add(_q, @"\Memory\Standby Cache Core Bytes");
        _standbyNormal = Pdh.Add(_q, @"\Memory\Standby Cache Normal Priority Bytes");
        _standbyReserve = Pdh.Add(_q, @"\Memory\Standby Cache Reserve Bytes");
        _free = Pdh.Add(_q, @"\Memory\Free & Zero Page List Bytes");
        if (GetPhysicallyInstalledSystemMemory(out ulong kb)) _installed = kb * 1024.0;
    }

    public Result Sample()
    {
        var r = new Result { Installed = _installed };
        var m = Native.MemoryStatus();
        r.Total = m.ullTotalPhys;
        if (_installed > r.Total) r.Reserved = _installed - r.Total;
        if (_q == IntPtr.Zero || Native.PdhCollectQueryData(_q) != 0) return r;
        r.Modified = Read(_modified);
        r.Standby = Read(_standbyCore) + Read(_standbyNormal) + Read(_standbyReserve);
        r.Free = Read(_free);
        return r;
    }

    static double Read(IntPtr counter)
    {
        double v = 0;
        Pdh.Read(counter, Pdh.FMT_DOUBLE, (_, x, _) => v += x);
        return v;
    }

    public void Dispose()
    {
        if (_q != IntPtr.Zero) { Native.PdhCloseQuery(_q); _q = IntPtr.Zero; }
    }

    [DllImport("kernel32.dll")] static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);
}

/// <summary>What well-known ports are usually for, shown next to listening ports.</summary>
public static class Services
{
    public static string Name(int port, bool udp) => (port, udp) switch
    {
        (53, _) => "DNS",
        (67 or 68, true) => "DHCP",
        (80, false) => "HTTP",
        (88, _) => "Kerberos",
        (123, true) => "Time (NTP)",
        (135, false) => "RPC endpoint mapper",
        (137, true) => "NetBIOS name",
        (138, true) => "NetBIOS datagram",
        (139, false) => "NetBIOS session (file sharing)",
        (443, false) => "HTTPS",
        (443, true) => "QUIC (HTTP/3)",
        (445, false) => "SMB (file sharing)",
        (500 or 4500, true) => "IPsec / VPN",
        (1900, true) => "SSDP (device discovery)",
        (3389, _) => "Remote Desktop",
        (3702, true) => "WS-Discovery",
        (5040, false) => "Connected Devices Platform",
        (5353, true) => "mDNS (Bonjour)",
        (5355, true) => "LLMNR (name resolution)",
        (5357, false) => "Network discovery (WSD)",
        (5985, false) => "WinRM (HTTP)",
        (5986, false) => "WinRM (HTTPS)",
        (7680, false) => "Delivery Optimization",
        (49664 or 49665 or 49666 or 49667 or 49668 or 49669 or 49670, false) => "RPC (dynamic)",
        _ => "",
    };
}
