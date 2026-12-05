using Pulumi;
using Ec2 = Pulumi.Aws.Ec2;
using Lb = Pulumi.Aws.LB;

namespace Keel.Aws;

/// <summary>What <see cref="PublicLoadBalancer"/> builds.</summary>
public sealed class PublicLoadBalancerArgs
{
    public required Input<string> VpcId { get; init; }

    /// <summary>Public subnets in two or more zones.</summary>
    public required InputList<string> SubnetIds { get; init; }

    /// <summary>The TLS certificate (ACM) for the HTTPS listener.</summary>
    public required Input<string> CertificateArn { get; init; }

    /// <summary>
    /// The only addresses allowed in: Cloudflare's published ranges by default (https://www.cloudflare.com/ips/), so nothing
    /// reaches the origin around the CDN and its firewall. Replace them when another front door is used.
    /// </summary>
    public IReadOnlyList<string> AllowedIpv4 { get; init; } = Cloudflare.Ipv4;

    public IReadOnlyList<string> AllowedIpv6 { get; init; } = Cloudflare.Ipv6;

    /// <summary>Seconds a connection may stay idle (long enough for the live-update hub's keep-alives).</summary>
    public int IdleTimeoutSeconds { get; init; } = 120;
}

/// <summary>
/// An application load balancer in the public subnets, reachable only from the allowed ranges: HTTPS on 443 (TLS 1.2 or
/// later), port 80 only redirects, and requests reach a service through <see cref="Route"/> by host name; anything else
/// gets a 404.
/// </summary>
public sealed class PublicLoadBalancer : ComponentResource
{
    private readonly Lb.Listener _https;
    private readonly Input<string> _vpcId;
    private int _priority;

    public PublicLoadBalancer(string name, PublicLoadBalancerArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:PublicLoadBalancer", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        _vpcId = args.VpcId;
        var child = new CustomResourceOptions { Parent = this };
        var ingress = new Ec2.Inputs.SecurityGroupIngressArgs[]
        {
            new() { Protocol = "tcp", FromPort = 443, ToPort = 443, CidrBlocks = args.AllowedIpv4.ToList(), Ipv6CidrBlocks = args.AllowedIpv6.ToList(), Description = "HTTPS from the front door" },
            new() { Protocol = "tcp", FromPort = 80, ToPort = 80, CidrBlocks = args.AllowedIpv4.ToList(), Ipv6CidrBlocks = args.AllowedIpv6.ToList(), Description = "HTTP from the front door (redirected)" },
        };
        var group = new Ec2.SecurityGroup(name, new Ec2.SecurityGroupArgs
        {
            VpcId = args.VpcId,
            Description = $"{name}: from the front door only",
            Ingress = ingress,
            Egress = { new Ec2.Inputs.SecurityGroupEgressArgs { Protocol = "-1", FromPort = 0, ToPort = 0, CidrBlocks = { "0.0.0.0/0" }, Description = "To the services" } },
            Tags = Tags.Named(name),
        }, child);

        var balancer = new Lb.LoadBalancer(name, new Lb.LoadBalancerArgs
        {
            LoadBalancerType = "application",
            Internal = false,
            IpAddressType = "dualstack",
            Subnets = args.SubnetIds,
            SecurityGroups = { group.Id },
            IdleTimeout = args.IdleTimeoutSeconds,
            DropInvalidHeaderFields = true,
            Tags = Tags.Named(name),
        }, child);

        _ = new Lb.Listener($"{name}-http", new Lb.ListenerArgs
        {
            LoadBalancerArn = balancer.Arn,
            Port = 80,
            Protocol = "HTTP",
            DefaultActions =
            {
                new Lb.Inputs.ListenerDefaultActionArgs
                {
                    Type = "redirect",
                    Redirect = new Lb.Inputs.ListenerDefaultActionRedirectArgs { Protocol = "HTTPS", Port = "443", StatusCode = "HTTP_301" },
                },
            },
        }, child);

        _https = new Lb.Listener($"{name}-https", new Lb.ListenerArgs
        {
            LoadBalancerArn = balancer.Arn,
            Port = 443,
            Protocol = "HTTPS",
            SslPolicy = "ELBSecurityPolicy-TLS13-1-2-2021-06",
            CertificateArn = args.CertificateArn,
            DefaultActions =
            {
                new Lb.Inputs.ListenerDefaultActionArgs
                {
                    Type = "fixed-response",
                    FixedResponse = new Lb.Inputs.ListenerDefaultActionFixedResponseArgs { ContentType = "text/plain", StatusCode = "404", MessageBody = "Not found" },
                },
            },
        }, child);

        DnsName = balancer.DnsName;
        ArnSuffix = balancer.ArnSuffix;
        SecurityGroupId = group.Id;
        RegisterOutputs(new Dictionary<string, object?> { ["dnsName"] = DnsName });
    }

    /// <summary>The address the DNS records (proxied through the front door) point at.</summary>
    public Output<string> DnsName { get; }

    /// <summary>The CloudWatch dimension LoadBalancer (app/name/id).</summary>
    public Output<string> ArnSuffix { get; }

    /// <summary>Services allow their port from this group.</summary>
    public Output<string> SecurityGroupId { get; }

    /// <summary>A target group for a service on <paramref name="port"/>, reached by <paramref name="hosts"/>.</summary>
    public Output<string> Route(string name, IReadOnlyList<string> hosts, int port, string healthPath)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        if (hosts.Count is 0 or > 5)
        {
            throw new ArgumentException("One to five host names per route.", nameof(hosts));
        }

        var child = new CustomResourceOptions { Parent = this };
        var target = new Lb.TargetGroup(name, new Lb.TargetGroupArgs
        {
            Port = port,
            Protocol = "HTTP",
            TargetType = "ip",
            VpcId = _vpcId,
            DeregistrationDelay = 30,
            HealthCheck = new Lb.Inputs.TargetGroupHealthCheckArgs
            {
                Path = healthPath,
                Matcher = "200",
                Interval = 15,
                HealthyThreshold = 2,
                UnhealthyThreshold = 3,
            },
            Tags = Tags.Named(name),
        }, child);

        _ = new Lb.ListenerRule(name, new Lb.ListenerRuleArgs
        {
            ListenerArn = _https.Arn,
            Priority = ++_priority * 10,
            Actions = { new Lb.Inputs.ListenerRuleActionArgs { Type = "forward", TargetGroupArn = target.Arn } },
            Conditions = { new Lb.Inputs.ListenerRuleConditionArgs { HostHeader = new Lb.Inputs.ListenerRuleConditionHostHeaderArgs { Values = hosts.ToList() } } },
        }, child);

        return target.Arn;
    }
}
