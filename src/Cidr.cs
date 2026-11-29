using System.Net;

namespace Keel;

/// <summary>Address arithmetic for subnets: the n-th /20 of a /16 (the same split in every network).</summary>
public static class Cidr
{
    public const int SubnetPrefix = 20;

    /// <summary>The <paramref name="index"/>-th /20 inside <paramref name="block"/> (a /16 to /20).</summary>
    public static string Subnet(string block, int index)
    {
        ArgumentNullException.ThrowIfNull(block);
        var parts = block.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var prefix) || prefix is < 8 or > SubnetPrefix)
        {
            throw new ArgumentException($"'{block}' is not an IPv4 block from /8 to /{SubnetPrefix}.", nameof(block));
        }

        var count = 1 << (SubnetPrefix - prefix);
        if (index < 0 || index >= count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"'{block}' holds {count} /{SubnetPrefix} subnets.");
        }

        var bytes = address.GetAddressBytes();
        var value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        var network = value & (uint.MaxValue << (32 - prefix));
        var subnet = network + ((uint)index << (32 - SubnetPrefix));
        return $"{subnet >> 24}.{(subnet >> 16) & 255}.{(subnet >> 8) & 255}.{subnet & 255}/{SubnetPrefix}";
    }
}
