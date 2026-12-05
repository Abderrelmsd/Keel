using System.Collections.Immutable;
using System.Globalization;
using Keel.Aws;
using Pulumi.Testing;

namespace Keel.Tests;

/// <summary>The cache, backups, replication and alarms, checked on what they ask Pulumi to create.</summary>
public class OperationsComponentTests
{
    [Fact]
    public async Task The_cache_is_encrypted_in_transit_and_at_rest_and_admits_only_its_clients()
    {
        var resources = await Mocks.RunAsync(() => _ = new RedisCache("cache", new RedisCacheArgs
        {
            VpcId = "vpc-1",
            SubnetIds = new[] { "subnet-a", "subnet-b" },
            ClientSecurityGroupIds = new[] { "sg-app" },
        }));

        var cache = Assert.Single(Of(resources, "aws:elasticache/replicationGroup:ReplicationGroup")).Inputs;
        Assert.True((bool)cache["transitEncryptionEnabled"]);
        Assert.True((bool)cache["atRestEncryptionEnabled"]);
        Assert.Equal(1, Convert.ToInt32(cache["numCacheClusters"], CultureInfo.InvariantCulture));
        Assert.False((bool)cache["automaticFailoverEnabled"]);
        var group = Assert.Single(Of(resources, "aws:ec2/securityGroup:SecurityGroup")).Inputs;
        var ingress = (ImmutableDictionary<string, object>)Assert.Single((ImmutableArray<object>)group["ingress"]);
        Assert.Equal(["sg-app"], ((ImmutableArray<object>)ingress["securityGroups"]).Cast<string>());
        Assert.Equal(RedisCache.Port, Convert.ToInt32(ingress["fromPort"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Two_cache_nodes_fail_over_across_zones() =>
        Assert.True((bool)Assert.Single(Of(
            await Mocks.RunAsync(() => _ = new RedisCache("cache", new RedisCacheArgs
            {
                VpcId = "vpc-1",
                SubnetIds = new[] { "subnet-a", "subnet-b" },
                ClientSecurityGroupIds = new[] { "sg-app" },
                Nodes = 2,
            })),
            "aws:elasticache/replicationGroup:ReplicationGroup")).Inputs["multiAzEnabled"]);

    [Fact]
    public async Task A_backup_plan_runs_daily_keeps_35_days_copies_to_the_other_account_and_reports_failures()
    {
        var resources = await Mocks.RunAsync(() => _ = new BackupPlan("prod", new BackupPlanArgs
        {
            Resources = new[] { "arn:aws:rds:eu-central-1:1:cluster:db" },
            KmsKeyArn = "arn:aws:kms:eu-central-1:1:key/k",
            NotificationTopicArn = "arn:aws:sns:eu-central-1:1:alarms",
            CopyToVaultArn = "arn:aws:backup:eu-west-1:2:backup-vault:copies",
        }));

        var vault = Assert.Single(Of(resources, "aws:backup/vault:Vault")).Inputs;
        Assert.Equal("arn:aws:kms:eu-central-1:1:key/k", vault["kmsKeyArn"]);
        var rule = First(Assert.Single(Of(resources, "aws:backup/plan:Plan")).Inputs["rules"]);
        Assert.Equal("cron(0 2 * * ? *)", rule["schedule"]);
        Assert.Equal(35, Convert.ToInt32(((ImmutableDictionary<string, object>)rule["lifecycle"])["deleteAfter"], CultureInfo.InvariantCulture));
        var copy = First(rule["copyActions"]);
        Assert.Equal("arn:aws:backup:eu-west-1:2:backup-vault:copies", copy["destinationVaultArn"]);

        var selection = Assert.Single(Of(resources, "aws:backup/selection:Selection")).Inputs;
        Assert.Equal(["arn:aws:rds:eu-central-1:1:cluster:db"], ((ImmutableArray<object>)selection["resources"]).Cast<string>());
        var role = Assert.Single(Of(resources, "aws:iam/role:Role")).Inputs;
        Assert.Equal(Roles.Path, role["path"]);
        Assert.Contains("backup.amazonaws.com", (string)role["assumeRolePolicy"], StringComparison.Ordinal);

        var notifications = Assert.Single(Of(resources, "aws:backup/vaultNotifications:VaultNotifications")).Inputs;
        var events = ((ImmutableArray<object>)notifications["backupVaultEvents"]).Cast<string>().ToList();
        Assert.Contains("BACKUP_JOB_FAILED", events);
        Assert.Contains("COPY_JOB_FAILED", events);
    }

    [Fact]
    public async Task Without_a_destination_backups_stay_in_the_account_and_retention_has_a_floor()
    {
        var resources = await Mocks.RunAsync(() => _ = new BackupPlan("prod", new BackupPlanArgs
        {
            Resources = new[] { "arn:db" },
            KmsKeyArn = "arn:key",
            NotificationTopicArn = "arn:topic",
        }));
        var rule = First(Assert.Single(Of(resources, "aws:backup/plan:Plan")).Inputs["rules"]);
        Assert.False(rule.TryGetValue("copyActions", out var copies) && ((ImmutableArray<object>)copies).Length > 0);

        await Assert.ThrowsAnyAsync<Exception>(() => Mocks.RunAsync(() => _ = new BackupPlan("prod", new BackupPlanArgs
        {
            Resources = new[] { "arn:db" },
            KmsKeyArn = "arn:key",
            NotificationTopicArn = "arn:topic",
            RetentionDays = 1,
        })));
    }

    [Fact]
    public async Task A_bucket_replicates_to_another_region_after_versioning_and_its_role_writes_only_the_replica()
    {
        var resources = await Mocks.RunAsync(() =>
        {
            var files = new Bucket("files");
            var replica = new Bucket("files-replica", region: "eu-west-1");
            files.ReplicateTo(replica);
        });

        var buckets = Of(resources, "aws:s3/bucket:Bucket");
        Assert.Equal("eu-west-1", buckets.Single(b => b.Name == "files-replica").Inputs["region"]);
        Assert.False(buckets.Single(b => b.Name == "files").Inputs.ContainsKey("region"));
        var replication = Assert.Single(Of(resources, "aws:s3/bucketReplicationConfig:BucketReplicationConfig")).Inputs;
        var rule = First(replication["rules"]);
        Assert.Equal("Enabled", rule["status"]);
        Assert.Contains("files-replica", (string)((ImmutableDictionary<string, object>)rule["destination"])["bucket"], StringComparison.Ordinal);
        var policy = (string)Assert.Single(Of(resources, "aws:iam/rolePolicy:RolePolicy")).Inputs["policy"];
        Assert.Contains("s3:ReplicateObject", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("s3:*", policy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Alarms_mail_their_subscribers_on_alarm_and_recovery_and_aws_services_may_publish()
    {
        var resources = await Mocks.RunAsync(() =>
        {
            var alarms = new Alarms("prod", new AlarmsArgs { Emails = ["ops@example.com", "dev@example.com"] });
            alarms.Metric("api-5xx", "The API answers 5xx", "AWS/ApplicationELB", "HTTPCode_Target_5XX_Count", new() { ["LoadBalancer"] = "app/x/1" }, "Sum", AlarmWhen.Above, 10);
            alarms.Metric("api-latency", "p95 over 300 ms", "AWS/ApplicationELB", "TargetResponseTime", new() { ["LoadBalancer"] = "app/x/1" }, "p95", AlarmWhen.Above, 0.3);
        });

        Assert.Single(Of(resources, "aws:sns/topic:Topic"));
        Assert.Equal(["dev@example.com", "ops@example.com"], Of(resources, "aws:sns/topicSubscription:TopicSubscription").Select(s => (string)s.Inputs["endpoint"]).Order());
        var policy = (string)Assert.Single(Of(resources, "aws:sns/topicPolicy:TopicPolicy")).Inputs["policy"];
        Assert.Contains("backup.amazonaws.com", policy, StringComparison.Ordinal);

        var alarmsCreated = Of(resources, "aws:cloudwatch/metricAlarm:MetricAlarm");
        Assert.Equal(2, alarmsCreated.Count);
        Assert.All(alarmsCreated, a =>
        {
            Assert.Single((ImmutableArray<object>)a.Inputs["alarmActions"]);
            Assert.Single((ImmutableArray<object>)a.Inputs["okActions"]);
        });
        var latency = alarmsCreated.Single(a => a.Name == "prod-api-latency").Inputs;
        Assert.Equal("p95", latency["extendedStatistic"]);
        Assert.False(latency.ContainsKey("statistic"));
    }

    [Fact]
    public async Task Uptime_checks_probe_https_from_outside_and_alarm_in_us_east_1()
    {
        var resources = await Mocks.RunAsync(() =>
        {
            var alarms = new Alarms("prod", new AlarmsArgs { Emails = ["ops@example.com"] });
            alarms.Uptime("api", "api.example.com");
            alarms.Uptime("app", "app.example.com", "/");
        });

        var checks = Of(resources, "aws:route53/healthCheck:HealthCheck");
        Assert.Equal(2, checks.Count);
        Assert.All(checks, c => Assert.Equal("HTTPS", c.Inputs["type"]));
        Assert.Equal("/health", checks.Single(c => (string)c.Inputs["fqdn"] == "api.example.com").Inputs["resourcePath"]);

        var topics = Of(resources, "aws:sns/topic:Topic");
        Assert.Equal(2, topics.Count);
        Assert.Equal(Alarms.HealthCheckRegion, topics.Single(t => t.Name == "prod-uptime").Inputs["region"]);
        var up = Of(resources, "aws:cloudwatch/metricAlarm:MetricAlarm");
        Assert.Equal(2, up.Count);
        Assert.All(up, a =>
        {
            Assert.Equal(Alarms.HealthCheckRegion, a.Inputs["region"]);
            Assert.Equal("breaching", a.Inputs["treatMissingData"]);
        });
        Assert.Equal(2, Of(resources, "aws:sns/topicSubscription:TopicSubscription").Count);
    }

    [Fact]
    public async Task Alarms_need_someone_to_tell() =>
        await Assert.ThrowsAnyAsync<Exception>(() => Mocks.RunAsync(() => _ = new Alarms("prod", new AlarmsArgs { Emails = [] })));

    [Fact]
    public async Task Postgres_can_use_a_customer_managed_key()
    {
        var resources = await Mocks.RunAsync(() => _ = new PostgresCluster("db", new PostgresClusterArgs
        {
            VpcId = "vpc-1",
            SubnetIds = new[] { "subnet-a", "subnet-b" },
            ClientSecurityGroupIds = new[] { "sg-app" },
            KmsKeyArn = "arn:aws:kms:eu-central-1:1:key/k",
        }));

        Assert.Equal("arn:aws:kms:eu-central-1:1:key/k", Assert.Single(Of(resources, "aws:rds/cluster:Cluster")).Inputs["kmsKeyId"]);
    }

    [Fact]
    public async Task A_data_key_rotates_and_lets_the_backup_account_use_it_but_not_manage_it()
    {
        var resources = await Mocks.RunAsync(() => _ = new DataKey("data", new DataKeyArgs { ShareWithAccounts = ["210987654321"] }));

        var key = Assert.Single(Of(resources, "aws:kms/key:Key")).Inputs;
        Assert.True((bool)key["enableKeyRotation"]);
        using var policy = System.Text.Json.JsonDocument.Parse((string)key["policy"]);
        var statements = policy.RootElement.GetProperty("Statement").EnumerateArray().ToDictionary(s => s.GetProperty("Sid").GetString()!);
        Assert.Equal($"arn:aws:iam::{Mocks.Account}:root", statements["OwnAccount"].GetProperty("Principal").GetProperty("AWS").GetString());
        var shared = statements["SharedUse"];
        Assert.Equal(["arn:aws:iam::210987654321:root"], shared.GetProperty("Principal").GetProperty("AWS").EnumerateArray().Select(a => a.GetString()));
        Assert.DoesNotContain("kms:*", shared.GetProperty("Action").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(2, DataKey.Policy("1", []).Split("Sid").Length);
        await Assert.ThrowsAnyAsync<Exception>(() => Mocks.RunAsync(() => _ = new DataKey("data", new DataKeyArgs { ShareWithAccounts = ["12"] })));
    }

    private static List<MockResourceArgs> Of(IReadOnlyList<MockResourceArgs> resources, string type) => [.. resources.Where(r => r.Type == type)];

    private static ImmutableDictionary<string, object> First(object list) => (ImmutableDictionary<string, object>)((ImmutableArray<object>)list)[0];
}
