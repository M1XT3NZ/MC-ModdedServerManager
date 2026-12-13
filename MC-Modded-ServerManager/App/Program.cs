using Avalonia;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Infrastructure.Storage;
using MC_Modded_ServerManager.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace MC_Modded_ServerManager.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // After an app update: wait for the old version to close, then remove its exe.
        AppUpdateService.FinishPreviousUpdate(args);
        using var host = AppHost.Build(args);

        // Runs before any service opens the database; the UI is not up yet, so nothing blocks on it.
        var migrationFailures = host.Services.GetRequiredService<AppDataPaths>().MigrateLegacyAppData();
        if (migrationFailures.Count > 0)
        {
            host.Services.GetRequiredService<ILogger<App>>().LogWarning(
                "Legacy data migration did not finish; it will be retried on next start. Failures: {Failures}",
                string.Join(Environment.NewLine, migrationFailures));
        }

        host.StartAsync().GetAwaiter().GetResult();
        App.Services = host.Services;
        App.StartMinimized = args.Contains(IStartupRegistrationService.StartMinimizedArgument, StringComparer.OrdinalIgnoreCase);

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            host.StopAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Log.CloseAndFlush();
        }
    }

    // Also used by the Avalonia previewer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
