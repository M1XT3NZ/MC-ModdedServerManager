using System.IO;
using System.Windows;
using MC_Modded_ServerManager.Application.Services;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Data.Repositories;
using MC_Modded_ServerManager.Infrastructure.Backups;
using MC_Modded_ServerManager.Infrastructure.CurseForge;
using MC_Modded_ServerManager.Infrastructure.Java;
using MC_Modded_ServerManager.Infrastructure.Logging;
using MC_Modded_ServerManager.Infrastructure.ProcessManagement;
using MC_Modded_ServerManager.Infrastructure.Rcon;
using MC_Modded_ServerManager.Infrastructure.Scheduling;
using MC_Modded_ServerManager.Infrastructure.Storage;
using MC_Modded_ServerManager.Presentation.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace MC_Modded_ServerManager.App;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _host = Host.CreateDefaultBuilder(e.Args)
            .UseSerilog((_, logger) =>
            {
                var logDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "ModdedMinecraftServerManager",
                    "logs");
                Directory.CreateDirectory(logDirectory);

                logger
                    .MinimumLevel.Information()
                    .WriteTo.File(
                        Path.Combine(logDirectory, "app-.log"),
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 14,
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

                services.AddSingleton<AppDataPaths>();
                services.AddSingleton<LiteDbContext>();
                services.AddSingleton<IServerProfileRepository, ServerProfileRepository>();
                services.AddSingleton<ISettingsService, SettingsService>();
                services.AddSingleton<ILogService, LogService>();
                services.AddSingleton<IRconService, RconService>();
                services.AddSingleton<IJavaRuntimeService, JavaRuntimeService>();
                services.AddSingleton<IServerProcessService, ServerProcessService>();
                services.AddSingleton<IBackupService, BackupService>();
                services.AddSingleton<ICurseForgeService, CurseForgeService>();
                services.AddSingleton<IModpackUpdateService, ModpackUpdateService>();
                services.AddSingleton<IAdminMessageService, AdminMessageService>();
                services.AddSingleton<IRestartSchedulerService, RestartSchedulerService>();

                services.AddHostedService(provider => (AdminMessageService)provider.GetRequiredService<IAdminMessageService>());
                services.AddHostedService(provider => (RestartSchedulerService)provider.GetRequiredService<IRestartSchedulerService>());

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();

        MainWindow = _host.Services.GetRequiredService<MainWindow>();
        MainWindow.Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            await _host.StopAsync(TimeSpan.FromSeconds(10));
            _host.Dispose();
        }

        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
