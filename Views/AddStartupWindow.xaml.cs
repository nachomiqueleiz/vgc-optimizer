using System.Windows;
using WinForge.Core.Platform;
using WinForge.ViewModels;

namespace WinForge.Views;

public partial class AddStartupWindow : Window
{
    public AddStartupWindow(AddStartupViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        viewModel.CloseRequested += accepted => DialogResult = accepted;
        Loaded += async (_, _) => await viewModel.LoadAsync();
    }
}
