using System.Collections.Concurrent;
using System.Collections.Immutable;
using Pulumi;
using Pulumi.Testing;

namespace Keel.Tests;

/// <summary>
/// Pulumi's mock engine: every resource gets an id and echoes its inputs (plus the few outputs the components read), and the
/// two account lookups answer fixed values. <see cref="Resources"/> keeps what was created, for the assertions.
/// </summary>
internal sealed class Mocks : IMocks
{
    public const string Account = "123456789012";
    public const string Region = "eu-central-1";

    public ConcurrentBag<MockResourceArgs> Resources { get; } = [];

    public Task<(string? id, object state)> NewResourceAsync(MockResourceArgs args)
    {
        Resources.Add(args);
        var outputs = ImmutableDictionary.CreateBuilder<string, object>();
        outputs.AddRange(args.Inputs);
        var resourceName = args.Name ?? string.Empty;
        var id = $"{resourceName}-id";
        outputs["arn"] = $"arn:aws:mock:{Region}:{Account}:{args.Type}/{args.Name}";
        outputs["name"] = args.Inputs.TryGetValue("name", out var name) ? name : resourceName;
        if (args.Type == "aws:rds/cluster:Cluster")
        {
            outputs["endpoint"] = $"{args.Name}.cluster.mock";
            outputs["readerEndpoint"] = $"{args.Name}.cluster-ro.mock";
            outputs["clusterResourceId"] = "cluster-MOCK";
            outputs["masterUserSecrets"] = ImmutableArray.Create<object>(ImmutableDictionary<string, object>.Empty.Add("secretArn", "arn:aws:secretsmanager:mock:secret"));
        }

        if (args.Type == "aws:lb/loadBalancer:LoadBalancer")
        {
            outputs["dnsName"] = $"{args.Name}.elb.mock";
            outputs["arnSuffix"] = $"app/{args.Name}/0123456789abcdef";
        }

        if (args.Type == "aws:elasticache/replicationGroup:ReplicationGroup")
        {
            outputs["primaryEndpointAddress"] = $"master.{args.Name}.cache.mock";
        }

        if (args.Type == "aws:ecr/repository:Repository")
        {
            outputs["repositoryUrl"] = $"{Account}.dkr.ecr.{Region}.amazonaws.com/{args.Name}";
        }

        return Task.FromResult<(string?, object)>((id, outputs.ToImmutable()));
    }

    public Task<object> CallAsync(MockCallArgs args) => Task.FromResult<object>(args.Token switch
    {
        "aws:index/getCallerIdentity:getCallerIdentity" => ImmutableDictionary<string, object>.Empty
            .Add("accountId", Account).Add("arn", $"arn:aws:iam::{Account}:root").Add("userId", "mock").Add("id", Account),
        "aws:index/getRegion:getRegion" => ImmutableDictionary<string, object>.Empty
            .Add("region", Region).Add("name", Region).Add("id", Region).Add("endpoint", $"ec2.{Region}.amazonaws.com").Add("description", "Frankfurt"),
        _ => ImmutableDictionary<string, object>.Empty,
    });

    /// <summary>Runs <paramref name="build"/> as a program on the mocks and returns what it created.</summary>
    public static async Task<IReadOnlyList<MockResourceArgs>> RunAsync(Action build)
    {
        var mocks = new Mocks();
        await Deployment.TestAsync(mocks, new TestOptions { IsPreview = false, StackName = "test", ProjectName = "keel" }, () =>
        {
            build();
            return new Dictionary<string, object?>();
        });
        return [.. mocks.Resources];
    }
}
