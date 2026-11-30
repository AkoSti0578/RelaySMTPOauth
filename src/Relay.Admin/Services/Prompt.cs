using System.Windows;

namespace Relay.Admin.Services;

/// <summary>Small helpers around message boxes (Dutch captions).</summary>
public static class Prompt
{
    private const string Caption = "Yellow Spring SMTP Relay";

    public static void Info(string message) =>
        MessageBox.Show(Owner, message, Caption, MessageBoxButton.OK, MessageBoxImage.Information);

    public static void Warning(string message) =>
        MessageBox.Show(Owner, message, Caption, MessageBoxButton.OK, MessageBoxImage.Warning);

    public static void Error(string message) =>
        MessageBox.Show(Owner, message, Caption, MessageBoxButton.OK, MessageBoxImage.Error);

    public static bool Confirm(string message) =>
        MessageBox.Show(Owner, message, Caption, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    /// <summary>Yes / No / Cancel; null = cancel.</summary>
    public static bool? AskYesNoCancel(string message) =>
        MessageBox.Show(Owner, message, Caption, MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };

    public static void Report(string title, string text)
    {
        var dialog = new Relay.Admin.Dialogs.TextReportDialog(title, text) { Owner = Owner };
        dialog.ShowDialog();
    }

    private static Window Owner => Application.Current.MainWindow!;
}
