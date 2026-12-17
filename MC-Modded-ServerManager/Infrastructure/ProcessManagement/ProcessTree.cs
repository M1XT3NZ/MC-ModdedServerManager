using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MC_Modded_ServerManager.Infrastructure.ProcessManagement;

/// <summary>
/// Finds the Java process under a start script (run.bat, startserver.bat, ...) and pauses/resumes the script.
/// Many modpack scripts loop and start Java again whenever it exits, which would undo a normal "stop".
/// </summary>
public static class ProcessTree
{
    private static readonly string[] JavaNames = ["java.exe", "javaw.exe"];

    /// <summary>True when the process is a wrapper (cmd, powershell, ...) rather than Java itself.</summary>
    public static bool IsScriptWrapper(Process process)
    {
        try
        {
            return !JavaNames.Contains(process.ProcessName + ".exe", StringComparer.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The Java processes started (directly or indirectly) by <paramref name="root"/>.</summary>
    public static IReadOnlyList<Process> FindJavaDescendants(Process root)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<Process>();
        }

        DateTime rootStart;
        try
        {
            rootStart = root.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return Array.Empty<Process>();
        }

        var entries = Snapshot();
        var descendants = new HashSet<int> { root.Id };
        // Parents always come before children in a tree walk; repeat until nothing new is found.
        bool added;
        do
        {
            added = false;
            foreach (var (pid, parent, _) in entries)
            {
                if (descendants.Contains(parent) && descendants.Add(pid))
                {
                    added = true;
                }
            }
        }
        while (added);

        var result = new List<Process>();
        foreach (var (pid, _, name) in entries)
        {
            if (pid == root.Id || !descendants.Contains(pid) || !JavaNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var process = Process.GetProcessById(pid);
                // A child can't be older than its parent; an older one only reuses a stale parent ID.
                if (process.StartTime >= rootStart)
                {
                    result.Add(process);
                }
                else
                {
                    process.Dispose();
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // Exited meanwhile.
            }
        }

        return result;
    }

    /// <summary>
    /// The Java process that runs the server: of the Java processes under <paramref name="root"/>, one that started no
    /// Java of its own (ServerStarter is a Java program that starts the server's Java), the newest if there are several.
    /// </summary>
    public static Process? FindServerJava(Process root)
    {
        var java = FindJavaDescendants(root);
        if (java.Count <= 1)
        {
            return java.FirstOrDefault();
        }

        var parents = Snapshot().ToDictionary(entry => entry.Pid, entry => entry.Parent);

        bool HasJavaAncestor(int pid, int ancestor)
        {
            for (var current = pid; parents.TryGetValue(current, out var parent) && parent != current && parent != root.Id; current = parent)
            {
                if (parent == ancestor)
                {
                    return true;
                }
            }

            return false;
        }

        var leaves = java.Where(candidate => !java.Any(other => other.Id != candidate.Id && HasJavaAncestor(other.Id, candidate.Id)))
            .OrderByDescending(process =>
            {
                try { return process.StartTime; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return DateTime.MinValue; }
            })
            .ToList();
        var chosen = leaves.FirstOrDefault();
        foreach (var other in java.Where(process => process != chosen))
        {
            other.Dispose();
        }


        return chosen;
    }

    /// <summary>Freezes the script so it can't start Java again while the server shuts down.</summary>
    public static bool Suspend(Process process) => OperatingSystem.IsWindows() && TryCall(NtSuspendProcess, process);

    public static bool Resume(Process process) => OperatingSystem.IsWindows() && TryCall(NtResumeProcess, process);

    private static bool TryCall(Func<IntPtr, int> call, Process process)
    {
        try
        {
            return !process.HasExited && call(process.Handle) == 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static List<(int Pid, int Parent, string Name)> Snapshot()
    {
        var list = new List<(int, int, string)>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return list;
        }

        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry))
            {
                return list;
            }

            do
            {
                list.Add(((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return list;
    }

    private const uint SnapProcess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);
}
