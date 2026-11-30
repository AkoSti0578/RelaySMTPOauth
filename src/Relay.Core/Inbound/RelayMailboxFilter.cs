using Relay.Core.Configuration;
using Relay.Core.Policy;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Storage;

namespace Relay.Core.Inbound;

/// <summary>
/// MAIL FROM checks: STARTTLS requirement, who is relaying (account or IP rule), size and allowed senders.
/// </summary>
internal sealed class RelayMailboxFilter : IMailboxFilter
{
    private readonly InboundServices _services;
    private readonly ListenerConfig _listener;

    public RelayMailboxFilter(InboundServices services, ListenerConfig listener)
    {
        _services = services;
        _listener = listener;
    }

    public Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox from, int size, CancellationToken cancellationToken)
    {
        var config = _services.Config.Current;
        var address = SessionHelpers.ToAddress(from);

        void Fail(int code, string text, bool quit = false)
        {
            SessionHelpers.RecordRejection(_services, context, _listener.Name, address, Array.Empty<string>(), code, text);
            throw SessionHelpers.Reject(code, text, quit);
        }

        if (_listener.TlsMode == TlsMode.StartTlsRequired && !context.Pipe.IsSecure)
        {
            Fail(530, "5.7.0 Must issue a STARTTLS command first");
        }

        RelayIdentity? identity = null;
        if (context.Authentication.IsAuthenticated)
        {
            // Re-resolve so that a disabled or changed account takes effect immediately.
            var account = IdentityResolver.FindAccount(config, context.Authentication.User);
            if (account is null)
            {
                Fail(535, "5.7.8 Account is disabled", quit: true);
            }

            identity = RelayIdentity.FromAccount(account!);
        }
        else
        {
            var rule = IdentityResolver.FindIpRule(config, SessionHelpers.RemoteAddress(context));
            if (rule is not null)
            {
                identity = RelayIdentity.FromRule(rule);
            }
        }

        if (identity is null)
        {
            Fail(530, "5.7.0 Authentication required");
        }

        context.Properties[SessionHelpers.IdentityKey] = identity!;

        if (size > 0 && size > config.Protection.MaxMessageSizeBytes)
        {
            Fail(552, "5.3.4 Message size exceeds fixed maximum message size");
        }

        if (!SenderPatterns.IsAllowed(address, identity!.AllowedSenders))
        {
            Fail(550, $"5.7.1 Sender address <{address}> is not allowed for this user or IP address");
        }

        return Task.FromResult(true);
    }

    public Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken) =>
        Task.FromResult(true);
}
