using MC_Modded_ServerManager.Presentation.Dialogs;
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
        Closing += async (_, e) =>
        {
            // Only the window's own close button; app updates and tray Exit close without asking.
            if (_closeConfirmed || e.CloseReason != WindowCloseReason.WindowClosing)
            {
                return;
            }

            e.Cancel = true;
            var unsaved = await viewModel.GetUnsavedProfilesAsync();
            if (unsaved.Count > 0)
            {
                var names = string.Join(", ", unsaved.Select(profile => profile.ServerName));
                var save = await DialogService.ShowAsync<bool>(new MessageDialogWindow(
                    "Unsaved changes",
                    $"Settings of {names} were changed but not saved. Save them before closing?",
                    "Save and close", "Close without saving", false, null, null));
                if (save)
                {
                    var problems = await viewModel.SaveProfilesAsync(unsaved);
                    if (problems.Count > 0)
                    {
                        await DialogService.InfoAsync("Not saved", string.Join(Environment.NewLine, problems) +
                                                                   Environment.NewLine + Environment.NewLine + "Fix these and close again.");
                        return;
                    }
                }
            }

            _closeConfirmed = true;
            Close();
        };
    }

    private bool _closeConfirmed;

    // Clicking a page or server in the sidebar leaves the "Add a server" page, even if it was already selected.
    private void Sidebar_Tapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.IsAddingServer = false;
        }
    }

    /// <summary>Set when launched from Windows startup; the window opens minimized (or in the tray).</summary>
    public bool StartMinimized { get; set; }
}
