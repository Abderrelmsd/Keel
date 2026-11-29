using Pulumi;
using Ec2 = Pulumi.Aws.Ec2;

namespace Keel.Aws;

/// <summary>What <see cref="Network"/> builds.</summary>
public sealed class NetworkArgs
{
    /// <summary>The availability zones, two or more (for example <c>eu-central-1a</c>, <c>eu-central-1b</c>).</summary>
    public required IReadOnlyList<string> Zones { get; init; }

    /// <summary>The VPC's address range; each zone gets a public and a private /20 from it.</summary>
    public string CidrBlock { get; init; } = "10.40.0.0/16";

    /// <summary>
    /// NAT gateways for outbound traffic from the private subnets: one (in the first zone) by default, one per zone for
    /// zone-independent egress.
    /// </summary>
    public int NatGateways { get; init; } = 1;

    /// <summary>The region, for the S3 gateway endpoint's service name.</summary>
    public required string Region { get; init; }
}

/// <summary>
/// A VPC with a public and a private subnet per zone, an internet gateway for the public ones, NAT for the private ones
/// (containers and databases live there, never with public addresses), and the free S3 gateway endpoint so storage traffic
/// skips the NAT.
/// </summary>
public sealed class Network : ComponentResource
{
    public Network(string name, NetworkArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:Network", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Zones.Count < 2)
        {
            throw new ArgumentException("A network spans at least two availability zones.", nameof(args));
        }

        if (args.NatGateways < 1 || args.NatGateways > args.Zones.Count)
        {
            throw new ArgumentException("Between one NAT gateway and one per zone.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var vpc = new Ec2.Vpc(name, new Ec2.VpcArgs
        {
            CidrBlock = args.CidrBlock,
            EnableDnsHostnames = true,
            EnableDnsSupport = true,
            Tags = Tags.Named(name),
        }, child);

        var gateway = new Ec2.InternetGateway(name, new Ec2.InternetGatewayArgs { VpcId = vpc.Id, Tags = Tags.Named(name) }, child);
        var publicRoutes = new Ec2.RouteTable($"{name}-public", new Ec2.RouteTableArgs
        {
            VpcId = vpc.Id,
            Routes = { new Ec2.Inputs.RouteTableRouteArgs { CidrBlock = "0.0.0.0/0", GatewayId = gateway.Id } },
            Tags = Tags.Named($"{name}-public"),
        }, child);

        var publicSubnets = new List<Ec2.Subnet>();
        var privateSubnets = new List<Ec2.Subnet>();
        for (var i = 0; i < args.Zones.Count; i++)
        {
            var zone = args.Zones[i];
            var publicSubnet = new Ec2.Subnet($"{name}-public-{i}", new Ec2.SubnetArgs
            {
                VpcId = vpc.Id,
                AvailabilityZone = zone,
                CidrBlock = Cidr.Subnet(args.CidrBlock, i),
                MapPublicIpOnLaunch = false,
                Tags = Tags.Named($"{name}-public-{zone}"),
            }, child);
            _ = new Ec2.RouteTableAssociation($"{name}-public-{i}", new Ec2.RouteTableAssociationArgs
            {
                SubnetId = publicSubnet.Id,
                RouteTableId = publicRoutes.Id,
            }, child);
            publicSubnets.Add(publicSubnet);

            privateSubnets.Add(new Ec2.Subnet($"{name}-private-{i}", new Ec2.SubnetArgs
            {
                VpcId = vpc.Id,
                AvailabilityZone = zone,
                CidrBlock = Cidr.Subnet(args.CidrBlock, args.Zones.Count + i),
                MapPublicIpOnLaunch = false,
                Tags = Tags.Named($"{name}-private-{zone}"),
            }, child));
        }

        var nats = new List<Ec2.NatGateway>();
        for (var i = 0; i < args.NatGateways; i++)
        {
            var address = new Ec2.Eip($"{name}-nat-{i}", new Ec2.EipArgs { Domain = "vpc", Tags = Tags.Named($"{name}-nat-{i}") }, child);
            nats.Add(new Ec2.NatGateway($"{name}-nat-{i}", new Ec2.NatGatewayArgs
            {
                AllocationId = address.Id,
                SubnetId = publicSubnets[i].Id,
                Tags = Tags.Named($"{name}-nat-{i}"),
            }, new CustomResourceOptions { Parent = this, DependsOn = { gateway } }));
        }

        var privateRouteTables = new List<Output<string>>();
        for (var i = 0; i < args.Zones.Count; i++)
        {
            // A zone without its own NAT uses the first one.
            var nat = nats[i < nats.Count ? i : 0];
            var routes = new Ec2.RouteTable($"{name}-private-{i}", new Ec2.RouteTableArgs
            {
                VpcId = vpc.Id,
                Routes = { new Ec2.Inputs.RouteTableRouteArgs { CidrBlock = "0.0.0.0/0", NatGatewayId = nat.Id } },
                Tags = Tags.Named($"{name}-private-{args.Zones[i]}"),
            }, child);
            _ = new Ec2.RouteTableAssociation($"{name}-private-{i}", new Ec2.RouteTableAssociationArgs
            {
                SubnetId = privateSubnets[i].Id,
                RouteTableId = routes.Id,
            }, child);
            privateRouteTables.Add(routes.Id);
        }

        _ = new Ec2.VpcEndpoint($"{name}-s3", new Ec2.VpcEndpointArgs
        {
            VpcId = vpc.Id,
            ServiceName = $"com.amazonaws.{args.Region}.s3",
            VpcEndpointType = "Gateway",
            RouteTableIds = privateRouteTables,
            Tags = Tags.Named($"{name}-s3"),
        }, child);

        VpcId = vpc.Id;
        CidrBlock = vpc.CidrBlock;
        PublicSubnetIds = Output.All(publicSubnets.Select(s => s.Id));
        PrivateSubnetIds = Output.All(privateSubnets.Select(s => s.Id));
        RegisterOutputs(new Dictionary<string, object?>
        {
            ["vpcId"] = VpcId,
            ["publicSubnetIds"] = PublicSubnetIds,
            ["privateSubnetIds"] = PrivateSubnetIds,
        });
    }

    public Output<string> VpcId { get; }

    public Output<string> CidrBlock { get; }

    /// <summary>For the load balancer and the NAT gateways only.</summary>
    public Output<System.Collections.Immutable.ImmutableArray<string>> PublicSubnetIds { get; }

    /// <summary>For containers, databases and caches.</summary>
    public Output<System.Collections.Immutable.ImmutableArray<string>> PrivateSubnetIds { get; }
}
