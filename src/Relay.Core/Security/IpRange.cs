using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace Relay.Core.Security;

/// <summary>A single IP address or CIDR range (IPv4 or IPv6).</summary>
public readonly struct IpRange
{
    private readonly IPNetwork _network;

    private IpRange(IPNetwork network)
    {
        _network = network;
    }

    public int PrefixLength => _network.PrefixLength;

    public override string ToString() => _network.ToString();

    /// <summary>Parses "192.168.1.10", "192.168.1.0/24", "2001:db8::/32" etc.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out IpRange? range)
    {
        range = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        text = text.Trim();
        if (!text.Contains('/'))
        {
            if (!IPAddress.TryParse(text, out var address))
            {
                return false;
            }

            address = Normalize(address);
            var bits = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
            range = new IpRange(new IPNetwork(address, bits));
            return true;
        }

        var slash = text.IndexOf('/');
        if (!IPAddress.TryParse(text[..slash], out var baseAddress)
            || !int.TryParse(text[(slash + 1)..], out var prefix))
        {
            return false;
        }

        baseAddress = Normalize(baseAddress);
        var maxBits = baseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        if (prefix < 0 || prefix > maxBits)
        {
            return false;
        }

        // Accept host bits in the base address (e.g. 192.168.1.10/24) by masking them off.
        var masked = Mask(baseAddress, prefix);
        range = new IpRange(new IPNetwork(masked, prefix));
        return true;
    }

    public bool Contains(IPAddress address) => _network.Contains(Normalize(address));

    /// <summary>Maps IPv4-mapped IPv6 addresses (::ffff:1.2.3.4) to plain IPv4.</summary>
    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bitsInByte = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bitsInByte));
        }

        return new IPAddress(bytes);
    }
}
