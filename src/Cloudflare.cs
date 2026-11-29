namespace Keel;

/// <summary>
/// Cloudflare's published address ranges (https://www.cloudflare.com/ips/, checked 29 Nov 2026), the default front door. They
/// change rarely; Cloudflare announces changes ahead, and a stack picks them up with the next Keel version or by passing its
/// own list.
/// </summary>
public static class Cloudflare
{
    public static IReadOnlyList<string> Ipv4 { get; } =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18",
        "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13",
        "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
    ];

    public static IReadOnlyList<string> Ipv6 { get; } =
    [
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32",
    ];
}
