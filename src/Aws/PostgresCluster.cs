using Pulumi;
using Ec2 = Pulumi.Aws.Ec2;
using Rds = Pulumi.Aws.Rds;

namespace Keel.Aws;

/// <summary>What <see cref="PostgresCluster"/> builds.</summary>
public sealed class PostgresClusterArgs
{
    public required Input<string> VpcId { get; init; }

    /// <summary>Private subnets in two or more zones.</summary>
    public required InputList<string> SubnetIds { get; init; }

    /// <summary>The security groups whose members may connect (the application's containers).</summary>
    public required InputList<string> ClientSecurityGroupIds { get; init; }

    /// <summary>The first database created in the cluster; more are created by the application's migrations.</summary>
    public string DatabaseName { get; init; } = "postgres";

    /// <summary>Aurora PostgreSQL 16.3 or later pauses at zero capacity; pgvector comes with the engine.</summary>
    public string EngineVersion { get; init; } = "17.5";

    /// <summary>Capacity in Aurora units. A minimum of 0 pauses the cluster after <see cref="SecondsUntilAutoPause"/> idle.</summary>
    public double MinCapacity { get; init; } = 0.5;

    public double MaxCapacity { get; init; } = 4;

    /// <summary>Idle time before a cluster at minimum 0 pauses (300 to 86,400 seconds).</summary>
    public int SecondsUntilAutoPause { get; init; } = 600;

    /// <summary>One writer, plus readers in other zones.</summary>
    public int Instances { get; init; } = 1;

    public int BackupRetentionDays { get; init; } = 7;

    /// <summary>
    /// A customer-managed key for the storage; left out, AWS's own RDS key. Backups copied to another account need a
    /// customer-managed key that account may use.
    /// </summary>
    public Input<string>? KmsKeyArn { get; init; }

    /// <summary>Production keeps deletion protection and a final snapshot; throwaway stacks turn both off.</summary>
    public bool Protect { get; init; } = true;
}

/// <summary>
/// Aurora PostgreSQL Serverless v2 in private subnets: encrypted, never publicly accessible, IAM database authentication
/// on, and the master password generated and kept by AWS in Secrets Manager (no password passes through the stack).
/// </summary>
public sealed class PostgresCluster : ComponentResource
{
    public const int Port = 5432;

    public PostgresCluster(string name, PostgresClusterArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:PostgresCluster", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Instances < 1)
        {
            throw new ArgumentException("A cluster has at least its writer.", nameof(args));
        }

        if (args.MinCapacity == 0 && args.SecondsUntilAutoPause is < 300 or > 86_400)
        {
            throw new ArgumentException("Auto-pause waits 300 to 86,400 seconds.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var group = new Ec2.SecurityGroup(name, new Ec2.SecurityGroupArgs
        {
            VpcId = args.VpcId,
            Description = $"{name}: PostgreSQL from the application only",
            Ingress =
            {
                new Ec2.Inputs.SecurityGroupIngressArgs
                {
                    Protocol = "tcp",
                    FromPort = Port,
                    ToPort = Port,
                    SecurityGroups = args.ClientSecurityGroupIds,
                    Description = "PostgreSQL from the application",
                },
            },
            Tags = Tags.Named(name),
        }, child);

        var subnets = new Rds.SubnetGroup(name, new Rds.SubnetGroupArgs { SubnetIds = args.SubnetIds, Tags = Tags.Named(name) }, child);
        var cluster = new Rds.Cluster(name, new Rds.ClusterArgs
        {
            Engine = "aurora-postgresql",
            EngineMode = "provisioned",
            EngineVersion = args.EngineVersion,
            DatabaseName = args.DatabaseName,
            MasterUsername = "keel_admin",
            ManageMasterUserPassword = true,
            IamDatabaseAuthenticationEnabled = true,
            StorageEncrypted = true,
            KmsKeyId = args.KmsKeyArn!,
            DbSubnetGroupName = subnets.Name,
            VpcSecurityGroupIds = { group.Id },
            BackupRetentionPeriod = args.BackupRetentionDays,
            CopyTagsToSnapshot = true,
            DeletionProtection = args.Protect,
            SkipFinalSnapshot = !args.Protect,
            FinalSnapshotIdentifier = args.Protect ? $"{name}-final" : null!,
            Serverlessv2ScalingConfiguration = new Rds.Inputs.ClusterServerlessv2ScalingConfigurationArgs
            {
                MinCapacity = args.MinCapacity,
                MaxCapacity = args.MaxCapacity,
                SecondsUntilAutoPause = args.MinCapacity == 0 ? args.SecondsUntilAutoPause : null!,
            },
            Tags = Tags.Named(name),
        }, child);

        for (var i = 0; i < args.Instances; i++)
        {
            _ = new Rds.ClusterInstance($"{name}-{i}", new Rds.ClusterInstanceArgs
            {
                ClusterIdentifier = cluster.Id,
                InstanceClass = "db.serverless",
                Engine = Rds.EngineType.AuroraPostgresql,
                EngineVersion = cluster.EngineVersion,
                PubliclyAccessible = false,
                Tags = Tags.Named($"{name}-{i}"),
            }, child);
        }

        Arn = cluster.Arn;
        Endpoint = cluster.Endpoint;
        ReaderEndpoint = cluster.ReaderEndpoint;
        ClusterResourceId = cluster.ClusterResourceId;
        SecurityGroupId = group.Id;
        MasterSecretArn = cluster.MasterUserSecrets.Apply(secrets => secrets.Length > 0 ? secrets[0].SecretArn ?? string.Empty : string.Empty);
        RegisterOutputs(new Dictionary<string, object?>
        {
            ["endpoint"] = Endpoint,
            ["readerEndpoint"] = ReaderEndpoint,
            ["masterSecretArn"] = MasterSecretArn,
        });
    }

    /// <summary>The cluster's ARN (for backup plans and alarms).</summary>
    public Output<string> Arn { get; }

    /// <summary>The cluster's identifier (the CloudWatch dimension DBClusterIdentifier).</summary>
    public Output<string> ClusterIdentifier => Arn.Apply(arn => arn[(arn.LastIndexOf(':') + 1)..]);

    /// <summary>The writer's address.</summary>
    public Output<string> Endpoint { get; }

    /// <summary>The readers' address (the writer when there are none).</summary>
    public Output<string> ReaderEndpoint { get; }

    /// <summary>For IAM database authentication policies (<c>rds-db:connect</c>).</summary>
    public Output<string> ClusterResourceId { get; }

    public Output<string> SecurityGroupId { get; }

    /// <summary>The Secrets Manager secret AWS keeps the master password in.</summary>
    public Output<string> MasterSecretArn { get; }
}
