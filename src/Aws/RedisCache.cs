using Pulumi;
using Ec2 = Pulumi.Aws.Ec2;
using ElastiCache = Pulumi.Aws.ElastiCache;

namespace Keel.Aws;

/// <summary>What <see cref="RedisCache"/> builds.</summary>
public sealed class RedisCacheArgs
{
    public required Input<string> VpcId { get; init; }

    /// <summary>Private subnets in two or more zones.</summary>
    public required InputList<string> SubnetIds { get; init; }

    /// <summary>The security groups whose members may connect (the application's containers).</summary>
    public required InputList<string> ClientSecurityGroupIds { get; init; }

    /// <summary>"redis" or "valkey" (the same protocol).</summary>
    public string Engine { get; init; } = "redis";

    public string EngineVersion { get; init; } = "7.1";

    public string NodeType { get; init; } = "cache.t4g.small";

    /// <summary>One primary, plus replicas in other zones (two or more turns on automatic failover).</summary>
    public int Nodes { get; init; } = 1;

    /// <summary>Daily snapshots kept; 0 keeps none (a cache the application can rebuild).</summary>
    public int SnapshotRetentionDays { get; init; }
}

/// <summary>
/// An ElastiCache replication group in private subnets: encrypted at rest and in transit (clients connect with TLS), only the
/// client security groups admitted, minor versions upgraded by AWS.
/// </summary>
public sealed class RedisCache : ComponentResource
{
    public const int Port = 6379;

    public RedisCache(string name, RedisCacheArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:RedisCache", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Nodes is < 1 or > 6)
        {
            throw new ArgumentException("A cache has one to six nodes.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var group = new Ec2.SecurityGroup(name, new Ec2.SecurityGroupArgs
        {
            VpcId = args.VpcId,
            Description = $"{name}: Redis from the application only",
            Ingress =
            {
                new Ec2.Inputs.SecurityGroupIngressArgs
                {
                    Protocol = "tcp",
                    FromPort = Port,
                    ToPort = Port,
                    SecurityGroups = args.ClientSecurityGroupIds,
                    Description = "Redis from the application",
                },
            },
            Tags = Tags.Named(name),
        }, child);

        var subnets = new ElastiCache.SubnetGroup(name, new ElastiCache.SubnetGroupArgs
        {
            Description = $"{name}: private subnets",
            SubnetIds = args.SubnetIds,
            Tags = Tags.Named(name),
        }, child);

        var cache = new ElastiCache.ReplicationGroup(name, new ElastiCache.ReplicationGroupArgs
        {
            Description = $"{name}: cache, locks, rate limits",
            Engine = args.Engine,
            EngineVersion = args.EngineVersion,
            NodeType = args.NodeType,
            NumCacheClusters = args.Nodes,
            AutomaticFailoverEnabled = args.Nodes > 1,
            MultiAzEnabled = args.Nodes > 1,
            Port = Port,
            SubnetGroupName = subnets.Name,
            SecurityGroupIds = { group.Id },
            AtRestEncryptionEnabled = true,
            TransitEncryptionEnabled = true,
            AutoMinorVersionUpgrade = true,
            SnapshotRetentionLimit = args.SnapshotRetentionDays,
            Tags = Tags.Named(name),
        }, child);

        Endpoint = cache.PrimaryEndpointAddress;
        SecurityGroupId = group.Id;
        RegisterOutputs(new Dictionary<string, object?> { ["endpoint"] = Endpoint });
    }

    /// <summary>The primary's address; connect on <see cref="Port"/> with TLS.</summary>
    public Output<string> Endpoint { get; }

    public Output<string> SecurityGroupId { get; }
}
