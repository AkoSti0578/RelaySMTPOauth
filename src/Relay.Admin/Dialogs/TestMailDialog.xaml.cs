using System.Windows;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Relay.Admin.ViewModels;
using Relay.Core.Configuration;
using Relay.Core.Ipc;
using Relay.Core.Queue;

namespace Relay.Admin.Dialogs;

/// <summary>Sends a test message through a relay listener and follows it through the queue.</summary>
public partial class TestMailDialog : Window
{
    private readonly MainViewModel _main;
    private bool _closed;

    public TestMailDialog(MainViewModel main)
    {
        InitializeComponent();
        _main = main;
        Closed += (_, _) => _closed = true;

        // The service runs the saved configuration, so offer the saved listeners.
        RelayConfig saved;
        try
        {
            saved = main.Store.Load();
        }
        catch
        {
            saved = main.BuildConfig(protectNewSecrets: false);
        }

        var listeners = saved.Listeners.Where(l => l.Enabled)
            .Select(l => new ListenerChoice(l, $"{l.Name} — {l.BindAddress}:{l.Port} ({Relay.Admin.Infrastructure.Labels.For(l.TlsMode)})"))
            .ToList();
        ListenerBox.ItemsSource = listeners;
        ListenerBox.SelectedIndex = listeners.Count > 0 ? 0 : -1;
        FromBox.Text = saved.OutboundProfiles.FirstOrDefault()?.SendingMailbox ?? "";
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        if (ListenerBox.SelectedItem is not ListenerChoice choice)
        {
            ResultText.Text = "Er is geen actieve listener.";
            return;
        }

        if (!MailboxAddress.TryParse(FromBox.Text.Trim(), out var from) || !MailboxAddress.TryParse(ToBox.Text.Trim(), out var to))
        {
            ResultText.Text = "Vul een geldig afzender- en ontvangeradres in.";
            return;
        }

        SendButton.IsEnabled = false;
        try
        {
            var message = new MimeMessage();
            message.From.Add(from);
            message.To.Add(to);
            message.Subject = SubjectBox.Text;
            message.Body = new TextPart("plain")
            {
                Text = $"Dit is een testbericht van Yellow Spring SMTP Relay op {Environment.MachineName}, verstuurd op {DateTime.Now:dd-MM-yyyy HH:mm:ss} " +
                       $"via listener '{choice.Listener.Name}'.",
            };

            ResultText.Text = "Verbinden met de listener…";
            await SendToListenerAsync(choice.Listener, message);
            ResultText.Text = "Aangenomen door de relay; wachten op aflevering bij Exchange Online…";
            await FollowAsync("<" + message.MessageId + ">");
        }
        catch (Exception ex)
        {
            ResultText.Text = "Versturen naar de listener mislukt: " + ex.Message;
        }
        finally
        {
            SendButton.IsEnabled = true;
        }
    }

    private async Task SendToListenerAsync(ListenerConfig listener, MimeMessage message)
    {
        var host = listener.BindAddress switch
        {
            "0.0.0.0" => "127.0.0.1",
            "::" => "::1",
            var address => address,
        };
        var security = listener.TlsMode switch
        {
            TlsMode.ImplicitTls => SecureSocketOptions.SslOnConnect,
            TlsMode.StartTlsRequired => SecureSocketOptions.StartTls,
            TlsMode.StartTlsOptional => SecureSocketOptions.StartTlsWhenAvailable,
            _ => SecureSocketOptions.None,
        };

        using var client = new SmtpClient { Timeout = 30_000 };
        // Local test against our own listener: the certificate name will usually not match "127.0.0.1".
        client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        await client.ConnectAsync(host, listener.Port, security);
        if (!string.IsNullOrWhiteSpace(UserBox.Text))
        {
            await client.AuthenticateAsync(UserBox.Text.Trim(), PasswordBox.Password);
        }

        await client.SendAsync(message);
        await client.DisconnectAsync(true);
    }

    private async Task FollowAsync(string messageId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!_closed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(2000);
            var response = await _main.Pipe.SendAsync(AdminCommands.FindMessage, new FindMessageRequest { MessageIdHeader = messageId },
                TimeSpan.FromSeconds(5));
            if (!response.Success)
            {
                ResultText.Text = "Status kon niet worden opgevraagd: " + response.Error;
                return;
            }

            var entry = PipeFraming.FromElement<JournalEntry>(response.Payload);
            if (entry is null)
            {
                continue;
            }

            var label = Relay.Admin.Infrastructure.Labels.For(entry.Status);
            ResultText.Text = $"{label} (profiel: {entry.Profile ?? "-"}, pogingen: {entry.Attempts}) {entry.ResponseCode} {entry.Detail}".Trim();
            if (entry.Status is JournalStatus.Delivered or JournalStatus.PartiallyDelivered or JournalStatus.Failed or JournalStatus.Rejected)
            {
                return;
            }
        }

        if (!_closed)
        {
            ResultText.Text += "\nNog niet afgeleverd binnen 2 minuten; volg het bericht op het tabblad Status of Queue.";
        }
    }

    private sealed record ListenerChoice(ListenerConfig Listener, string Label);
}
