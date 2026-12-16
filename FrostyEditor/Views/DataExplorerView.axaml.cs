using Avalonia.Controls;
using Avalonia.Input;
using FrostyEditor.ViewModels;

namespace FrostyEditor.Views;

public partial class DataExplorerView : UserControl
{
    public DataExplorerView()
    {
        InitializeComponent();
    }

    private void OnAssetsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is DataExplorerViewModel vm)
        {
            vm.OpenAsset();
        }
    }
}
