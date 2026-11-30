using System.Windows;

namespace Relay.Admin.Dialogs;

public partial class TextReportDialog : Window
{
    public TextReportDialog(string title, string text)
    {
        InitializeComponent();
        Title = title;
        ReportText.Text = text;
    }

    private void OnCopy(object sender, RoutedEventArgs e) => Clipboard.SetText(ReportText.Text);

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
