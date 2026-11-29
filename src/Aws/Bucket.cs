using Pulumi;
using S3 = Pulumi.Aws.S3;

namespace Keel.Aws;

/// <summary>
/// A private bucket: public access blocked, objects owned by the bucket owner, encrypted, versioned (an overwrite or delete
/// keeps the earlier version), and TLS required.
/// </summary>
public sealed class Bucket : ComponentResource
{
    public Bucket(string name, bool forceDestroy = false, ComponentResourceOptions? options = null)
        : base("keel:aws:Bucket", name, options)
    {
        var child = new CustomResourceOptions { Parent = this };
        var bucket = new S3.Bucket(name, new S3.BucketArgs { BucketPrefix = $"{name}-", ForceDestroy = forceDestroy, Tags = Tags.Named(name) }, child);
        _ = new S3.BucketPublicAccessBlock(name, new S3.BucketPublicAccessBlockArgs
        {
            Bucket = bucket.Id,
            BlockPublicAcls = true,
            BlockPublicPolicy = true,
            IgnorePublicAcls = true,
            RestrictPublicBuckets = true,
        }, child);
        _ = new S3.BucketOwnershipControls(name, new S3.BucketOwnershipControlsArgs
        {
            Bucket = bucket.Id,
            Rule = new S3.Inputs.BucketOwnershipControlsRuleArgs { ObjectOwnership = "BucketOwnerEnforced" },
        }, child);
        _ = new S3.BucketServerSideEncryptionConfiguration(name, new S3.BucketServerSideEncryptionConfigurationArgs
        {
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
        _ = new S3.BucketVersioning(name, new S3.BucketVersioningArgs
        {
            Bucket = bucket.Id,
            VersioningConfiguration = new S3.Inputs.BucketVersioningVersioningConfigurationArgs { Status = "Enabled" },
        }, child);
        _ = new S3.BucketPolicy(name, new S3.BucketPolicyArgs
        {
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
}
