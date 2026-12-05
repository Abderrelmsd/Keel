using Pulumi;
using Backup = Pulumi.Aws.Backup;
using Iam = Pulumi.Aws.Iam;

namespace Keel.Aws;

/// <summary>What <see cref="BackupPlan"/> backs up, where it keeps the copies and whom it tells about failures.</summary>
public sealed class BackupPlanArgs
{
    /// <summary>The ARNs of what is backed up (an Aurora cluster, a bucket, …).</summary>
    public required InputList<string> Resources { get; init; }

    /// <summary>
    /// A customer-managed key for the vault. Cross-account copies of encrypted databases need one, and the destination account
    /// must be allowed to use the database's key (the key policy, outside this component).
    /// </summary>
    public required Input<string> KmsKeyArn { get; init; }

    /// <summary>A topic told about failed backups, copies and restores (an <see cref="Alarms"/> topic).</summary>
    public required Input<string> NotificationTopicArn { get; init; }

    /// <summary>When the daily backup starts, as a cron expression in UTC.</summary>
    public string Schedule { get; init; } = "cron(0 2 * * ? *)";

    public int RetentionDays { get; init; } = 35;

    /// <summary>
    /// A vault in another account and region that receives a copy of every backup; left out, backups stay in this account. The
    /// two accounts are in one AWS Organization with cross-account backup on, and the destination vault's access policy lets this
    /// account copy into it.
    /// </summary>
    public Input<string>? CopyToVaultArn { get; init; }

    public int CopyRetentionDays { get; init; } = 35;
}

/// <summary>
/// AWS Backup for the named resources: a vault encrypted with a customer-managed key, a daily backup kept
/// <see cref="BackupPlanArgs.RetentionDays"/>, an optional copy to a vault in another account, a role that may back up and
/// restore only through AWS Backup, and notifications when a backup, copy or restore fails.
/// </summary>
public sealed class BackupPlan : ComponentResource
{
    /// <summary>The vault events sent to the notification topic.</summary>
    public static readonly IReadOnlyList<string> NotifiedEvents = ["BACKUP_JOB_FAILED", "COPY_JOB_FAILED", "RESTORE_JOB_FAILED", "S3_BACKUP_OBJECT_FAILED", "S3_RESTORE_OBJECT_FAILED"];

    private static readonly string[] ManagedPolicies =
    [
        "arn:aws:iam::aws:policy/service-role/AWSBackupServiceRolePolicyForBackup",
        "arn:aws:iam::aws:policy/service-role/AWSBackupServiceRolePolicyForRestores",
        "arn:aws:iam::aws:policy/AWSBackupServiceRolePolicyForS3Backup",
        "arn:aws:iam::aws:policy/AWSBackupServiceRolePolicyForS3Restore",
    ];

    public BackupPlan(string name, BackupPlanArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:BackupPlan", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.RetentionDays < 7 || args.CopyRetentionDays < 7)
        {
            throw new ArgumentException("Backups are kept at least seven days.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var vault = new Backup.Vault(name, new Backup.VaultArgs { KmsKeyArn = args.KmsKeyArn, Tags = Tags.Named(name) }, child);

        var rule = new Backup.Inputs.PlanRuleArgs
        {
            RuleName = "daily",
            TargetVaultName = vault.Name,
            Schedule = args.Schedule,
            StartWindow = 60,
            CompletionWindow = 480,
            Lifecycle = new Backup.Inputs.PlanRuleLifecycleArgs { DeleteAfter = args.RetentionDays },
            RecoveryPointTags = Tags.Named(name),
        };
        if (args.CopyToVaultArn is not null)
        {
            rule.CopyActions.Add(new Backup.Inputs.PlanRuleCopyActionArgs
            {
                DestinationVaultArn = args.CopyToVaultArn,
                Lifecycle = new Backup.Inputs.PlanRuleCopyActionLifecycleArgs { DeleteAfter = args.CopyRetentionDays },
            });
        }

        var plan = new Backup.Plan(name, new Backup.PlanArgs { Rules = { rule }, Tags = Tags.Named(name) }, child);

        var role = new Iam.Role($"{name}-backup", new Iam.RoleArgs
        {
            Path = Roles.Path,
            AssumeRolePolicy = Policies.AssumedBy("backup.amazonaws.com"),
            Tags = Tags.Named($"{name}-backup"),
        }, child);
        for (var i = 0; i < ManagedPolicies.Length; i++)
        {
            _ = new Iam.RolePolicyAttachment($"{name}-backup-{i}", new Iam.RolePolicyAttachmentArgs { Role = role.Name, PolicyArn = ManagedPolicies[i] }, child);
        }

        _ = new Backup.Selection(name, new Backup.SelectionArgs
        {
            PlanId = plan.Id,
            IamRoleArn = role.Arn,
            Resources = args.Resources,
        }, child);

        _ = new Backup.VaultNotifications(name, new Backup.VaultNotificationsArgs
        {
            BackupVaultName = vault.Name,
            SnsTopicArn = args.NotificationTopicArn,
            BackupVaultEvents = NotifiedEvents.ToList(),
        }, child);

        VaultArn = vault.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["vaultArn"] = VaultArn });
    }

    public Output<string> VaultArn { get; }
}
