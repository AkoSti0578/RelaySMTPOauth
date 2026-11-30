using System.Security.Cryptography;
using System.Windows;

namespace Relay.Admin.Dialogs;

public partial class PasswordDialog : Window
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!#%+-=?";

    public PasswordDialog(string username)
    {
        InitializeComponent();
        Intro.Text = $"Stel het wachtwoord in voor relay-account '{username}'.";
        Loaded += (_, _) => First.Focus();
    }

    public string? Password { get; private set; }

    private void OnGenerate(object sender, RoutedEventArgs e)
    {
        var password = new string(Enumerable.Range(0, 20).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray());
        First.Password = password;
        Second.Password = password;
        Generated.Text = password;
        Generated.Visibility = Visibility.Visible;
        Generated.ToolTip = "Noteer dit wachtwoord nu; het kan later niet meer worden opgevraagd.";
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (First.Password.Length < 8)
        {
            ShowError("Het wachtwoord moet minimaal 8 tekens lang zijn.");
            return;
        }

        if (First.Password != Second.Password)
        {
            ShowError("De wachtwoorden komen niet overeen.");
            return;
        }

        Password = First.Password;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        Error.Text = message;
        Error.Visibility = Visibility.Visible;
    }
}
