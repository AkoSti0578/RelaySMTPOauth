using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Relay.Admin;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Dutch formatting for dates and numbers in bindings.
        var culture = CultureInfo.GetCultureInfo("nl-NL");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Er is een onverwachte fout opgetreden:\n\n{e.Exception.Message}", "Yellow Spring SMTP Relay",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
