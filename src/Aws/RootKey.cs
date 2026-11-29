using Pulumi;
using Kms = Pulumi.Aws.Kms;

namespace Keel.Aws;

/// <summary>
/// One customer-managed KMS key that wraps the application's own root key material (kept wrapped in Parameter Store, with an
/// offline escrow copy, so the root never depends on a non-exportable cloud key). Rotated yearly by AWS; deletion waits 30 days.
/// </summary>
public sealed class RootKey : ComponentResource
{
    public RootKey(string name, ComponentResourceOptions? options = null)
        : base("keel:aws:RootKey", name, options)
    {
        var child = new CustomResourceOptions { Parent = this };
        var key = new Kms.Key(name, new Kms.KeyArgs
        {
            Description = $"{name}: wraps the application's root key",
            EnableKeyRotation = true,
            DeletionWindowInDays = 30,
            Tags = Tags.Named(name),
        }, child);
        _ = new Kms.Alias(name, new Kms.AliasArgs { Name = $"alias/{name}", TargetKeyId = key.KeyId }, child);

        Arn = key.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["arn"] = Arn });
    }

    public Output<string> Arn { get; }
}
