using System.Collections.Immutable;
using System.Text.Json;
using Keel.Aws;
using Pulumi;
using Pulumi.Testing;

namespace Keel.Tests;

/// <summary>The secure defaults of the AWS components, checked on what they ask Pulumi to create.</summary>
public class AwsComponentTests
{
    private static readonly string[] Zones = ["eu-central-1a", "eu-central-1b"];

    [Fact]
    public async Task A_network_keeps_every_subnet_without_public_addresses_and_sends_private_traffic_through_one_nat()
    {
        var resources = await Mocks.RunAsync(() => _ = new Network("net", new NetworkArgs { Zones = Zones, Region = Mocks.Region }));

        var subnets = Of(resources, "aws:ec2/subnet:Subnet");
        Assert.Equal(4, subnets.Count);
        Assert.All(subnets, s => Assert.False((bool)s.Inputs["mapPublicIpOnLaunch"]));
        Assert.Equal(["10.40.0.0/20", "10.40.16.0/20", "10.40.32.0/20", "10.40.48.0/20"], subnets.Select(s => (string)s.Inputs["cidrBlock"]).Order());
        Assert.Single(Of(resources, "aws:ec2/natGateway:NatGateway"));
        var endpoint = Assert.Single(Of(resources, "aws:ec2/vpcEndpoint:VpcEndpoint"));
        Assert.Equal("com.amazonaws.eu-central-1.s3", endpoint.Inputs["serviceName"]);
        Assert.Equal("Gateway", endpoint.Inputs["vpcEndpointType"]);
    }

    [Fact]
    public async Task A_network_needs_two_zones_and_at_most_one_nat_per_zone()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => Mocks.RunAsync(() => _ = new Network("net", new NetworkArgs { Zones = ["eu-central-1a"], Region = Mocks.Region })));
        await Assert.ThrowsAnyAsync<Exception>(() => Mocks.RunAsync(() => _ = new Network("net", new NetworkArgs { Zones = Zones, Region = Mocks.Region, NatGateways = 3 })));
    }

    [Fact]
    public async Task The_deploy_role_refuses_wildcard_subjects() =>
        await Assert.ThrowsAnyAsync<Exception>(() => Mocks.RunAsync(() => _ = new GitHubDeployRole("deploy", new GitHubDeployRoleArgs
        {
            Repository = "example-org/myapp",
            Subjects = ["ref:refs/heads/*"],
            Policy = "{}",
        })));

    [Fact]
    public async Task Postgres_is_encrypted_private_iam_authenticated_with_an_aws_kept_password_and_pauses_at_zero()
    {
        var resources = await Mocks.RunAsync(() => _ = new PostgresCluster("db", new PostgresClusterArgs
        {
            VpcId = "vpc-1",
            SubnetIds = new[] { "subnet-a", "subnet-b" },
            ClientSecurityGroupIds = new[] { "sg-app" },
            MinCapacity = 0,
            Protect = false,
        }));

        var cluster = Assert.Single(Of(resources, "aws:rds/cluster:Cluster")).Inputs;
        Assert.True((bool)cluster["storageEncrypted"]);
        Assert.True((bool)cluster["manageMasterUserPassword"]);
        Assert.True((bool)cluster["iamDatabaseAuthenticationEnabled"]);
        Assert.False(cluster.ContainsKey("masterPassword"));
        var scaling = (ImmutableDictionary<string, object>)cluster["serverlessv2ScalingConfiguration"];
        Assert.Equal(0d, Convert.ToDouble(scaling["minCapacity"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(600, Convert.ToInt32(scaling["secondsUntilAutoPause"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.All(Of(resources, "aws:rds/clusterInstance:ClusterInstance"), i => Assert.False((bool)i.Inputs["publiclyAccessible"]));

        var group = Assert.Single(Of(resources, "aws:ec2/securityGroup:SecurityGroup")).Inputs;
        var rule = Assert.Single((ImmutableArray<object>)group["ingress"]);
        var ingress = (ImmutableDictionary<string, object>)rule;
        Assert.Equal(["sg-app"], ((ImmutableArray<object>)ingress["securityGroups"]).Cast<string>());
        Assert.False(ingress.ContainsKey("cidrBlocks") && ((ImmutableArray<object>)ingress["cidrBlocks"]).Length > 0);
    }

    [Fact]
    public async Task A_protected_cluster_keeps_deletion_protection_and_a_final_snapshot()
    {
        var resources = await Mocks.RunAsync(() => _ = new PostgresCluster("db", new PostgresClusterArgs
        {
            VpcId = "vpc-1",
            SubnetIds = new[] { "subnet-a", "subnet-b" },
            ClientSecurityGroupIds = new[] { "sg-app" },
        }));

        var cluster = Assert.Single(Of(resources, "aws:rds/cluster:Cluster")).Inputs;
        Assert.True((bool)cluster["deletionProtection"]);
        Assert.False((bool)cluster["skipFinalSnapshot"]);
        Assert.Equal("db-final", cluster["finalSnapshotIdentifier"]);
    }

    [Fact]
    public async Task The_load_balancer_admits_only_cloudflare_serves_tls_and_redirects_http()
    {
        var resources = await Mocks.RunAsync(() =>
        {
            var balancer = new PublicLoadBalancer("front", new PublicLoadBalancerArgs { VpcId = "vpc-1", SubnetIds = new[] { "subnet-a", "subnet-b" }, CertificateArn = "arn:cert" });
            balancer.Route("api", ["api.staging.example"], 8080, "/health");
        });

        var group = Assert.Single(Of(resources, "aws:ec2/securityGroup:SecurityGroup")).Inputs;
        foreach (ImmutableDictionary<string, object> rule in ((ImmutableArray<object>)group["ingress"]).Cast<ImmutableDictionary<string, object>>())
        {
            Assert.Equal(Cloudflare.Ipv4, ((ImmutableArray<object>)rule["cidrBlocks"]).Cast<string>());
            Assert.Equal(Cloudflare.Ipv6, ((ImmutableArray<object>)rule["ipv6CidrBlocks"]).Cast<string>());
        }

        var listeners = Of(resources, "aws:lb/listener:Listener").ToDictionary(l => Convert.ToInt32(l.Inputs["port"], System.Globalization.CultureInfo.InvariantCulture), l => l.Inputs);
        Assert.Equal("redirect", First(listeners[80]["defaultActions"])["type"]);
        Assert.Equal("HTTPS", listeners[443]["protocol"]);
        Assert.StartsWith("ELBSecurityPolicy-TLS13", (string)listeners[443]["sslPolicy"]);
        Assert.Equal("404", ((ImmutableDictionary<string, object>)First(listeners[443]["defaultActions"])["fixedResponse"])["statusCode"]);
        Assert.True((bool)Assert.Single(Of(resources, "aws:lb/loadBalancer:LoadBalancer")).Inputs["dropInvalidHeaderFields"]);

        var route = Assert.Single(Of(resources, "aws:lb/listenerRule:ListenerRule")).Inputs;
        var hosts = (ImmutableDictionary<string, object>)First(route["conditions"])["hostHeader"];
        Assert.Equal(["api.staging.example"], ((ImmutableArray<object>)hosts["values"]).Cast<string>());
    }

    [Fact]
    public async Task A_service_runs_in_private_subnets_rolls_back_failed_deployments_and_admits_only_the_named_groups()
    {
        var resources = await Mocks.RunAsync(() =>
        {
            var cluster = new ContainerCluster("apps", new ContainerClusterArgs { VpcId = "vpc-1", DiscoveryDomain = "staging.internal", ParameterPath = "/myapp/staging/" });
            var task = new ContainerTask("api", new ContainerTaskArgs
            {
                Cluster = cluster,
                Image = "repo/api:1",
                Port = 8080,
                Environment = new Dictionary<string, Input<string>> { ["ASPNETCORE_ENVIRONMENT"] = "Staging" },
                Parameters = new Dictionary<string, string> { ["ConnectionStrings__directory"] = "connection-directory" },
            });
            _ = new ContainerService("api", new ContainerServiceArgs
            {
                Task = task,
                VpcId = "vpc-1",
                SubnetIds = new[] { "subnet-a" },
                AllowFromSecurityGroupIds = ["sg-front"],
                TargetGroupArn = "arn:tg",
            });
        });

        var service = Assert.Single(Of(resources, "aws:ecs/service:Service")).Inputs;
        Assert.False((bool)((ImmutableDictionary<string, object>)service["networkConfiguration"])["assignPublicIp"]);
        var breaker = (ImmutableDictionary<string, object>)service["deploymentCircuitBreaker"];
        Assert.True((bool)breaker["enable"]);
        Assert.True((bool)breaker["rollback"]);
        Assert.False((bool)service["enableExecuteCommand"]);

        var rule = Assert.Single(Of(resources, "aws:ec2/securityGroupRule:SecurityGroupRule")).Inputs;
        Assert.Equal("sg-front", rule["sourceSecurityGroupId"]);
        Assert.Equal(8080, Convert.ToInt32(rule["fromPort"], System.Globalization.CultureInfo.InvariantCulture));

        var task = Assert.Single(Of(resources, "aws:ecs/taskDefinition:TaskDefinition")).Inputs;
        using var containers = JsonDocument.Parse((string)task["containerDefinitions"]);
        var container = containers.RootElement[0];
        Assert.False(container.GetProperty("privileged").GetBoolean());
        Assert.Equal("arn:aws:ssm:eu-central-1:123456789012:parameter/myapp/staging/connection-directory", container.GetProperty("secrets")[0].GetProperty("valueFrom").GetString());
        Assert.Equal("ARM64", ((ImmutableDictionary<string, object>)task["runtimePlatform"])["cpuArchitecture"]);

        // The execution role reads parameters below the cluster's path only.
        var policies = Of(resources, "aws:iam/rolePolicy:RolePolicy").Select(p => (string)p.Inputs["policy"]).ToList();
        Assert.Contains(policies, p => p.Contains("parameter/myapp/staging/*", StringComparison.Ordinal));

        // Every role sits under Keel's path, where a deploy role may manage roles.
        Assert.All(Of(resources, "aws:iam/role:Role"), r => Assert.Equal(Roles.Path, r.Inputs["path"]));
    }

    [Fact]
    public async Task A_bucket_blocks_public_access_versions_objects_and_requires_tls()
    {
        var resources = await Mocks.RunAsync(() => _ = new Bucket("documents"));

        var block = Assert.Single(Of(resources, "aws:s3/bucketPublicAccessBlock:BucketPublicAccessBlock")).Inputs;
        Assert.All(new[] { "blockPublicAcls", "blockPublicPolicy", "ignorePublicAcls", "restrictPublicBuckets" }, k => Assert.True((bool)block[k]));
        var versioning = (ImmutableDictionary<string, object>)Assert.Single(Of(resources, "aws:s3/bucketVersioning:BucketVersioning")).Inputs["versioningConfiguration"];
        Assert.Equal("Enabled", versioning["status"]);
        Assert.Contains("aws:SecureTransport", (string)Assert.Single(Of(resources, "aws:s3/bucketPolicy:BucketPolicy")).Inputs["policy"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_registry_keeps_tags_immutable_and_scans_images()
    {
        var resources = await Mocks.RunAsync(() => _ = new ContainerRegistry("myapp-api"));

        var repository = Assert.Single(Of(resources, "aws:ecr/repository:Repository")).Inputs;
        Assert.Equal("IMMUTABLE", repository["imageTagMutability"]);
        Assert.True((bool)((ImmutableDictionary<string, object>)repository["imageScanningConfiguration"])["scanOnPush"]);
    }

    [Fact]
    public async Task The_deploy_role_trusts_only_the_named_repository_and_branch()
    {
        var resources = await Mocks.RunAsync(() => _ = new GitHubDeployRole("deploy", new GitHubDeployRoleArgs
        {
            Repository = "example-org/myapp",
            Policy = Policies.Allow(new PolicyStatement(["ecs:UpdateService"], ["*"])),
        }));

        var role = Of(resources, "aws:iam/role:Role").Single().Inputs;
        using var trust = JsonDocument.Parse((string)role["assumeRolePolicy"]);
        var condition = trust.RootElement.GetProperty("Statement")[0].GetProperty("Condition").GetProperty("StringEquals");
        Assert.Equal("sts.amazonaws.com", condition.GetProperty("token.actions.githubusercontent.com:aud").GetString());
        Assert.Equal(["repo:example-org/myapp:ref:refs/heads/main"], condition.GetProperty("token.actions.githubusercontent.com:sub").EnumerateArray().Select(e => e.GetString()));
        Assert.Single(Of(resources, "aws:iam/openIdConnectProvider:OpenIdConnectProvider"));
        Assert.Equal(Roles.DeployPath, role["path"]);
    }

    [Theory]
    [InlineData("10.40.0.0/16", 0, "10.40.0.0/20")]
    [InlineData("10.40.0.0/16", 3, "10.40.48.0/20")]
    [InlineData("10.40.0.0/16", 15, "10.40.240.0/20")]
    [InlineData("172.16.0.0/12", 1, "172.16.16.0/20")]
    public void Subnets_are_the_nth_slash_20(string block, int index, string expected) => Assert.Equal(expected, Cidr.Subnet(block, index));

    [Fact]
    public void A_block_holds_only_so_many_subnets() => Assert.Throws<ArgumentOutOfRangeException>(() => Cidr.Subnet("10.40.0.0/16", 16));

    private static List<MockResourceArgs> Of(IReadOnlyList<MockResourceArgs> resources, string type) => [.. resources.Where(r => r.Type == type)];

    private static ImmutableDictionary<string, object> First(object list) => (ImmutableDictionary<string, object>)((ImmutableArray<object>)list)[0];
}
