using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace TaskScope;

/// <summary>Disk reads and writes of one file by one process since the last take.</summary>
public struct FileIo
{
    public long Read, Write, Count;
    /// <summary>Sum of response times in seconds.</summary>
    public double Response;
}

/// <summary>
/// Per-file disk activity from a kernel trace session (disk I/O with file names, plus thread starts so each
/// I/O can be charged to its process): the same source Resource Monitor's Disk tab uses. Runs only while
/// the resource details window is open, and needs administrator rights.
/// </summary>
public sealed unsafe class DiskTrace : IDisposable
{
    const string SessionName = "TaskScope Disk Activity";
    static readonly Guid ThreadGuid = new("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly Guid DiskIoGuid = new("3d6fa8d4-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly Guid FileIoGuid = new("90cbdc39-4a3e-11d1-84f4-0000f80464e3");
    static readonly Guid SessionGuid = new("6b1f6a2e-4c43-4d3c-9a8e-2f7d1d5b0c11");
    const uint EVENT_TRACE_FLAG_THREAD = 0x2, EVENT_TRACE_FLAG_DISK_IO = 0x100, EVENT_TRACE_FLAG_DISK_FILE_IO = 0x200;
    const uint EVENT_TRACE_REAL_TIME_MODE = 0x100, EVENT_TRACE_SYSTEM_LOGGER_MODE = 0x02000000;
    const ulong InvalidHandle = ulong.MaxValue;

    static DiskTrace? _current;
    readonly object _lock = new();
    readonly Dictionary<int, int> _threadPid = new();
    readonly Dictionary<ulong, string> _names = new();
    Dictionary<(int pid, ulong file), FileIo> _io = new();
    readonly double _qpcToSec = 1.0 / System.Diagnostics.Stopwatch.Frequency;
    ulong _session, _trace = InvalidHandle;

    public bool Available { get; }
    public string? Error { get; }

    public DiskTrace()
    {
        try
        {
            int st = Start();
            if (st == 183) { Stop(0); st = Start(); } // ERROR_ALREADY_EXISTS: left over from an earlier run
            if (st != 0) { Error = st == 5 ? "needs administrator rights" : $"trace session error {st}"; return; }

            _current = this;
            var log = new LOGFILE();
            fixed (char* name = SessionName)
            {
                log.LoggerName = (IntPtr)name;
                log.ProcessTraceMode = 0x100 /* REAL_TIME */ | 0x10000000 /* EVENT_RECORD */;
                log.EventRecordCallback = (IntPtr)(delegate* unmanaged<RECORD*, void>)&OnEvent;
                _trace = OpenTraceW(&log);
            }
            if (_trace == InvalidHandle) { Error = $"open trace error {Marshal.GetLastWin32Error()}"; Stop(_session); return; }
            new Thread(() => { ulong h = _trace; ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero); })
            { IsBackground = true, Name = "TaskScope disk trace" }.Start();
            Available = true;
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    /// <summary>I/O per (process, file) since the last call, and the file names seen so far.</summary>
    public Dictionary<(int pid, ulong file), FileIo> Take(out Dictionary<ulong, string> names)
    {
        lock (_lock)
        {
            var io = _io;
            _io = new(Math.Max(64, io.Count));
            names = new Dictionary<ulong, string>(io.Count);
            foreach (var k in io.Keys)
                if (_names.TryGetValue(k.file, out var n)) names[k.file] = n;
            return io;
        }
    }

    [UnmanagedCallersOnly]
    static void OnEvent(RECORD* e)
    {
        var self = _current;
        if (self == null) return;
        byte* d = (byte*)e->UserData;
        int len = e->UserDataLength;
        byte op = e->Opcode;

        if (e->ProviderId == DiskIoGuid)
        {
            if (op is not (10 or 11) || len < 48) return; // read, write
            uint size = *(uint*)(d + 8);
            ulong file = *(ulong*)(d + 24);
            double resp = *(ulong*)(d + 40) * self._qpcToSec;
            int tid = len >= 52 ? *(int*)(d + 48) : (int)e->ThreadId;
            lock (self._lock)
            {
                if (!self._threadPid.TryGetValue(tid, out int pid))
                    pid = e->ProcessId is 0 or uint.MaxValue ? 4 : (int)e->ProcessId;
                var key = (pid, file);
                var cur = self._io.GetValueOrDefault(key);
                if (op == 10) cur.Read += size; else cur.Write += size;
                cur.Count++;
                cur.Response += resp;
                self._io[key] = cur;
            }
        }
        else if (e->ProviderId == FileIoGuid)
        {
            if (op is not (0 or 32 or 36) || len < 10) return; // name, create, rundown
            ulong file = *(ulong*)d;
            int chars = (len - 8) / 2;
            var span = new ReadOnlySpan<char>(d + 8, chars);
            int end = span.IndexOf('\0');
            string name = new(end >= 0 ? span[..end] : span);
            lock (self._lock)
            {
                if (self._names.Count > 200_000) self._names.Clear();
                self._names[file] = name;
            }
        }
        else if (e->ProviderId == ThreadGuid)
        {
            if (len < 8) return;
            int pid = *(int*)d, tid = *(int*)(d + 4);
            lock (self._lock)
            {
                if (op is 1 or 3) self._threadPid[tid] = pid;   // start, rundown
                else if (op is 2 or 4) self._threadPid.Remove(tid);
            }
        }
    }

    int Start()
    {
        int size = sizeof(PROPS) + (SessionName.Length + 1) * 2;
        byte* buf = stackalloc byte[size];
        new Span<byte>(buf, size).Clear();
        var p = (PROPS*)buf;
        p->BufferSize0 = (uint)size;
        p->Guid = SessionGuid;
        p->Flags = 0x00020000;        // WNODE_FLAG_TRACED_GUID
        p->ClientContext = 1;         // QueryPerformanceCounter timestamps
        p->BufferSize = 64;
        p->MinimumBuffers = 8;
        p->MaximumBuffers = 128;
        p->LogFileMode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE;
        p->FlushTimer = 1;
        p->EnableFlags = EVENT_TRACE_FLAG_THREAD | EVENT_TRACE_FLAG_DISK_IO | EVENT_TRACE_FLAG_DISK_FILE_IO;
        p->LoggerNameOffset = (uint)sizeof(PROPS);
        ulong h;
        int st = StartTraceW(&h, SessionName, p);
        if (st == 0) _session = h;
        return st;
    }

    static void Stop(ulong session)
    {
        int size = sizeof(PROPS) + 1024;
        byte* buf = stackalloc byte[size];
        new Span<byte>(buf, size).Clear();
        var p = (PROPS*)buf;
        p->BufferSize0 = (uint)size;
        p->LoggerNameOffset = (uint)sizeof(PROPS);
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

    /// <summary>EVENT_TRACE_PROPERTIES with its WNODE_HEADER inlined (x64, 120 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct PROPS
    {
        public uint BufferSize0, ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext, Flags;
        public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset, LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    struct LOGFILE
    {
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    struct RECORD
    {
        [FieldOffset(8)] public uint ThreadId;
        [FieldOffset(12)] public uint ProcessId;
        [FieldOffset(24)] public Guid ProviderId;
        [FieldOffset(45)] public byte Opcode;
        [FieldOffset(86)] public ushort UserDataLength;
        [FieldOffset(96)] public IntPtr UserData;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int StartTraceW(ulong* handle, string name, PROPS* props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int ControlTraceW(ulong handle, string name, PROPS* props, uint control);
    [DllImport("advapi32.dll", SetLastError = true)] static extern ulong OpenTraceW(LOGFILE* log);
    [DllImport("advapi32.dll")] static extern int ProcessTrace(ulong* handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] static extern int CloseTrace(ulong handle);
}
