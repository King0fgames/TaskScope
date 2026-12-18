using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TaskScope;

/// <summary>
/// Writes .dmp files of a running process with dbghelp's MiniDumpWriteDump. The process is first cloned
/// with a process snapshot (PssCaptureSnapshot), so it is paused only for the moment the clone takes, not
/// for the whole time a large dump takes to write. If a snapshot can't be taken, the dump is written from
/// the live process instead, which pauses it until the dump is done.
/// </summary>
public static unsafe class Dump
{
    public enum Kind { Mini, Full }

    // MINIDUMP_TYPE
    const uint MiniDumpWithIndirectlyReferencedMemory = 0x40;
    const uint MiniDumpWithFullMemory = 0x2;
    const uint MiniDumpWithHandleData = 0x4;
    const uint MiniDumpWithUnloadedModules = 0x20;
    const uint MiniDumpWithFullMemoryInfo = 0x800;
    const uint MiniDumpWithThreadInfo = 0x1000;
    const uint MiniDumpWithTokenInformation = 0x40000;

    const uint Common = MiniDumpWithHandleData | MiniDumpWithUnloadedModules | MiniDumpWithFullMemoryInfo | MiniDumpWithThreadInfo;
    // What Windows Task Manager's "Create dump file" writes: all of the process's memory.
    const uint FullFlags = Common | MiniDumpWithFullMemory | MiniDumpWithTokenInformation;
    // Threads, stacks, modules, handles and the memory that stack pointers refer to: enough for a call stack.
    const uint MiniFlags = Common | MiniDumpWithIndirectlyReferencedMemory;

    const uint PROCESS_CREATE_PROCESS = 0x0080;
    const uint PROCESS_VM_READ = 0x0010;
    const uint PROCESS_DUP_HANDLE = 0x0040;
    const uint PROCESS_QUERY_INFORMATION = 0x0400;

    // PSS_CAPTURE_FLAGS, as in Microsoft's "Using PSS to capture a dump" sample.
    const uint PssFlags =
        0x00000001 | // PSS_CAPTURE_VA_CLONE
        0x00000004 | // PSS_CAPTURE_HANDLES
        0x00000008 | // PSS_CAPTURE_HANDLE_NAME_INFORMATION
        0x00000010 | // PSS_CAPTURE_HANDLE_BASIC_INFORMATION
        0x00000020 | // PSS_CAPTURE_HANDLE_TYPE_SPECIFIC_INFORMATION
        0x00000040 | // PSS_CAPTURE_HANDLE_TRACE
        0x00000080 | // PSS_CAPTURE_THREADS
        0x00000100 | // PSS_CAPTURE_THREAD_CONTEXT
        0x00000200 | // PSS_CAPTURE_THREAD_CONTEXT_EXTENDED
        0x04000000 | // PSS_CREATE_BREAKAWAY_OPTIONAL
        0x08000000 | // PSS_CREATE_BREAKAWAY
        0x20000000 | // PSS_CREATE_USE_VM_ALLOCATIONS
        0x80000000;  // PSS_CREATE_RELEASE_SECTION
    const uint CONTEXT_ALL_AMD64 = 0x0010001F;

    const int IsProcessSnapshotCallback = 16;
    const int S_FALSE = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct MINIDUMP_CALLBACK_INFORMATION
    {
        public IntPtr CallbackRoutine;
        public IntPtr CallbackParam;
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    static extern bool MiniDumpWriteDump(IntPtr hProcess, int processId, SafeFileHandle hFile, uint dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, MINIDUMP_CALLBACK_INFORMATION* callbackParam);

    [DllImport("kernel32.dll")] static extern int PssCaptureSnapshot(IntPtr process, uint flags, uint threadContextFlags, out IntPtr snapshot);
    [DllImport("kernel32.dll")] static extern int PssFreeSnapshot(IntPtr process, IntPtr snapshot);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

    /// <summary>dbghelp is single-threaded: only one dump at a time.</summary>
    static readonly object DbgHelpLock = new();

    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskScope", "Dumps");

    /// <summary>Writes a dump of <paramref name="p"/> into <see cref="Folder"/> and returns its path.</summary>
    public static string Write(ProcRow p, Kind kind)
    {
        if (p.Pid == Environment.ProcessId) throw new InvalidOperationException("TaskScope can't dump itself");
        if (p.Pid <= 4) throw new InvalidOperationException("this is part of the Windows kernel and has no user-mode memory to dump");

        Directory.CreateDirectory(Folder);
        string name = Path.GetFileNameWithoutExtension(p.ImageName);
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        string path = Path.Combine(Folder,
            $"{name}_{p.Pid}_{DateTime.Now:yyyyMMdd_HHmmss}{(kind == Kind.Mini ? "_mini" : "")}.dmp");
        uint flags = kind == Kind.Full ? FullFlags : MiniFlags;

        try
        {
            using var file = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            lock (DbgHelpLock)
            {
                if (!TrySnapshotDump(p, file.SafeFileHandle, flags))
                {
                    file.SetLength(0);
                    LiveDump(p, file.SafeFileHandle, flags);
                }
            }
        }
        catch
        {
            try { File.Delete(path); } catch { /* leave it */ }
            throw;
        }
        return path;
    }

    /// <summary>Clones the process and dumps the clone. False if no snapshot could be taken (then nothing was written).</summary>
    static bool TrySnapshotDump(ProcRow p, SafeFileHandle file, uint flags)
    {
        IntPtr h;
        try { h = Native.OpenChecked(p.Key, PROCESS_CREATE_PROCESS | PROCESS_VM_READ | PROCESS_DUP_HANDLE | PROCESS_QUERY_INFORMATION); }
        catch (System.ComponentModel.Win32Exception) { return false; } // e.g. no PROCESS_CREATE_PROCESS right: try the live way
        try
        {
            if (PssCaptureSnapshot(h, PssFlags, CONTEXT_ALL_AMD64, out IntPtr snap) != 0) return false;
            try
            {
                var cb = new MINIDUMP_CALLBACK_INFORMATION
                {
                    CallbackRoutine = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)&SnapshotCallback,
                };
                if (!MiniDumpWriteDump(snap, p.Pid, file, flags, IntPtr.Zero, IntPtr.Zero, &cb))
                    throw Error();
                return true;
            }
            finally { PssFreeSnapshot(GetCurrentProcess(), snap); }
        }
        finally { Native.CloseHandle(h); }
    }

    static void LiveDump(ProcRow p, SafeFileHandle file, uint flags)
    {
        IntPtr h = Native.OpenChecked(p.Key, PROCESS_VM_READ | PROCESS_QUERY_INFORMATION);
        try
        {
            if (!MiniDumpWriteDump(h, p.Pid, file, flags, IntPtr.Zero, IntPtr.Zero, null))
                throw Error();
        }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>Tells dbghelp that the handle it was given is a snapshot, not a process.</summary>
    [UnmanagedCallersOnly]
    static int SnapshotCallback(IntPtr param, IntPtr input, IntPtr output)
    {
        // MINIDUMP_CALLBACK_INPUT is 4-byte packed: ULONG ProcessId; HANDLE ProcessHandle; ULONG CallbackType.
        int type = *(int*)((byte*)input + 4 + IntPtr.Size);
        if (type == IsProcessSnapshotCallback) *(int*)output = S_FALSE; // MINIDUMP_CALLBACK_OUTPUT.Status
        return 1;
    }

    /// <summary>MiniDumpWriteDump reports failures as HRESULTs in the last error.</summary>
    static Exception Error()
    {
        int err = Marshal.GetLastWin32Error();
        int code = (err & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? err & 0xFFFF : err;
        if (code == 112) return new IOException("there isn't enough free disk space for the dump");
        return new System.ComponentModel.Win32Exception(code);
    }
}
