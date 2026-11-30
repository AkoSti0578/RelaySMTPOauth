using Microsoft.Extensions.Logging;
using Relay.Core.Configuration;
using Relay.Core.Policy;
using Relay.Core.Security;
using SmtpServer;
using SmtpServer.Authentication;

namespace Relay.Core.Inbound;

/// <summary>Verifies AUTH LOGIN / AUTH PLAIN against the relay accounts and applies the per-IP lockout.</summary>
internal sealed class RelayUserAuthenticator : IUserAuthenticator
{
    private readonly InboundServices _services;
    private readonly ListenerConfig _listener;
    private readonly ILogger _logger;

    public RelayUserAuthenticator(InboundServices services, ListenerConfig listener)
    {
        _services = services;
        _listener = listener;
        _logger = services.LoggerFactory.CreateLogger<RelayUserAuthenticator>();
    }

    public Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
    {
        var config = _services.Config.Current;
        var protection = config.Protection;
        var ip = SessionHelpers.RemoteAddress(context);

        if (_services.Lockout.IsBlocked(ip, out _))
        {
            throw SessionHelpers.Reject(421, "4.7.0 Too many failed authentication attempts, try again later", quit: true);
        }

        if (!context.Pipe.IsSecure && !_listener.AllowAuthWithoutTls)
        {
            throw SessionHelpers.Reject(538, "5.7.11 Encryption required for requested authentication mechanism");
        }

        var account = IdentityResolver.FindAccount(config, user);
        bool valid;
        if (account is null)
        {
            PasswordHasher.VerifyDummy(password);
            valid = false;
        }
        else
        {
            valid = PasswordHasher.Verify(password, account.PasswordHash);
        }

        if (!valid)
        {
            var blocked = _services.Lockout.RegisterFailure(ip, protection.AuthFailureLimit,
                TimeSpan.FromMinutes(protection.AuthFailureWindowMinutes), TimeSpan.FromMinutes(protection.LockoutMinutes));
            _logger.LogWarning("AUTH mislukt voor gebruiker {User} vanaf {SourceIp} op listener {Listener}", user, ip, _listener.Name);
            if (blocked)
            {
                _logger.LogWarning("IP-adres {SourceIp} geblokkeerd voor {Minutes} minuten na {Limit} mislukte AUTH-pogingen",
                    ip, protection.LockoutMinutes, protection.AuthFailureLimit);
                throw SessionHelpers.Reject(421, "4.7.0 Too many failed authentication attempts, try again later", quit: true);
            }

            return Task.FromResult(false);
        }

        _services.Lockout.RegisterSuccess(ip);
        context.Properties[SessionHelpers.IdentityKey] = RelayIdentity.FromAccount(account!);
        _logger.LogDebug("AUTH geslaagd voor {User} vanaf {SourceIp}", account!.Username, ip);
        return Task.FromResult(true);
    }
}
