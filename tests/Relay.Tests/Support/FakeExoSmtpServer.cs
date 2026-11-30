using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Relay.Tests.Support;

/// <summary>A message received by <see cref="FakeExoSmtpServer"/>.</summary>
public sealed record FakeReceivedMessage(string AuthUser, string AuthToken, string MailFrom, IReadOnlyList<string> Recipients, string Data);

/// <summary>
/// Minimal SMTP server that behaves like Exchange Online for SMTP AUTH XOAUTH2 (no TLS).
/// Responses can be scripted to simulate authentication failures, throttling and rejections.
/// </summary>
public sealed class FakeExoSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public FakeExoSmtpServer(string expectedToken = "fake-token")
    {
        ExpectedToken = expectedToken;
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string ExpectedToken { get; set; }

    /// <summary>Response for AUTH when the token does not match.</summary>
    public string AuthFailureResponse { get; set; } = "535 5.7.3 Authentication unsuccessful";

    /// <summary>Scripted responses for successive DATA commands (after the dot). Empty = 250.</summary>
    public ConcurrentQueue<string> DataResponses { get; } = new();

    /// <summary>Scripted response for MAIL FROM; null = 250.</summary>
    public string? MailFromResponse { get; set; }

    /// <summary>Recipient address → rejection response.</summary>
    public ConcurrentDictionary<string, string> RecipientRejections { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<FakeReceivedMessage> Received { get; } = new();

    public int AuthAttempts => _authAttempts;

    private int _authAttempts;

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.Latin1);
        var writer = new StreamWriter(stream, Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };

        string authUser = "", authToken = "", mailFrom = "";
        var recipients = new List<string>();
        var authenticated = false;

        await writer.WriteLineAsync("220 fake.outlook.office365.com Microsoft ESMTP MAIL Service ready");
        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null)
            {
                return;
            }

            var upper = line.ToUpperInvariant();
            if (upper.StartsWith("EHLO") || upper.StartsWith("HELO"))
            {
                await writer.WriteLineAsync("250-fake.outlook.office365.com Hello");
                await writer.WriteLineAsync("250-SIZE 37748736");
                await writer.WriteLineAsync("250-AUTH LOGIN XOAUTH2");
                await writer.WriteLineAsync("250 8BITMIME");
            }
            else if (upper.StartsWith("AUTH XOAUTH2"))
            {
                Interlocked.Increment(ref _authAttempts);
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string initial;
                if (parts.Length >= 3)
                {
                    initial = parts[2];
                }
                else
                {
                    await writer.WriteLineAsync("334 ");
                    initial = await reader.ReadLineAsync() ?? "";
                }

                var decoded = Encoding.ASCII.GetString(Convert.FromBase64String(initial));
                // user=<user>^Aauth=Bearer <token>^A^A
                var fields = decoded.Split('\x01', StringSplitOptions.RemoveEmptyEntries);
                authUser = fields.FirstOrDefault(f => f.StartsWith("user="))?[5..] ?? "";
                authToken = fields.FirstOrDefault(f => f.StartsWith("auth=Bearer "))?["auth=Bearer ".Length..] ?? "";
                if (authToken == ExpectedToken)
                {
                    authenticated = true;
                    await writer.WriteLineAsync("235 2.7.0 Authentication successful");
                }
                else
                {
                    await writer.WriteLineAsync(AuthFailureResponse);
                }
            }
            else if (upper.StartsWith("MAIL FROM:"))
            {
                if (!authenticated)
                {
                    await writer.WriteLineAsync("530 5.7.57 Client not authenticated to send mail");
                    continue;
                }

                mailFrom = ExtractAddress(line);
                recipients.Clear();
                await writer.WriteLineAsync(MailFromResponse ?? "250 2.1.0 Sender OK");
            }
            else if (upper.StartsWith("RCPT TO:"))
            {
                var address = ExtractAddress(line);
                if (RecipientRejections.TryGetValue(address, out var rejection))
                {
                    await writer.WriteLineAsync(rejection);
                }
                else
                {
                    recipients.Add(address);
                    await writer.WriteLineAsync("250 2.1.5 Recipient OK");
                }
            }
            else if (upper == "DATA")
            {
                await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");
                var data = new StringBuilder();
                while (true)
                {
                    var dataLine = await reader.ReadLineAsync();
                    if (dataLine is null || dataLine == ".")
                    {
                        break;
                    }

                    data.Append(dataLine.StartsWith("..") ? dataLine[1..] : dataLine).Append("\r\n");
                }

                var response = DataResponses.TryDequeue(out var scripted) ? scripted : "250 2.6.0 Queued mail for delivery";
                if (response.StartsWith('2'))
                {
                    Received.Enqueue(new FakeReceivedMessage(authUser, authToken, mailFrom, recipients.ToList(), data.ToString()));
                }

                await writer.WriteLineAsync(response);
            }
            else if (upper == "RSET" || upper == "NOOP")
            {
                await writer.WriteLineAsync("250 2.0.0 OK");
            }
            else if (upper == "QUIT")
            {
                await writer.WriteLineAsync("221 2.0.0 Service closing transmission channel");
                return;
            }
            else
            {
                await writer.WriteLineAsync("500 5.3.3 Unrecognized command");
            }
        }
    }

    private static string ExtractAddress(string line)
    {
        var start = line.IndexOf('<');
        var end = line.IndexOf('>', start + 1);
        return start >= 0 && end > start ? line[(start + 1)..end] : "";
    }
}
