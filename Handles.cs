using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TaskScope;

/// <summary>A named handle or a loaded module (DLL) found in a process.</summary>
public sealed record HandleHit(int Pid, string Type, string Name, string Detail);

/// <summary>
/// Lists the named handles (files, registry keys, mutexes, …) and modules of processes, the data behind
/// Resource Monitor's "Associated handles" search. Other users' and elevated processes need administrator rights.
/// </summary>
public static unsafe class HandleSearch
{
    const int SystemExtendedHandleInformation = 64;
    const int ObjectNameInformation = 1, ObjectTypeInformation = 2;
    const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
    const uint PROCESS_DUP_HANDLE = 0x40, PROCESS_QUERY_INFORMATION = 0x400, PROCESS_VM_READ = 0x10;
    const uint DUPLICATE_SAME_ACCESS = 2;

    /// <summary>Object types worth naming; others (Event without a name, IoCompletion, …) are skipped.</summary>
    static readonly HashSet<string> NamedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "File", "Key", "Mutant", "Event", "Section", "Semaphore", "Directory", "SymbolicLink", "Process", "Thread",
        "Desktop", "WindowStation", "ALPC Port", "Timer", "Job", "Partition",
    };

    /// <summary>
    /// Handles whose name contains <paramref name="text"/> (all named handles when it is empty),
    /// in the processes <paramref name="wantPid"/> accepts.
    /// </summary>
    public static List<HandleHit> Handles(string text, Func<int, bool> wantPid, Func<int, string> procName,
                                          Action<string>? progress, CancellationToken ct, out int denied)
    {
        denied = 0;
        Timeouts = 0;
        var hits = new List<HandleHit>();
        var (buf, count) = QueryHandles();
        if (buf == IntPtr.Zero) return hits;
        var typeNames = new Dictionary<ushort, string>();
        var procHandles = new Dictionary<int, IntPtr>();
        var deniedPids = new HashSet<int>();
        IntPtr self = GetCurrentProcess();
        int selfPid = Environment.ProcessId;
        var drives = DriveMap();
        using var names = new NameWorker();
        try
        {
            byte* e = (byte*)buf + 16;
            for (long i = 0; i < count; i++, e += 40)
            {
                if ((i & 0xFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke($"Checked {i:N0} of {count:N0} handles…");
                }
                int pid = (int)*(long*)(e + 8);
                if (pid == selfPid || !wantPid(pid)) continue;
                long handle = *(long*)(e + 16);
                uint access = *(uint*)(e + 24);
                ushort typeIndex = *(ushort*)(e + 30);

                if (!procHandles.TryGetValue(pid, out IntPtr ph))
                {
                    ph = Native.OpenProcess(PROCESS_DUP_HANDLE, false, pid);
                    procHandles[pid] = ph;
                    if (ph == IntPtr.Zero) deniedPids.Add(pid);
                }
                if (ph == IntPtr.Zero) continue;
                if (!DuplicateHandle(ph, (IntPtr)handle, self, out IntPtr dup, 0, false, DUPLICATE_SAME_ACCESS)) continue;
                try
                {
                    if (!typeNames.TryGetValue(typeIndex, out var type))
                        typeNames[typeIndex] = type = QueryString(dup, ObjectTypeInformation) ?? "";
                    if (!NamedTypes.Contains(type)) continue;
                    string? name = type switch
                    {
                        "Process" => ProcessName(dup, procName),
                        "Thread" => ThreadName(dup, procName),
                        // Asking a file handle for its name can hang on some pipes, so it runs on a worker with a timeout.
                        "File" => HangProne(access) ? null : names.Query(dup),
                        _ => QueryString(dup, ObjectNameInformation),
                    };
                    if (string.IsNullOrEmpty(name)) continue;
                    name = Friendly(type, name, drives);
                    if (text.Length > 0 && !name.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                    hits.Add(new HandleHit(pid, TypeLabel(type), name, $"0x{handle:X}"));
                }
                finally { Native.CloseHandle(dup); }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            foreach (var h in procHandles.Values) if (h != IntPtr.Zero) Native.CloseHandle(h);
        }
        denied = deniedPids.Count;
        return hits;
    }

    /// <summary>Loaded modules whose path contains <paramref name="text"/> (all of them when it is empty).</summary>
    public static List<HandleHit> Modules(string text, IEnumerable<int> pids, CancellationToken ct, out int denied)
    {
        denied = 0;
        var hits = new List<HandleHit>();
        var mods = new IntPtr[1024];
        var sb = new StringBuilder(1024);
        foreach (int pid in pids)
        {
            ct.ThrowIfCancellationRequested();
            if (pid <= 4) continue;
            IntPtr h = Native.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
            if (h == IntPtr.Zero) { denied++; continue; }
            try
            {
                if (!K32EnumProcessModulesEx(h, mods, mods.Length * IntPtr.Size, out int needed, 3 /* LIST_MODULES_ALL */)) { denied++; continue; }
                int n = Math.Min(mods.Length, needed / IntPtr.Size);
                for (int i = 0; i < n; i++)
                {
                    sb.Clear();
                    if (K32GetModuleFileNameExW(h, mods[i], sb, sb.Capacity) == 0) continue;
                    string path = sb.ToString();
                    if (text.Length > 0 && !path.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                    string detail = $"0x{(long)mods[i]:X}";
                    if (K32GetModuleInformation(h, mods[i], out var info, sizeof(MODULEINFO)))
                        detail += $" · {info.SizeOfImage / 1024:N0} KB";
                    string ver = Version(path);
                    hits.Add(new HandleHit(pid, "Module", path, ver.Length > 0 ? $"{ver} · {detail}" : detail));
                }
            }
            finally { Native.CloseHandle(h); }
        }
        return hits;
    }

    /// <summary>Access masks of synchronous pipe handles, whose name query blocks (the same list Sysinternals tools skip).</summary>
    static bool HangProne(uint access) => access is 0x0012019F or 0x001A019F or 0x00120189 or 0x00100000 or 0x0012008D;

    static readonly ConcurrentDictionary<string, string> Versions = new(StringComparer.OrdinalIgnoreCase);

    static string Version(string path) => Versions.GetOrAdd(path, p =>
    {
        try { return FileVersionInfo.GetVersionInfo(p).FileVersion?.Trim() ?? ""; }
        catch { return ""; }
    });

    static string TypeLabel(string type) => type switch
    {
        "Key" => "Registry key", "Mutant" => "Mutex", "ALPC Port" => "ALPC port", "SymbolicLink" => "Symbolic link",
        "WindowStation" => "Window station", "Directory" => "Object directory", _ => type,
    };

    /// <summary>\Device\HarddiskVolume3\x → C:\x, \REGISTRY\MACHINE\x → HKLM\x.</summary>
    internal static string Friendly(string type, string name, List<(string device, string drive)> drives)
    {
        if (type == "File")
        {
            foreach (var (device, drive) in drives)
                if (name.StartsWith(device, StringComparison.OrdinalIgnoreCase) &&
                    (name.Length == device.Length || name[device.Length] == '\\'))
                    return drive + name[device.Length..];
        }
        else if (type == "Key")
        {
            if (name.StartsWith(@"\REGISTRY\MACHINE", StringComparison.OrdinalIgnoreCase)) return "HKLM" + name[17..];
            if (name.StartsWith(@"\REGISTRY\USER", StringComparison.OrdinalIgnoreCase)) return "HKU" + name[14..];
        }
        return name;
    }

    internal static List<(string device, string drive)> DriveMap()
    {
        var map = new List<(string, string)>();
        var sb = new StringBuilder(1024);
        for (char c = 'A'; c <= 'Z'; c++)
        {
            sb.Clear();
            if (QueryDosDeviceW($"{c}:", sb, sb.Capacity) > 0) map.Add((sb.ToString(), $"{c}:"));
        }
        return map;
    }

    static string ProcessName(IntPtr h, Func<int, string> procName)
    {
        int pid = GetProcessId(h);
        return pid == 0 ? "" : $"{procName(pid)} ({pid})";
    }

    static string ThreadName(IntPtr h, Func<int, string> procName)
    {
        int tid = GetThreadId(h), pid = GetProcessIdOfThread(h);
        return tid == 0 ? "" : $"{procName(pid)} ({pid}): thread {tid}";
    }

    static (IntPtr buf, long count) QueryHandles()
    {
        int size = 4 << 20;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            IntPtr b = Marshal.AllocHGlobal(size);
            int st = Native.NtQuerySystemInformation(SystemExtendedHandleInformation, b, size, out int needed);
            if (st == 0) return (b, *(long*)b);
            Marshal.FreeHGlobal(b);
            if (st != STATUS_INFO_LENGTH_MISMATCH) return (IntPtr.Zero, 0);
            size = Math.Max(size * 2, needed + (1 << 20));
        }
        return (IntPtr.Zero, 0);
    }

    /// <summary>NtQueryObject for a name or type: the result starts with a UNICODE_STRING.</summary>
    internal static string? QueryString(IntPtr h, int cls)
    {
        const int size = 2048;
        byte* b = stackalloc byte[size];
        if (NtQueryObject(h, cls, (IntPtr)b, size, out _) != 0) return null;
        ushort len = *(ushort*)b;
        IntPtr s = *(IntPtr*)(b + 8);
        return len == 0 || s == IntPtr.Zero ? null : new string((char*)s, 0, len / 2);
    }

    /// <summary>
    /// Queries file handle names on a worker thread. If a query does not come back in time (a pipe with a
    /// pending read can block it forever) the worker is abandoned and a fresh one takes over.
    /// </summary>
    /// <summary>File name queries that timed out in the last search.</summary>
    public static int Timeouts;

    sealed class NameWorker : IDisposable
    {
        sealed class Job
        {
            public IntPtr Handle;
            public string? Result;
            public readonly ManualResetEventSlim Done = new();
        }

        BlockingCollection<Job> _queue = null!;

        public NameWorker() => StartThread();

        void StartThread()
        {
            var q = _queue = new BlockingCollection<Job>();
            new Thread(() =>
            {
                foreach (var job in q.GetConsumingEnumerable())
                {
                    // Even GetFileType waits for a synchronous file's lock, so both calls run here.
                    // Pipes are where queries hang; their names are rarely what anyone searches for.
                    job.Result = GetFileType(job.Handle) == 3 /* FILE_TYPE_PIPE */ ? null : QueryString(job.Handle, ObjectNameInformation);
                    job.Done.Set();
                }
            }) { IsBackground = true, Name = "TaskScope handle names" }.Start();
        }

        public string? Query(IntPtr h)
        {
            var job = new Job { Handle = h };
            _queue.Add(job);
            if (job.Done.Wait(100)) return job.Result;
            Timeouts++;
            _queue.CompleteAdding(); // the stuck thread exits if it ever wakes up
            StartThread();
            return null;
        }

        public void Dispose() => _queue.CompleteAdding();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MODULEINFO { public IntPtr BaseOfDll; public uint SizeOfImage; public IntPtr EntryPoint; }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, uint access, bool inherit, uint options);
    [DllImport("ntdll.dll")] static extern int NtQueryObject(IntPtr h, int cls, IntPtr buf, int len, out int ret);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr h);
    [DllImport("kernel32.dll")] static extern int GetProcessId(IntPtr h);
    [DllImport("kernel32.dll")] static extern int GetThreadId(IntPtr h);
    [DllImport("kernel32.dll")] static extern int GetProcessIdOfThread(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint QueryDosDeviceW(string device, StringBuilder target, int max);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool K32EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] mods, int cb, out int needed, uint filter);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint K32GetModuleFileNameExW(IntPtr h, IntPtr mod, StringBuilder name, int size);
    [DllImport("kernel32.dll")]
    static extern bool K32GetModuleInformation(IntPtr h, IntPtr mod, out MODULEINFO info, int cb);
}
