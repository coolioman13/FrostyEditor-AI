using Avalonia.Controls;
using Avalonia.Input;
using FrostyEditor.ViewModels;

namespace FrostyEditor.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
    }

    private void OnChangeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.OpenSelectedChange();
        }
    }
}
