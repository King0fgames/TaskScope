using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace TaskScope;

public sealed class NetAdapterSample
{
    public string Name = "";
    /// <summary>Bytes per second.</summary>
    public double Send, Recv;
    /// <summary>Link speed in bits per second, 0 when unknown.</summary>
    public double Bandwidth;
}

/// <summary>Per network adapter send/receive throughput from the Network Interface counters.</summary>
public sealed class NetSampler : IDisposable
{
    IntPtr _q;
    readonly IntPtr _sent, _recv, _bw;

    public NetSampler()
    {
        try
        {
            _q = Pdh.Open();
            _sent = Pdh.Add(_q, @"\Network Interface(*)\Bytes Sent/sec");
            _recv = Pdh.Add(_q, @"\Network Interface(*)\Bytes Received/sec");
            _bw = Pdh.Add(_q, @"\Network Interface(*)\Current Bandwidth");
            if (_q != IntPtr.Zero) Native.PdhCollectQueryData(_q);
        }
        catch { _q = IntPtr.Zero; }
    }

    public List<NetAdapterSample> Sample()
    {
        var list = new List<NetAdapterSample>();
        if (_q == IntPtr.Zero || Native.PdhCollectQueryData(_q) != 0) return list;
        var byName = new Dictionary<string, NetAdapterSample>();
        NetAdapterSample Get(string inst)
        {
            if (!byName.TryGetValue(inst, out var a))
                // Counter instance names use [] for the () in adapter names.
                byName[inst] = a = new NetAdapterSample { Name = inst.Replace('[', '(').Replace(']', ')') };
            return a;
        }
        Pdh.Read(_sent, Pdh.FMT_DOUBLE, (n, v, _) => Get(n).Send = v);
        Pdh.Read(_recv, Pdh.FMT_DOUBLE, (n, v, _) => Get(n).Recv = v);
        Pdh.Read(_bw, Pdh.FMT_DOUBLE, (n, v, _) => Get(n).Bandwidth = v);
        // Tunnel and disconnected adapters report no link speed; keep them only while they carry traffic.
        foreach (var a in byName.Values)
            if (a.Bandwidth > 0 || a.Send + a.Recv > 0) list.Add(a);
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    public void Dispose()
    {
        if (_q != IntPtr.Zero) { Native.PdhCloseQuery(_q); _q = IntPtr.Zero; }
    }
}

/// <summary>
/// Per-process network bytes from a real-time ETW session on the Microsoft-Windows-Kernel-Network provider
/// (TCP and UDP send/receive events, the same source Resource Monitor uses). Starting a trace session
/// needs administrator rights (or the Performance Log Users group); without them Available stays false.
/// </summary>
public sealed unsafe class NetTrace : IDisposable
{
    const string SessionName = "TaskScope Network";
    static readonly Guid KernelNetwork = new("7dd42a49-5329-4832-8dfd-43d979153a88");
    const ulong KeywordIPv4 = 0x10, KeywordIPv6 = 0x20;
    const ulong InvalidHandle = ulong.MaxValue;
    const int ERROR_ALREADY_EXISTS = 183;

    static NetTrace? _current;
    readonly object _lock = new();
    Dictionary<int, (long send, long recv)> _bytes = new();
    Dictionary<NetFlowKey, (long send, long recv)> _flows = new();
    volatile bool _collectFlows;
    ulong _session, _trace = InvalidHandle;
    Thread? _thread;

    public bool Available { get; }
    /// <summary>Why per-process network isn't available, or null.</summary>
    public string? Error { get; }

    public NetTrace()
    {
        try
        {
            int st = Start();
            if (st == ERROR_ALREADY_EXISTS) // left over from a TaskScope that didn't shut down cleanly
            {
                Stop(0);
                st = Start();
            }
            if (st != 0) { Error = st == 5 ? "needs administrator rights" : $"trace session error {st}"; return; }

            st = EnableTraceEx2(_session, KernelNetwork, 1 /* ENABLE_PROVIDER */, 4 /* informational */,
                                KeywordIPv4 | KeywordIPv6, 0, 0, IntPtr.Zero);
            if (st != 0) { Error = $"enable provider error {st}"; Stop(_session); return; }

            _current = this;
            var log = new EVENT_TRACE_LOGFILEW();
            fixed (char* name = SessionName)
            {
                log.LoggerName = (IntPtr)name;
                log.ProcessTraceMode = 0x100 /* REAL_TIME */ | 0x10000000 /* EVENT_RECORD */;
                log.EventRecordCallback = (IntPtr)(delegate* unmanaged<EVENT_RECORD*, void>)&OnEvent;
                _trace = OpenTraceW(&log);
            }
            if (_trace == InvalidHandle) { Error = $"open trace error {Marshal.GetLastWin32Error()}"; Stop(_session); return; }

            _thread = new Thread(() =>
            {
                ulong h = _trace;
                ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero); // blocks until the session stops
            }) { IsBackground = true, Name = "TaskScope network trace" };
            _thread.Start();
            Available = true;
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    /// <summary>Bytes sent and received per process since the last call.</summary>
    public Dictionary<int, (long send, long recv)> Take()
    {
        lock (_lock)
        {
            var b = _bytes;
            _bytes = new Dictionary<int, (long, long)>(Math.Max(16, b.Count));
            return b;
        }
    }

    /// <summary>The running trace, if any (there is at most one per TaskScope).</summary>
    public static NetTrace? Current => _current;

    /// <summary>Starts or stops splitting traffic by connection (the resource details window turns it on while open).</summary>
    public bool CollectFlows
    {
        get => _collectFlows;
        set { _collectFlows = value; if (!value) lock (_lock) _flows = new(); }
    }

    /// <summary>Bytes sent and received per connection (process + addresses + ports) since the last call.</summary>
    public Dictionary<NetFlowKey, (long send, long recv)> TakeFlows()
    {
        lock (_lock)
        {
            var f = _flows;
            _flows = new Dictionary<NetFlowKey, (long, long)>(Math.Max(16, f.Count));
            return f;
        }
    }

    [UnmanagedCallersOnly]
    static void OnEvent(EVENT_RECORD* e)
    {
        var self = _current;
        if (self == null || e->ProviderId != KernelNetwork || e->UserDataLength < 8) return;
        bool send;
        switch (e->Id)
        {
            case 10: case 26: case 42: case 58: send = true; break;   // TCPv4, TCPv6, UDPv4, UDPv6 sent
            case 11: case 27: case 43: case 59: send = false; break;  // … received
            default: return;
        }
        if (self._collectFlows) AddFlow(self, e, send);
        // Every send/receive event starts with PID (UInt32) and size (UInt32).
        int pid = *(int*)e->UserData;
        long size = *(uint*)((byte*)e->UserData + 4);
        lock (self._lock)
        {
            var cur = self._bytes.GetValueOrDefault(pid);
            self._bytes[pid] = send ? (cur.send + size, cur.recv) : (cur.send, cur.recv + size);
        }
    }

    /// <summary>
    /// Every send/receive event continues PID, size with daddr, saddr (4 or 16 bytes each), dport, sport.
    /// Ports are kept as logged; NetFlowKey.Resolve works out byte order and which side is local.
    /// </summary>
    static void AddFlow(NetTrace self, EVENT_RECORD* e, bool send)
    {
        bool v6 = e->Id is 26 or 27 or 58 or 59, udp = e->Id >= 42;
        int a = v6 ? 16 : 4;
        if (e->UserDataLength < 8 + 2 * a + 4) return;
        byte* d = (byte*)e->UserData;
        var key = new NetFlowKey(*(int*)d, udp, v6, NetFlowKey.Addr(d + 8, a), NetFlowKey.Addr(d + 8 + a, a),
                                 *(ushort*)(d + 8 + 2 * a), *(ushort*)(d + 10 + 2 * a));
        long size = *(uint*)(d + 4);
        lock (self._lock)
        {
            var cur = self._flows.GetValueOrDefault(key);
            self._flows[key] = send ? (cur.send + size, cur.recv) : (cur.send, cur.recv + size);
        }
    }

    int Start()
    {
        int size = sizeof(EVENT_TRACE_PROPERTIES) + (SessionName.Length + 1) * 2;
        byte* buf = stackalloc byte[size];
        new Span<byte>(buf, size).Clear();
        var p = (EVENT_TRACE_PROPERTIES*)buf;
        p->Wnode.BufferSize = (uint)size;
        p->Wnode.Flags = 0x00020000;   // WNODE_FLAG_TRACED_GUID
        p->Wnode.ClientContext = 1;    // QueryPerformanceCounter timestamps
        p->BufferSize = 64;            // KB
        p->MinimumBuffers = 4;
        p->MaximumBuffers = 64;
        p->LogFileMode = 0x100;        // EVENT_TRACE_REAL_TIME_MODE
        p->FlushTimer = 1;             // deliver events at least every second
        p->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);
        ulong h;
        int st = StartTraceW(&h, SessionName, p);
        if (st == 0) _session = h;
        return st;
    }

    static void Stop(ulong session)
    {
        int size = sizeof(EVENT_TRACE_PROPERTIES) + 1024;
        byte* buf = stackalloc byte[size];
        new Span<byte>(buf, size).Clear();
        var p = (EVENT_TRACE_PROPERTIES*)buf;
        p->Wnode.BufferSize = (uint)size;
        p->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);
        ControlTraceW(session, SessionName, p, 1 /* EVENT_TRACE_CONTROL_STOP */);
    }

    public void Dispose()
    {
        if (!Available) return;
        if (ReferenceEquals(_current, this)) _current = null;
        if (_trace != InvalidHandle) { CloseTrace(_trace); _trace = InvalidHandle; }
        Stop(_session);
    }

    // ───────────────────────── ETW interop ─────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    struct WNODE_HEADER
    {
        public uint BufferSize, ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset, LoggerNameOffset;
    }

    /// <summary>EVENT_TRACE_LOGFILEW (x64, 448 bytes); only the fields a real-time consumer sets.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    struct EVENT_TRACE_LOGFILEW
    {
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
    }

    /// <summary>EVENT_RECORD (x64): EVENT_HEADER (80 bytes), buffer context, user data.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    struct EVENT_RECORD
    {
        [FieldOffset(12)] public uint ProcessId;
        [FieldOffset(24)] public Guid ProviderId;
        [FieldOffset(40)] public ushort Id;
        [FieldOffset(86)] public ushort UserDataLength;
        [FieldOffset(96)] public IntPtr UserData;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int StartTraceW(ulong* handle, string name, EVENT_TRACE_PROPERTIES* props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int ControlTraceW(ulong handle, string name, EVENT_TRACE_PROPERTIES* props, uint control);
    [DllImport("advapi32.dll")]
    static extern int EnableTraceEx2(ulong handle, in Guid provider, uint control, byte level,
                                     ulong matchAny, ulong matchAll, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", SetLastError = true)] static extern ulong OpenTraceW(EVENT_TRACE_LOGFILEW* log);
    [DllImport("advapi32.dll")] static extern int ProcessTrace(ulong* handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] static extern int CloseTrace(ulong handle);
}

/// <summary>One connection's traffic as the network trace logs it: process, protocol, both addresses and ports.</summary>
public readonly record struct NetFlowKey(int Pid, bool Udp, bool V6, UInt128 DAddr, UInt128 SAddr, ushort DPort, ushort SPort)
{
    internal static unsafe UInt128 Addr(byte* p, int len)
    {
        UInt128 v = 0;
        new ReadOnlySpan<byte>(p, len).CopyTo(new Span<byte>(&v, 16));
        return v;
    }

    public static System.Net.IPAddress ToIp(UInt128 v, bool v6)
    {
        Span<byte> b = stackalloc byte[16];
        System.Runtime.InteropServices.MemoryMarshal.Write(b, in v);
        return new System.Net.IPAddress(v6 ? b : b[..4]);
    }

    public static ushort Swap(ushort port) => (ushort)((port >> 8) | (port << 8));
}
