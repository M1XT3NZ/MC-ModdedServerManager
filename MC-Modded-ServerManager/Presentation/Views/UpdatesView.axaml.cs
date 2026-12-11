using Avalonia.Controls;
using Avalonia.Interactivity;
using MC_Modded_ServerManager.Presentation.ViewModels;

namespace MC_Modded_ServerManager.Presentation.Views;

public partial class UpdatesView : UserControl
{
    public UpdatesView()
    {
        InitializeComponent();
    }

    private async void ModpackReferenceBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            await viewModel.EnsureCurseForgeMetadataAsync(CancellationToken.None);
        }
    }
}
