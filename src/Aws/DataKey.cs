using System.Text.Json;
using Pulumi;
using Kms = Pulumi.Aws.Kms;

namespace Keel.Aws;

/// <summary>What <see cref="DataKey"/> may be used by beyond its own account.</summary>
public sealed class DataKeyArgs
{
    /// <summary>
    /// Accounts that may use the key to copy what it encrypts (a backup account receiving cross-account copies). They may decrypt
    /// and create grants; they can't change or delete the key.
    /// </summary>
    public IReadOnlyList<string> ShareWithAccounts { get; init; } = [];
}

/// <summary>
/// A customer-managed KMS key for stored data (a database, a backup vault): AWS's own keys can't be shared with another account,
/// so backups copied to a separate account need one. Rotated yearly by AWS; deletion waits 30 days.
/// </summary>
public sealed class DataKey : ComponentResource
{
    public DataKey(string name, DataKeyArgs? args = null, ComponentResourceOptions? options = null)
        : base("keel:aws:DataKey", name, options)
    {
        args ??= new DataKeyArgs();
        if (args.ShareWithAccounts.Any(a => a.Length != 12 || !a.All(char.IsAsciiDigit)))
        {
            throw new ArgumentException("Accounts are 12-digit AWS account ids.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var account = Pulumi.Aws.GetCallerIdentity.Invoke().Apply(identity => identity.AccountId);
        var key = new Kms.Key(name, new Kms.KeyArgs
        {
            Description = $"{name}: stored data and its backups",
            EnableKeyRotation = true,
            DeletionWindowInDays = 30,
            Policy = account.Apply(own => Policy(own, args.ShareWithAccounts)),
            Tags = Tags.Named(name),
        }, child);
        _ = new Kms.Alias(name, new Kms.AliasArgs { Name = $"alias/{name}", TargetKeyId = key.KeyId }, child);

        Arn = key.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["arn"] = Arn });
    }

    public Output<string> Arn { get; }

    /// <summary>The key policy: the owning account manages the key through IAM; shared accounts may only use it.</summary>
    public static string Policy(string ownAccount, IReadOnlyList<string> shareWith)
    {
        ArgumentNullException.ThrowIfNull(shareWith);
        var statements = new List<object>
        {
            new { Sid = "OwnAccount", Effect = "Allow", Principal = new { AWS = $"arn:aws:iam::{ownAccount}:root" }, Action = "kms:*", Resource = "*" },
        };
        if (shareWith.Count > 0)
        {
            var principals = shareWith.Select(a => $"arn:aws:iam::{a}:root").ToArray();
            statements.Add(new
            {
                Sid = "SharedUse",
                Effect = "Allow",
                Principal = new { AWS = principals },
                Action = new[] { "kms:Decrypt", "kms:DescribeKey", "kms:Encrypt", "kms:ReEncrypt*", "kms:GenerateDataKey*" },
                Resource = "*",
            });
            statements.Add(new
            {
                Sid = "SharedGrants",
                Effect = "Allow",
                Principal = new { AWS = principals },
                Action = new[] { "kms:CreateGrant" },
                Resource = "*",
                Condition = new { Bool = new Dictionary<string, bool> { ["kms:GrantIsForAWSResource"] = true } },
            });
        }

        return JsonSerializer.Serialize(new { Version = "2012-10-17", Statement = statements });
    }
}
