using System.Text.Json;
using Pulumi;
using CloudWatch = Pulumi.Aws.CloudWatch;
using Ecs = Pulumi.Aws.Ecs;
using Iam = Pulumi.Aws.Iam;
using ServiceDiscovery = Pulumi.Aws.ServiceDiscovery;

namespace Keel.Aws;

/// <summary>What <see cref="ContainerCluster"/> builds.</summary>
public sealed class ContainerClusterArgs
{
    public required Input<string> VpcId { get; init; }

    /// <summary>The private DNS zone services find each other in (for example <c>staging.internal</c>).</summary>
    public required string DiscoveryDomain { get; init; }

    /// <summary>
    /// The SSM Parameter Store path the containers' bootstrap settings live under (for example <c>/myapp/staging/</c>); the
    /// execution role reads only below it.
    /// </summary>
    public required string ParameterPath { get; init; }

    /// <summary>Days container logs stay in CloudWatch (they are shipped on to the log service; this is the short buffer).</summary>
    public int LogRetentionDays { get; init; } = 7;
}

/// <summary>
/// An ECS cluster for Fargate services, a private DNS namespace for service discovery, one log group, and the execution role
/// every task starts with: it pulls images and reads the bootstrap parameters under <see cref="ContainerClusterArgs.ParameterPath"/>
/// and nothing else.
/// </summary>
public sealed class ContainerCluster : ComponentResource
{
    public ContainerCluster(string name, ContainerClusterArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:ContainerCluster", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!args.ParameterPath.StartsWith('/') || !args.ParameterPath.EndsWith('/'))
        {
            throw new ArgumentException("The parameter path starts and ends with '/'.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var cluster = new Ecs.Cluster(name, new Ecs.ClusterArgs { Tags = Tags.Named(name) }, child);
        _ = new Ecs.ClusterCapacityProviders(name, new Ecs.ClusterCapacityProvidersArgs
        {
            ClusterName = cluster.Name,
            CapacityProviders = { "FARGATE", "FARGATE_SPOT" },
            DefaultCapacityProviderStrategies = { new Ecs.Inputs.ClusterCapacityProvidersDefaultCapacityProviderStrategyArgs { CapacityProvider = "FARGATE", Weight = 1 } },
        }, child);

        var namespaceResource = new ServiceDiscovery.PrivateDnsNamespace(name, new ServiceDiscovery.PrivateDnsNamespaceArgs
        {
            Name = args.DiscoveryDomain,
            Vpc = args.VpcId,
            Tags = Tags.Named(name),
        }, child);

        var logs = new CloudWatch.LogGroup(name, new CloudWatch.LogGroupArgs
        {
            Name = $"/keel/{name}",
            RetentionInDays = args.LogRetentionDays,
            Tags = Tags.Named(name),
        }, child);

        var execution = new Iam.Role($"{name}-execution", new Iam.RoleArgs
        {
            Path = Roles.Path,
            AssumeRolePolicy = Policies.AssumedBy("ecs-tasks.amazonaws.com"),
            Tags = Tags.Named($"{name}-execution"),
        }, child);
        _ = new Iam.RolePolicyAttachment($"{name}-execution", new Iam.RolePolicyAttachmentArgs
        {
            Role = execution.Name,
            PolicyArn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy",
        }, child);
        var account = Pulumi.Aws.GetCallerIdentity.Invoke().Apply(identity => identity.AccountId);
        var region = Pulumi.Aws.GetRegion.Invoke().Apply(r => r.Region);
        _ = new Iam.RolePolicy($"{name}-parameters", new Iam.RolePolicyArgs
        {
            Role = execution.Id,
            Policy = Output.Tuple(account, region).Apply(t => JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new object[]
                {
                    new
                    {
                        Effect = "Allow",
                        Action = new[] { "ssm:GetParameters", "ssm:GetParameter" },
                        Resource = $"arn:aws:ssm:{t.Item2}:{t.Item1}:parameter{args.ParameterPath}*",
                    },
                    new
                    {
                        Effect = "Allow",
                        Action = new[] { "kms:Decrypt" },
                        Resource = "*",
                        Condition = new { StringEquals = new Dictionary<string, string> { ["kms:ViaService"] = $"ssm.{t.Item2}.amazonaws.com" } },
                    },
                },
            })),
        }, child);

        ClusterArn = cluster.Arn;
        ClusterName = cluster.Name;
        NamespaceId = namespaceResource.Id;
        LogGroupName = logs.Name;
        ExecutionRoleArn = execution.Arn;
        Region = region;
        AccountId = account;
        ParameterPath = args.ParameterPath;
        DiscoveryDomain = args.DiscoveryDomain;
        RegisterOutputs(new Dictionary<string, object?> { ["clusterName"] = ClusterName });
    }

    public Output<string> ClusterArn { get; }

    public Output<string> ClusterName { get; }

    public Output<string> NamespaceId { get; }

    public Output<string> LogGroupName { get; }

    public Output<string> ExecutionRoleArn { get; }

    public Output<string> Region { get; }

    public Output<string> AccountId { get; }

    public string ParameterPath { get; }

    public string DiscoveryDomain { get; }
}
