using Avalonia.Controls;
using Avalonia.Input;
using MC_Modded_ServerManager.Presentation.ViewModels;

namespace MC_Modded_ServerManager.Presentation.Views;

public partial class ModsView : UserControl
{
    public ModsView()
    {
        InitializeComponent();
    }

    private void ModSearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && vm.SearchModsCommand.CanExecute(null))
        {
            vm.SearchModsCommand.Execute(null);
            e.Handled = true;
        }
    }
}
