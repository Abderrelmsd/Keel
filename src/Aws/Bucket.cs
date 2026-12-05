using Pulumi;
using Iam = Pulumi.Aws.Iam;
using S3 = Pulumi.Aws.S3;

namespace Keel.Aws;

/// <summary>
/// A private bucket: public access blocked, objects owned by the bucket owner, encrypted, versioned (an overwrite or delete
/// keeps the earlier version), and TLS required. <see cref="ReplicateTo"/> copies every new object to a bucket in another region.
/// </summary>
public sealed class Bucket : ComponentResource
{
    private readonly string _name;
    private readonly string? _region;
    private readonly S3.BucketVersioning _versioning;

    /// <param name="region">The bucket's region; left out, the stack's.</param>
    public Bucket(string name, bool forceDestroy = false, ComponentResourceOptions? options = null, string? region = null)
        : base("keel:aws:Bucket", name, options)
    {
        _name = name;
        _region = region;
        var child = new CustomResourceOptions { Parent = this };
        var bucket = new S3.Bucket(name, new S3.BucketArgs { Region = region!, BucketPrefix = $"{name}-", ForceDestroy = forceDestroy, Tags = Tags.Named(name) }, child);
        _ = new S3.BucketPublicAccessBlock(name, new S3.BucketPublicAccessBlockArgs
        {
            Region = region!,
            Bucket = bucket.Id,
            BlockPublicAcls = true,
            BlockPublicPolicy = true,
            IgnorePublicAcls = true,
            RestrictPublicBuckets = true,
        }, child);
        _ = new S3.BucketOwnershipControls(name, new S3.BucketOwnershipControlsArgs
        {
            Region = region!,
            Bucket = bucket.Id,
            Rule = new S3.Inputs.BucketOwnershipControlsRuleArgs { ObjectOwnership = "BucketOwnerEnforced" },
        }, child);
        _ = new S3.BucketServerSideEncryptionConfiguration(name, new S3.BucketServerSideEncryptionConfigurationArgs
        {
            Region = region!,
            Bucket = bucket.Id,
            Rules =
            {
                new S3.Inputs.BucketServerSideEncryptionConfigurationRuleArgs
                {
                    ApplyServerSideEncryptionByDefault = new S3.Inputs.BucketServerSideEncryptionConfigurationRuleApplyServerSideEncryptionByDefaultArgs { SseAlgorithm = "AES256" },
                    BucketKeyEnabled = true,
                },
            },
        }, child);
        _versioning = new S3.BucketVersioning(name, new S3.BucketVersioningArgs
        {
            Region = region!,
            Bucket = bucket.Id,
            VersioningConfiguration = new S3.Inputs.BucketVersioningVersioningConfigurationArgs { Status = "Enabled" },
        }, child);
        _ = new S3.BucketPolicy(name, new S3.BucketPolicyArgs
        {
            Region = region!,
            Bucket = bucket.Id,
            Policy = bucket.Arn.Apply(arn => System.Text.Json.JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new
                    {
                        Sid = "TlsOnly",
                        Effect = "Deny",
                        Principal = "*",
                        Action = "s3:*",
                        Resource = new[] { arn, $"{arn}/*" },
                        Condition = new { Bool = new Dictionary<string, string> { ["aws:SecureTransport"] = "false" } },
                    },
                },
            })),
        }, child);

        BucketName = bucket.Id;
        Arn = bucket.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["bucketName"] = BucketName });
    }

    public Output<string> BucketName { get; }

    public Output<string> Arn { get; }

    /// <summary>
    /// Replicates every object written from now on, and deletions (as delete markers), to <paramref name="destination"/>, a
    /// Keel bucket in another region. Earlier versions stay in both buckets, so a mistaken delete or overwrite is recoverable from
    /// either. Objects that existed before are copied once with S3 Batch Replication, outside the stack.
    /// </summary>
    public void ReplicateTo(Bucket destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var child = new CustomResourceOptions { Parent = this };
        var role = new Iam.Role($"{_name}-replication", new Iam.RoleArgs
        {
            Path = Roles.Path,
            AssumeRolePolicy = Policies.AssumedBy("s3.amazonaws.com"),
            Tags = Tags.Named($"{_name}-replication"),
        }, child);
        _ = new Iam.RolePolicy($"{_name}-replication", new Iam.RolePolicyArgs
        {
            Role = role.Id,
            Policy = Output.Tuple(Arn, destination.Arn).Apply(arns => Policies.Allow(
                new PolicyStatement(["s3:GetReplicationConfiguration", "s3:ListBucket"], [arns.Item1]),
                new PolicyStatement(["s3:GetObjectVersionForReplication", "s3:GetObjectVersionAcl", "s3:GetObjectVersionTagging"], [$"{arns.Item1}/*"]),
                new PolicyStatement(["s3:ReplicateObject", "s3:ReplicateDelete", "s3:ReplicateTags"], [$"{arns.Item2}/*"]))),
        }, child);
        _ = new S3.BucketReplicationConfig($"{_name}-replication", new S3.BucketReplicationConfigArgs
        {
            Region = _region!,
            Bucket = BucketName,
            Role = role.Arn,
            Rules =
            {
                new S3.Inputs.BucketReplicationConfigRuleArgs
                {
                    Id = "everything",
                    Status = "Enabled",
                    Filter = new S3.Inputs.BucketReplicationConfigRuleFilterArgs { Prefix = string.Empty },
                    DeleteMarkerReplication = new S3.Inputs.BucketReplicationConfigRuleDeleteMarkerReplicationArgs { Status = "Enabled" },
                    Destination = new S3.Inputs.BucketReplicationConfigRuleDestinationArgs { Bucket = destination.Arn, StorageClass = "STANDARD_IA" },
                },
            },
        }, new CustomResourceOptions { Parent = this, DependsOn = { _versioning, destination._versioning } });
    }
}
