using Avalonia.VisualTree;
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
        // Tunnel so Enter/Up/Down are seen before the TextBox handles them.
        CommandBox.AddHandler(KeyDownEvent, CommandBox_KeyDown, RoutingStrategies.Tunnel);
        BroadcastBox.AddHandler(KeyDownEvent, BroadcastBox_KeyDown, RoutingStrategies.Tunnel);
    }

    private void CommandBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                _viewModel.SendConsoleCommandCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up when _viewModel.PreviousCommand() is { } previous:
                _viewModel.ConsoleCommandText = previous;
                CommandBox.CaretIndex = previous.Length;
                e.Handled = true;
                break;
            case Key.Down:
                var next = _viewModel.NextCommand();
                _viewModel.ConsoleCommandText = next;
                CommandBox.CaretIndex = next.Length;
                e.Handled = true;
                break;
        }
    }

    private void BroadcastBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel is not null)
        {
            _viewModel.SendBroadcastCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Keeps the console scrolled to the newest line, like a terminal.</summary>
    private void AttachConsoleAutoScroll()
    {
        if (_viewModel is not null)
        {
            _viewModel.ConsoleLines.CollectionChanged -= OnLogsChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.ConsoleLines.CollectionChanged += OnLogsChanged;
        }
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _viewModel is null || _viewModel.ConsoleLines.Count == 0)
        {
            return;
        }

        // Don't pull the view down while someone has scrolled up to read; the layout has not grown yet,
        // so this measures where they were before the new line.
        if (ConsoleList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroller &&
            scroller.Offset.Y + scroller.Viewport.Height < scroller.Extent.Height - 40)
        {
            return;
        }

        var last = _viewModel.ConsoleLines[^1];
        Dispatcher.UIThread.Post(() => ConsoleList.ScrollIntoView(last), DispatcherPriority.Background);
    }
}
