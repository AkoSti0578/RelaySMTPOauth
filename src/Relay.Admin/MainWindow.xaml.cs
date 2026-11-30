using System.ComponentModel;
using System.Windows;
using Relay.Admin.ViewModels;

namespace Relay.Admin;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => _viewModel.Initialize();

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed)
        {
            return;
        }

        // Ask asynchronously (saving may talk to the service), then close again.
        e.Cancel = true;
        if (await _viewModel.ConfirmDiscardOrSaveAsync())
        {
            _closeConfirmed = true;
            await Dispatcher.InvokeAsync(Close);
        }
    }
}
