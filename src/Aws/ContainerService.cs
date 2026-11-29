using Pulumi;
using Ec2 = Pulumi.Aws.Ec2;
using Ecs = Pulumi.Aws.Ecs;
using ServiceDiscovery = Pulumi.Aws.ServiceDiscovery;

namespace Keel.Aws;

/// <summary>What <see cref="ContainerService"/> builds.</summary>
public sealed class ContainerServiceArgs
{
    public required ContainerTask Task { get; init; }

    public required Input<string> VpcId { get; init; }

    /// <summary>Private subnets: services never get public addresses.</summary>
    public required InputList<string> SubnetIds { get; init; }

    /// <summary>Groups the tasks join besides their own (for example the one the database admits).</summary>
    public InputList<string> SecurityGroupIds { get; init; } = new();

    /// <summary>Groups allowed to reach the service's port (the load balancer's, or other services').</summary>
    public IReadOnlyList<Input<string>> AllowFromSecurityGroupIds { get; init; } = [];

    /// <summary>The load balancer target group, for a service behind <see cref="PublicLoadBalancer"/>.</summary>
    public Input<string>? TargetGroupArn { get; init; }

    /// <summary>A name in the cluster's discovery domain (for example <c>redis</c> → <c>redis.staging.internal</c>).</summary>
    public string? DiscoveryName { get; init; }

    public int DesiredCount { get; init; } = 1;

    /// <summary>Spot capacity: cheaper, and can be stopped with two minutes' notice (for staging and idle-tolerant work).</summary>
    public bool Spot { get; init; }
}

/// <summary>
/// A Fargate service that keeps <see cref="ContainerServiceArgs.DesiredCount"/> copies of a <see cref="ContainerTask"/>
/// running in private subnets, with its own security group, rolling deployments that roll back on failure, and optionally a
/// load balancer target or a discovery name.
/// </summary>
public sealed class ContainerService : ComponentResource
{
    public ContainerService(string name, ContainerServiceArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:ContainerService", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        var task = args.Task ?? throw new ArgumentException("A service needs its task.", nameof(args));
        if (args.TargetGroupArn is not null && task.Port is null)
        {
            throw new ArgumentException("A service behind the load balancer needs its task's port.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var group = new Ec2.SecurityGroup(name, new Ec2.SecurityGroupArgs
        {
            VpcId = args.VpcId,
            Description = $"{name}: its port from the allowed groups only",
            Egress = { new Ec2.Inputs.SecurityGroupEgressArgs { Protocol = "-1", FromPort = 0, ToPort = 0, CidrBlocks = { "0.0.0.0/0" }, Description = "Outbound through NAT" } },
            Tags = Tags.Named(name),
        }, child);

        if (task.Port is { } port)
        {
            for (var i = 0; i < args.AllowFromSecurityGroupIds.Count; i++)
            {
                _ = new Ec2.SecurityGroupRule($"{name}-in-{i}", new Ec2.SecurityGroupRuleArgs
                {
                    Type = "ingress",
                    SecurityGroupId = group.Id,
                    Protocol = "tcp",
                    FromPort = port,
                    ToPort = port,
                    SourceSecurityGroupId = args.AllowFromSecurityGroupIds[i],
                    Description = "The service port from an allowed group",
                }, child);
            }
        }

        ServiceDiscovery.Service? discovery = null;
        if (args.DiscoveryName is { } discoveryName)
        {
            discovery = new ServiceDiscovery.Service(name, new ServiceDiscovery.ServiceArgs
            {
                Name = discoveryName,
                DnsConfig = new ServiceDiscovery.Inputs.ServiceDnsConfigArgs
                {
                    NamespaceId = task.Cluster.NamespaceId,
                    RoutingPolicy = "MULTIVALUE",
                    DnsRecords = { new ServiceDiscovery.Inputs.ServiceDnsConfigDnsRecordArgs { Type = "A", Ttl = 10 } },
                },
                Tags = Tags.Named(name),
            }, child);
        }

        var service = new Ecs.Service(name, new Ecs.ServiceArgs
        {
            Cluster = task.Cluster.ClusterArn,
            TaskDefinition = task.TaskDefinitionArn,
            DesiredCount = args.DesiredCount,
            CapacityProviderStrategies =
            {
                new Ecs.Inputs.ServiceCapacityProviderStrategyArgs { CapacityProvider = args.Spot ? "FARGATE_SPOT" : "FARGATE", Weight = 1 },
            },
            NetworkConfiguration = new Ecs.Inputs.ServiceNetworkConfigurationArgs
            {
                Subnets = args.SubnetIds,
                SecurityGroups = Output.Tuple(group.Id, args.SecurityGroupIds.ToOutput()).Apply(t => t.Item2.Add(t.Item1)),
                AssignPublicIp = false,
            },
            DeploymentCircuitBreaker = new Ecs.Inputs.ServiceDeploymentCircuitBreakerArgs { Enable = true, Rollback = true },
            DeploymentMinimumHealthyPercent = 100,
            DeploymentMaximumPercent = 200,
            LoadBalancers = args.TargetGroupArn is null || task.Port is not { } lbPort
                ? new InputList<Ecs.Inputs.ServiceLoadBalancerArgs>()
                : new InputList<Ecs.Inputs.ServiceLoadBalancerArgs>
                {
                    new Ecs.Inputs.ServiceLoadBalancerArgs { TargetGroupArn = args.TargetGroupArn, ContainerName = task.ContainerName, ContainerPort = lbPort },
                },
            HealthCheckGracePeriodSeconds = args.TargetGroupArn is null ? null! : 60,
            ServiceRegistries = discovery is null ? null! : new Ecs.Inputs.ServiceServiceRegistriesArgs { RegistryArn = discovery.Arn },
            EnableExecuteCommand = false,
            PropagateTags = "SERVICE",
            Tags = Tags.Named(name),
        }, child);

        ServiceName = service.Name;
        SecurityGroupId = group.Id;
        RegisterOutputs(new Dictionary<string, object?> { ["serviceName"] = ServiceName });
    }

    public Output<string> ServiceName { get; }

    /// <summary>The service's own group: allow it into what it calls (another service, the database).</summary>
    public Output<string> SecurityGroupId { get; }
}
