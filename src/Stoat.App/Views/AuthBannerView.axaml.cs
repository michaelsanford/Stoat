using Avalonia.Controls;
using Avalonia.Input;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class AuthBannerView : UserControl
{
    public AuthBannerView()
    {
        InitializeComponent();
        BannerPasswordBox.KeyDown += OnPasswordKeyDown;
    }

    private void OnPasswordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is AuthStatusViewModel vm && vm.SubmitPasswordCommand.CanExecute(null))
        {
            vm.SubmitPasswordCommand.Execute(null);
            e.Handled = true;
        }
    }
}
