using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TaskScope;

/// <summary>One link of a wait chain: a thread, or the lock / object it waits on.</summary>
public sealed record WaitNode(bool IsThread, int Pid, int Tid, string Object, string Status, uint WaitMs);

/// <summary>
/// Wait Chain Traversal: for each thread of a process, what it waits on and who holds that, across processes
/// (Resource Monitor's "Analyze wait chain").
/// </summary>
public static unsafe class WaitChain
{
    const int WCT_MAX_NODE_COUNT = 16;
    const uint WCT_OUT_OF_PROC_FLAG = 0x1, WCT_OUT_OF_PROC_CS_FLAG = 0x4;

    /// <summary>Every thread's chain; a chain with one node is a thread that isn't waiting on anything traceable.</summary>
    public static List<(int tid, List<WaitNode> chain, bool cycle)> Analyze(IEnumerable<int> threadIds, out string? error)
    {
        error = null;
        var result = new List<(int, List<WaitNode>, bool)>();
        IntPtr session = OpenThreadWaitChainSession(0, IntPtr.Zero);
        if (session == IntPtr.Zero) { error = $"wait chain session error {Marshal.GetLastWin32Error()}"; return result; }
        try
        {
            var nodes = new NODE[WCT_MAX_NODE_COUNT];
            foreach (int tid in threadIds)
            {
                uint count = WCT_MAX_NODE_COUNT;
                fixed (NODE* n = nodes)
                {
                    if (!GetThreadWaitChain(session, IntPtr.Zero, WCT_OUT_OF_PROC_FLAG | WCT_OUT_OF_PROC_CS_FLAG,
                                            (uint)tid, &count, n, out int cycle))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == 5 && error == null) error = "access denied";
                        continue;
                    }
                    var chain = new List<WaitNode>((int)count);
                    for (int i = 0; i < count && i < WCT_MAX_NODE_COUNT; i++)
                    {
                        var x = n + i;
                        if (x->ObjectType == 8) // WctThreadType
                            chain.Add(new WaitNode(true, (int)x->ProcessId, (int)x->ThreadId, "", Status(x->ObjectStatus), WaitedMs(x->WaitTime)));
                        else
                        {
                            string name = new string(x->Name, 0, 128).TrimEnd('\0');
                            chain.Add(new WaitNode(false, 0, 0, TypeName(x->ObjectType) + (name.Length > 0 ? $" {name}" : ""),
                                                   Status(x->ObjectStatus), 0));
                        }
                    }
                    result.Add((tid, chain, cycle != 0));
                }
            }
        }
        finally { CloseThreadWaitChainSession(session); }
        return result;
    }

    /// <summary>
    /// WCT reports when the wait began in clock interrupt ticks since boot (usually 15.6 ms each);
    /// turn that into how long the thread has been waiting.
    /// </summary>
    static uint WaitedMs(uint sinceTicks)
    {
        if (sinceTicks == 0 || !GetSystemTimeAdjustment(out _, out uint increment, out _) || increment == 0) return 0;
        double began = sinceTicks * (increment / 10000.0);
        double now = Environment.TickCount64;
        return began > now ? 0 : (uint)Math.Min(uint.MaxValue, now - began);
    }

    [DllImport("kernel32.dll")] static extern bool GetSystemTimeAdjustment(out uint adjustment, out uint increment, out bool disabled);

    static string TypeName(uint t) => t switch
    {
        1 => "Critical section", 2 => "SendMessage to a window", 3 => "Mutex", 4 => "ALPC call", 5 => "COM call",
        6 => "Waiting for a thread", 7 => "Waiting for a process", 9 => "COM activation", 11 => "Socket I/O", 12 => "SMB I/O",
        _ => "Unknown object",
    };

    static string Status(uint s) => s switch
    {
        1 => "no access", 2 => "running", 3 => "blocked", 4 => "PID only", 5 => "PID only (RPCSS)", 6 => "owned",
        7 => "not owned", 8 => "abandoned", 10 => "error", _ => "unknown",
    };

    /// <summary>WAITCHAIN_NODE_INFO (280 bytes): type, status, then a lock (name, timeout, alertable) or a thread.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 280)]
    struct NODE
    {
        [FieldOffset(0)] public uint ObjectType;
        [FieldOffset(4)] public uint ObjectStatus;
        [FieldOffset(8)] public fixed char Name[128];
        [FieldOffset(8)] public uint ProcessId;
        [FieldOffset(12)] public uint ThreadId;
        [FieldOffset(16)] public uint WaitTime;
        [FieldOffset(20)] public uint ContextSwitches;
    }

    [DllImport("advapi32.dll", SetLastError = true)] static extern IntPtr OpenThreadWaitChainSession(uint flags, IntPtr callback);
    [DllImport("advapi32.dll")] static extern void CloseThreadWaitChainSession(IntPtr session);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetThreadWaitChain(IntPtr session, IntPtr context, uint flags, uint threadId, uint* nodeCount,
                                          NODE* nodes, out int isCycle);
}
