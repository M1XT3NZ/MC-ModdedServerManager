using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Threading;
using MC_Modded_ServerManager.Presentation.ViewModels;

namespace MC_Modded_ServerManager.Presentation.Views;

public partial class DashboardView : UserControl
{
    private MainViewModel? _viewModel;

    public DashboardView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachConsoleAutoScroll();
    }

    /// <summary>Keeps the console scrolled to the newest line, like a terminal.</summary>
    private void AttachConsoleAutoScroll()
    {
        if (_viewModel is not null)
        {
            _viewModel.Logs.CollectionChanged -= OnLogsChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.Logs.CollectionChanged += OnLogsChanged;
        }
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _viewModel is null || _viewModel.Logs.Count == 0)
        {
            return;
        }

        var last = _viewModel.Logs[^1];
        Dispatcher.UIThread.Post(() => ConsoleList.ScrollIntoView(last), DispatcherPriority.Background);
    }
}
