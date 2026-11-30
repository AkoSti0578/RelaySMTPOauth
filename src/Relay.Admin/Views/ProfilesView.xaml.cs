using System.Windows;
using System.Windows.Controls;
using Relay.Admin.ViewModels;

namespace Relay.Admin.Views;

public partial class ProfilesView : UserControl
{
    private bool _suppress;

    public ProfilesView()
    {
        InitializeComponent();
        SecretBox.DataContextChanged += (_, _) =>
        {
            _suppress = true;
            SecretBox.Clear();
            _suppress = false;
        };
    }

    private void OnSecretChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppress && SecretBox.DataContext is ProfileItemViewModel profile)
        {
            profile.NewClientSecret = SecretBox.Password;
        }
    }
}
