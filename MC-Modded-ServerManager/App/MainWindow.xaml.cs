using System.Windows;
using MC_Modded_ServerManager.Presentation.ViewModels;

namespace MC_Modded_ServerManager.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Loaded += async (_, _) => await viewModel.LoadAsync();
    }
}
