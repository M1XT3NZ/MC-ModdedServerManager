using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;

namespace MC_Modded_ServerManager.App;

public partial class App : Avalonia.Application
{
    /// <summary>Set by <see cref="Program"/> before Avalonia starts; null in the previewer.</summary>
    public static IServiceProvider? Services { get; set; }

    /// <summary>True when launched from Windows startup with --minimized.</summary>
    public static bool StartMinimized { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Services is not null)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var window = Services.GetRequiredService<MainWindow>();
            if (StartMinimized)
            {
                window.StartMinimized = true;
                window.WindowState = WindowState.Minimized;
            }

            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
