using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace MC_Modded_ServerManager.Infrastructure.ProcessManagement;

/// <summary>Reads another process's command line and working directory, split into arguments.</summary>
public static class ProcessCommandLine
{
    /// <summary>The executable and its arguments, or null when they can't be read.</summary>
    public static IReadOnlyList<string>? Read(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return ReadWindows(process);
            }

            if (OperatingSystem.IsLinux())
            {
                var raw = File.ReadAllText($"/proc/{process.Id}/cmdline");
                return raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
        }

        return null;
    }

    /// <summary>Joins arguments into one command line that splits back into the same arguments.</summary>
    public static string Join(IEnumerable<string> arguments) => string.Join(' ', arguments.Select(Quote));

    private static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return argument;
        }

        // Windows rules: backslashes before a quote are doubled, the quote itself escaped.
        var result = new System.Text.StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            result.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
            backslashes = 0;
            result.Append(c);
        }

        result.Append('\\', backslashes * 2).Append('"');
        return result.ToString();
    }

    private static IReadOnlyList<string>? ReadWindows(Process process)
    {
        const int processCommandLineInformation = 60;
        var size = 4096;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQueryInformationProcess(process.SafeHandle.DangerousGetHandle(), processCommandLineInformation, buffer, size, out var needed);
                if (status == unchecked((int)0xC0000004) && needed > size) // STATUS_INFO_LENGTH_MISMATCH
                {
                    size = needed;
                    continue;
                }

                if (status != 0)
                {
                    return null;
                }

                // UNICODE_STRING { ushort Length; ushort MaximumLength; IntPtr Buffer; }
                var length = Marshal.ReadInt16(buffer);
                var text = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), length / 2);
                return Split(text);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return null;
    }

    private static IReadOnlyList<string>? Split(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var result = new string[count];
            for (var i = 0; i < count; i++)
            {
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? string.Empty;
            }

            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, IntPtr information, int length, out int returnLength);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
