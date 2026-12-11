using MC_Modded_ServerManager.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace MC_Modded_ServerManager.Infrastructure.Windows;

public sealed class StartupRegistrationService : IStartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ModdedMinecraftServerManager";
    private readonly ILogger<StartupRegistrationService> _logger;

    public StartupRegistrationService(ILogger<StartupRegistrationService> logger)
    {
        _logger = logger;
    }

    public bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) is string;
    }

    public void Apply(bool startWithWindows)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (startWithWindows)
            {
                _logger.LogInformation("Start with Windows is only supported on Windows; ignoring.");
            }

            return;
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (!startWithWindows)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }

            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
            {
                _logger.LogWarning("Cannot register for Windows startup: the executable path is unknown.");
                return;
            }

            // Rewritten on every apply so the entry follows the app if it is moved or updated.
            key.SetValue(ValueName, $"\"{executable}\" {IStartupRegistrationService.StartMinimizedArgument}");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            _logger.LogWarning(ex, "Failed to update the Windows startup registration");
        }
    }
}
