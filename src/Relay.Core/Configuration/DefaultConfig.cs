namespace Relay.Core.Configuration;

public static class DefaultConfig
{
    /// <summary>
    /// Initial configuration: port 25 (plain, IP allowlist) enabled and port 587 (STARTTLS + AUTH)
    /// prepared but disabled until a certificate has been selected.
    /// </summary>
    public static RelayConfig Create()
    {
        return new RelayConfig
        {
            Listeners =
            {
                new ListenerConfig
                {
                    Name = "SMTP (poort 25)",
                    Port = 25,
                    TlsMode = TlsMode.None,
                    Enabled = true,
                },
                new ListenerConfig
                {
                    Name = "Submission (poort 587)",
                    Port = 587,
                    TlsMode = TlsMode.StartTlsRequired,
                    CertificateSource = CertificateSource.Store,
                    Enabled = false,
                },
            },
        };
    }
}
