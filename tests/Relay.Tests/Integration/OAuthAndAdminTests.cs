using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Relay.Core.Ipc;
using Relay.Core.Outbound;
using Relay.Core.Queue;
using Relay.Tests.Support;

namespace Relay.Tests.Integration;

public class OAuthAndAdminTests
{
    private static string Jwt(string payloadJson)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{\"alg\":\"none\"}")}.{B64(payloadJson)}.sig";
    }

    [Fact]
    public async Task Test_oauth_succeeds_with_role_and_valid_login()
    {
        var token = Jwt("{\"aud\":\"https://outlook.office365.com\",\"roles\":[\"SMTP.SendAsApp\"]}");
        await using var host = await RelayTestHost.StartAsync(exo: new FakeExoSmtpServer(token));
        host.Tokens.TokenFor = _ => token;

        var result = await host.Engine.OAuthTester.TestAsync(host.Profile, CancellationToken.None);

        Assert.True(result.Success, result.Summary);
        Assert.Equal(new[] { "Instellingen", "Client secret", "Token ophalen", "Token-rechten", "SMTP-login" }, result.Steps.Select(s => s.Name));
        Assert.Empty(host.Exo.Received);
    }

    [Fact]
    public async Task Test_oauth_reports_missing_sendasapp_role()
    {
        await using var host = await RelayTestHost.StartAsync();
        host.Tokens.TokenFor = _ => Jwt("{\"roles\":[\"Mail.Send\"]}");

        var result = await host.Engine.OAuthTester.TestAsync(host.Profile, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Token-rechten", result.Steps.Last().Name);
        Assert.Contains("SMTP.SendAsApp", result.Summary);
        Assert.Contains("admin consent", result.Summary);
    }

    [Fact]
    public async Task Test_oauth_explains_rejected_login()
    {
        var exo = new FakeExoSmtpServer("other-token")
        {
            AuthFailureResponse = "535 5.7.139 Authentication unsuccessful, SmtpClientAuthentication is disabled for the Mailbox.",
        };
        await using var host = await RelayTestHost.StartAsync(exo: exo);
        host.Tokens.TokenFor = _ => Jwt("{\"roles\":[\"SMTP.SendAsApp\"]}");

        var result = await host.Engine.OAuthTester.TestAsync(host.Profile, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("SMTP-login", result.Steps.Last().Name);
        Assert.Contains("5.7.139", result.Summary);
        Assert.Contains("Set-CASMailbox", result.Summary);
    }

    [Fact]
    public async Task Test_oauth_reports_token_failure()
    {
        await using var host = await RelayTestHost.StartAsync();
        var failing = new ThrowingTokenProvider();
        var tester = new OAuthTester(failing, host.Engine.Sender);

        var result = await tester.TestAsync(host.Profile, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Token ophalen", result.Steps.Last().Name);
        Assert.Contains("AADSTS7000215", result.Summary);
    }

    [Fact]
    public async Task Test_oauth_validates_settings_first()
    {
        await using var host = await RelayTestHost.StartAsync();
        var profile = host.Profile;
        profile.ClientId = "geen-guid";

        var result = await host.Engine.OAuthTester.TestAsync(profile, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Single(result.Steps);
        Assert.Contains("Client ID", result.Summary);
    }

    [Fact]
    public async Task Admin_pipe_status_queue_and_retry()
    {
        var exo = new FakeExoSmtpServer();
        exo.DataResponses.Enqueue("550 5.7.520 Message blocked");
        await using var host = await RelayTestHost.StartAsync(exo: exo);
        var pipeName = "akorelay-test-" + Guid.NewGuid().ToString("N")[..8];
        using var cts = new CancellationTokenSource();
        var server = new AdminPipeServer(new AdminRequestHandler(host.Engine, null), NullLogger<AdminPipeServer>.Instance, pipeName);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));
        var client = new AdminPipeClient(pipeName);

        try
        {
            var message = RelayTestHost.CreateMessage();
            await host.SendAsync(message);
            await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.CountFailed == 1);

            var status = await client.SendAsync<ServiceStatus>(AdminCommands.GetStatus);
            Assert.NotNull(status);
            Assert.Equal(1, status!.FailedCount);
            Assert.Single(status.Listeners);
            Assert.Equal("Primair", status.Profiles.Single().ProfileName);

            var recent = await client.SendAsync<List<JournalEntry>>(AdminCommands.GetRecentMessages, new CountRequest { Count = 10 });
            Assert.Equal(JournalStatus.Failed, recent![0].Status);

            var found = await client.SendAsync<JournalEntry>(AdminCommands.FindMessage, new FindMessageRequest { MessageIdHeader = "<" + message.MessageId + ">" });
            Assert.NotNull(found);

            var failed = await client.SendAsync<List<QueuedMessage>>(AdminCommands.GetQueue, new QueueRequest { State = "Failed" });
            var id = Assert.Single(failed!).Id;

            Assert.Equal(1, await client.SendAsync<int>(AdminCommands.RetryMessages, new IdListRequest { Ids = { id } }));
            await RelayTestHost.WaitUntilAsync(() => exo.Received.Count == 1);

            var unknown = await client.SendAsync("bestaat-niet");
            Assert.False(unknown.Success);
            Assert.Contains("Onbekende opdracht", unknown.Error);
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    [Fact]
    public async Task Admin_client_reports_unreachable_service()
    {
        var client = new AdminPipeClient("akorelay-missing-" + Guid.NewGuid().ToString("N")[..8]);
        var response = await client.SendAsync(AdminCommands.Ping, timeout: TimeSpan.FromMilliseconds(300));
        Assert.False(response.Success);
        Assert.NotNull(response.Error);
    }

    private sealed class ThrowingTokenProvider : ITokenProvider
    {
        public Task<string> GetAccessTokenAsync(Relay.Core.Configuration.OutboundProfileConfig profile, CancellationToken cancellationToken) =>
            throw new TokenAcquisitionException("Token ophalen mislukt: Ongeldig client secret (AADSTS7000215)");
    }
}
