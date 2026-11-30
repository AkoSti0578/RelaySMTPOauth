using System.Windows;
using System.Windows.Controls;
using Relay.Admin.ViewModels;

namespace Relay.Admin.Views;

public partial class ListenersView : UserControl
{
    private bool _suppress;

    public ListenersView()
    {
        InitializeComponent();
        PfxPasswordBox.DataContextChanged += (_, _) =>
        {
            // A PasswordBox cannot be bound; clear it when another listener is selected.
            _suppress = true;
            PfxPasswordBox.Clear();
            _suppress = false;
        };
    }

    private void OnPfxPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppress && PfxPasswordBox.DataContext is ListenerItemViewModel listener)
        {
            listener.NewPfxPassword = PfxPasswordBox.Password;
        }
    }
}
