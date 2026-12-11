using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace MC_Modded_ServerManager.Presentation;

/// <summary>
/// Hides the window to the notification area when it is minimized and minimize-to-tray is enabled.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly Window _window;
    private readonly Func<bool> _isEnabled;
    private readonly TrayIcon _trayIcon;

    public TrayIconManager(Window window, Func<bool> isEnabled)
    {
        _window = window;
        _isEnabled = isEnabled;

        var open = new NativeMenuItem("Open");
        open.Click += (_, _) => Restore();
        var exit = new NativeMenuItem("Exit");
        exit.Click += (_, _) =>
            (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

        _trayIcon = new TrayIcon
        {
            Icon = AppIcon.Load(),
            ToolTipText = "Modded Minecraft Server Manager",
            Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), exit } },
            IsVisible = false
        };
        _trayIcon.Clicked += (_, _) => Restore();

        if (Avalonia.Application.Current is { } application)
        {
            TrayIcon.SetIcons(application, new TrayIcons { _trayIcon });
        }

        _window.PropertyChanged += OnWindowPropertyChanged;
    }

    public void HideToTray()
    {
        _trayIcon.IsVisible = true;
        _window.Hide();
    }

    public void Restore()
    {
        _trayIcon.IsVisible = false;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    public void Dispose()
    {
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _trayIcon.IsVisible = false;
        _trayIcon.Dispose();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty &&
            e.GetNewValue<WindowState>() == WindowState.Minimized &&
            _isEnabled())
        {
            HideToTray();
        }
    }
}
