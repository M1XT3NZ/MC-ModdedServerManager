using Avalonia.Controls;
using MC_Modded_ServerManager.Presentation;
using MC_Modded_ServerManager.Presentation.ViewModels;

namespace MC_Modded_ServerManager.App;

public partial class MainWindow : Window
{
    private TrayIconManager? _tray;

    // Required by the Avalonia XAML loader and previewer.
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
        Icon = AppIcon.Load();
        Opened += async (_, _) =>
        {
            // Created after the window opens, when the application lifetime is fully set up.
            _tray ??= new TrayIconManager(this, () => viewModel.Settings.MinimizeToTray);
            await viewModel.LoadAsync();
            if (StartMinimized && viewModel.Settings.MinimizeToTray)
            {
                _tray.HideToTray();
            }
        };
        Closed += (_, _) => _tray?.Dispose();
    }

    /// <summary>Set when launched from Windows startup; the window opens minimized (or in the tray).</summary>
    public bool StartMinimized { get; set; }
}
