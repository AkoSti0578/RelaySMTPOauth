using System.Windows.Controls;

namespace Relay.Admin.Views;

public partial class LogsView : UserControl
{
    public LogsView()
    {
        InitializeComponent();
    }

    private void OnContentChanged(object sender, TextChangedEventArgs e) => ContentBox.ScrollToEnd();
}
