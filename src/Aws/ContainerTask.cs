using System.Text.Json;
using Pulumi;
using Ecs = Pulumi.Aws.Ecs;
using Iam = Pulumi.Aws.Iam;

namespace Keel.Aws;

/// <summary>What <see cref="ContainerTask"/> builds.</summary>
public sealed class ContainerTaskArgs
{
    public required ContainerCluster Cluster { get; init; }

    /// <summary>The image, by digest or tag (for example <c>…/myapp-api:3f807c70</c>).</summary>
    public required Input<string> Image { get; init; }

    /// <summary>Fargate CPU units (256 = ¼ vCPU) and memory in MiB, as a valid Fargate pair.</summary>
    public int Cpu { get; init; } = 512;

    public int Memory { get; init; } = 1024;

    /// <summary>The port the container listens on, when it serves traffic.</summary>
    public int? Port { get; init; }

    /// <summary>Plain settings (no secrets: those go in <see cref="Parameters"/>).</summary>
    public IReadOnlyDictionary<string, Input<string>> Environment { get; init; } = new Dictionary<string, Input<string>>();

    /// <summary>
    /// Settings read from SSM Parameter Store when the task starts, by variable name to parameter name under the cluster's
    /// parameter path (for example <c>ConnectionStrings__directory</c> → <c>connection-directory</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();

    /// <summary>Arguments after the image's entry point (for example <c>migrate</c>).</summary>
    public IReadOnlyList<string> Command { get; init; } = [];

    /// <summary>What the task's own role may do, as a policy document; none when null.</summary>
    public Input<string>? TaskPolicy { get; init; }

    /// <summary>Graviton (ARM64) by default: cheaper for the same work.</summary>
    public bool Arm64 { get; init; } = true;
}

/// <summary>
/// A Fargate task definition with its own task role (only what <see cref="ContainerTaskArgs.TaskPolicy"/> grants), logs to the
/// cluster's log group, and no privileged mode. Run on its own (migrations) or kept running by
/// a <see cref="ContainerService"/>.
/// </summary>
public sealed class ContainerTask : ComponentResource
{
    public ContainerTask(string name, ContainerTaskArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:ContainerTask", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        var child = new CustomResourceOptions { Parent = this };
        var role = new Iam.Role($"{name}-task", new Iam.RoleArgs
        {
            Path = Roles.Path,
            AssumeRolePolicy = Policies.AssumedBy("ecs-tasks.amazonaws.com"),
            Tags = Tags.Named($"{name}-task"),
        }, child);
        if (args.TaskPolicy is not null)
        {
            _ = new Iam.RolePolicy($"{name}-task", new Iam.RolePolicyArgs { Role = role.Id, Policy = args.TaskPolicy }, child);
        }

        var names = args.Environment.Keys.Order(StringComparer.Ordinal).ToList();
        var values = Output.All(names.Select(n => args.Environment[n]));
        var cluster = args.Cluster;
        var placement = Output.Tuple(args.Image.ToOutput(), cluster.LogGroupName, cluster.Region, cluster.AccountId);
        var definitions = Output.Tuple(placement, values).Apply(t =>
        {
            var ((image, logGroup, region, account), settings) = t;
            var container = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["image"] = image,
                ["essential"] = true,
                ["privileged"] = false,
                ["environment"] = names.Select((n, i) => new { name = n, value = settings[i] }).ToArray(),
                ["secrets"] = args.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new { name = p.Key, valueFrom = $"arn:aws:ssm:{region}:{account}:parameter{cluster.ParameterPath}{p.Value}" }).ToArray(),
                ["logConfiguration"] = new
                {
                    logDriver = "awslogs",
                    options = new Dictionary<string, string>
                    {
                        ["awslogs-group"] = logGroup,
                        ["awslogs-region"] = region,
                        ["awslogs-stream-prefix"] = name,
                    },
                },
            };
            if (args.Port is { } port)
            {
                container["portMappings"] = new[] { new { containerPort = port, protocol = "tcp" } };
            }

            if (args.Command.Count > 0)
            {
                container["command"] = args.Command;
            }

            return JsonSerializer.Serialize(new[] { container });
        });

        var task = new Ecs.TaskDefinition(name, new Ecs.TaskDefinitionArgs
        {
            Family = name,
            Cpu = args.Cpu.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Memory = args.Memory.ToString(System.Globalization.CultureInfo.InvariantCulture),
            NetworkMode = "awsvpc",
            RequiresCompatibilities = { "FARGATE" },
            ExecutionRoleArn = cluster.ExecutionRoleArn,
            TaskRoleArn = role.Arn,
            ContainerDefinitions = definitions,
            RuntimePlatform = new Ecs.Inputs.TaskDefinitionRuntimePlatformArgs
            {
                OperatingSystemFamily = "LINUX",
                CpuArchitecture = args.Arm64 ? "ARM64" : "X86_64",
            },
            Tags = Tags.Named(name),
        }, child);

        TaskDefinitionArn = task.Arn;
        Family = task.Family;
        TaskRoleArn = role.Arn;
        TaskRoleName = role.Name;
        ContainerName = name;
        Cluster = cluster;
        Port = args.Port;
        RegisterOutputs(new Dictionary<string, object?> { ["taskDefinitionArn"] = TaskDefinitionArn });
    }

    public Output<string> TaskDefinitionArn { get; }

    /// <summary>For <c>aws ecs run-task --task-definition</c> (the latest revision).</summary>
    public Output<string> Family { get; }

    public Output<string> TaskRoleArn { get; }

    public Output<string> TaskRoleName { get; }

    public string ContainerName { get; }

    public ContainerCluster Cluster { get; }

    /// <summary>The port the container listens on, when it serves traffic.</summary>
    public int? Port { get; }
}
