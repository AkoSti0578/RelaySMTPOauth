using Relay.Core.Configuration;

namespace Relay.Core.Outbound;

public interface ITokenProvider
{
    /// <summary>Returns a valid access token for SMTP XOAUTH2 for the given profile.</summary>
    Task<string> GetAccessTokenAsync(OutboundProfileConfig profile, CancellationToken cancellationToken);
}

/// <summary>Raised when no token could be obtained from Entra ID.</summary>
public sealed class TokenAcquisitionException : Exception
{
    public TokenAcquisitionException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
