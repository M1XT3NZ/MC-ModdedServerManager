using System.ComponentModel;
using System.Diagnostics;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Minecraft;

namespace MC_Modded_ServerManager.Infrastructure.Windows;

/// <summary>
/// Opens a server's port in Windows Firewall. Windows Server blocks incoming connections by default,
/// which is the usual reason players can't join.
/// </summary>
public static class WindowsFirewall
{
    public const int DefaultMinecraftPort = 25565;

    public static int GetServerPort(ServerProfile profile)
    {
        var properties = ServerFolderInspector.ReadProperties(ServerFolderInspector.GetServerDirectory(profile));
        return properties.TryGetValue("server-port", out var text) && int.TryParse(text, out var port) && port is > 0 and < 65536
            ? port
            : DefaultMinecraftPort;
    }

    /// <summary>True if this app's rule for the port exists, false if not, null if the firewall can't be queried.</summary>
    public static bool? IsPortAllowed(int port)
    {
        try
        {
            // Reading rules needs no admin rights. Exit code 1 means no matching rule.
            using var process = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{RuleName(port)}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            });
            if (process is null)
            {
                return null;
            }

            process.StandardOutput.ReadToEnd();
            return process.WaitForExit(5000) ? process.ExitCode == 0 : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Adds an inbound TCP rule for the port. Shows the Windows admin prompt.</summary>
    public static async Task<OperationResult> AllowPortAsync(int port)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(
                "netsh",
                $"advfirewall firewall add rule name=\"{RuleName(port)}\" dir=in action=allow protocol=TCP localport={port} " +
                "description=\"Lets Minecraft players connect. Added by the Minecraft server manager.\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (process is null)
            {
                return OperationResult.Fail("Could not run netsh.");
            }

            await process.WaitForExitAsync();
            return process.ExitCode == 0
                ? OperationResult.Ok($"Windows Firewall now allows players on port {port}.")
                : OperationResult.Fail($"netsh could not add the firewall rule (exit code {process.ExitCode}).");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return OperationResult.Fail("The firewall was not changed because the admin prompt was cancelled.");
        }
        catch (Win32Exception ex)
        {
            return OperationResult.Fail($"Could not change the firewall: {ex.Message}", ex);
        }
    }

    private static string RuleName(int port) => $"Minecraft server (TCP {port})";
}
