using System.IO;
using MC_Modded_ServerManager.Application.Services;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Data.Repositories;
using MC_Modded_ServerManager.Infrastructure.Backups;
using MC_Modded_ServerManager.Infrastructure.CurseForge;
using MC_Modded_ServerManager.Infrastructure.Java;
using MC_Modded_ServerManager.Infrastructure.Logging;
using MC_Modded_ServerManager.Infrastructure.Minecraft;
using MC_Modded_ServerManager.Infrastructure.ProcessManagement;
using MC_Modded_ServerManager.Infrastructure.Rcon;
using MC_Modded_ServerManager.Infrastructure.Scheduling;
using MC_Modded_ServerManager.Infrastructure.Storage;
using MC_Modded_ServerManager.Infrastructure.Updates;
using MC_Modded_ServerManager.Infrastructure.Windows;
using MC_Modded_ServerManager.Presentation.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace MC_Modded_ServerManager.App;

/// <summary>Builds the generic host with logging and all application services.</summary>
public static class AppHost
{
    public static IHost Build(string[] args)
    {
        return Host.CreateDefaultBuilder(args)
            .UseSerilog((_, logger) =>
            {
                var logDirectory = Path.Combine(AppDataPaths.DefaultRoot, "logs");
                Directory.CreateDirectory(logDirectory);

                logger
                    .MinimumLevel.Information()
                    .WriteTo.File(
                        Path.Combine(logDirectory, "app-.log"),
                        rollingInterval: RollingInterval.Day,
                        // Old files are removed by the "Keep logs for" setting once settings are loaded.
                        retainedFileCountLimit: null,
                        shared: true);
            })
            .ConfigureServices((_, services) =>
            {
                services.AddHttpClient(CurseForgeService.HttpClientName, client =>
                {
                    client.BaseAddress = new Uri("https://api.curseforge.com");
                    client.Timeout = TimeSpan.FromMinutes(10);
                });

                services.AddHttpClient(JavaRuntimeService.HttpClientName, client =>
                {
                    client.Timeout = TimeSpan.FromMinutes(20);
                });

                services.AddHttpClient(ModLoaderInstallerService.HttpClientName, client =>
                {
                    client.Timeout = TimeSpan.FromMinutes(10);
                });

                services.AddSingleton<AppDataPaths>();
                services.AddSingleton<LiteDbContext>();
                services.AddSingleton<IServerProfileRepository, ServerProfileRepository>();
                services.AddSingleton<ISettingsService, SettingsService>();
                services.AddSingleton<ILogService, LogService>();
                services.AddSingleton<IRconService, RconService>();
                services.AddSingleton<IJavaRuntimeService, JavaRuntimeService>();
                services.AddSingleton<IModLoaderInstallerService, ModLoaderInstallerService>();
                services.AddSingleton<IStartupRegistrationService, StartupRegistrationService>();
                services.AddSingleton<RunningServerStore>();
                services.AddHttpClient(AppUpdateService.HttpClientName, AppUpdateService.ConfigureClient);
                services.AddSingleton<AppUpdateService>();
                services.AddSingleton<IServerProcessService, ServerProcessService>();
                services.AddHttpClient(DiscordNotificationService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
                services.AddSingleton<DiscordNotificationService>();
                services.AddSingleton<INotificationService>(provider => provider.GetRequiredService<DiscordNotificationService>());
                services.AddSingleton<IBackupService, BackupService>();
                services.AddSingleton<ICurseForgeService, CurseForgeService>();
                services.AddSingleton<IExtraModService, ExtraModService>();
                services.AddSingleton<IModpackUpdateService, ModpackUpdateService>();
                services.AddSingleton<IAdminMessageService, AdminMessageService>();
                services.AddSingleton<IRestartSchedulerService, RestartSchedulerService>();

                services.AddHostedService(provider => (AdminMessageService)provider.GetRequiredService<IAdminMessageService>());
                services.AddHostedService(provider => provider.GetRequiredService<DiscordNotificationService>());
                services.AddHostedService(provider => (RestartSchedulerService)provider.GetRequiredService<IRestartSchedulerService>());
                services.AddHostedService<ModpackUpdateCheckService>();

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();
    }
}
