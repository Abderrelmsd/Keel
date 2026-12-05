using System.Text.Json;
using Pulumi;
using CloudWatch = Pulumi.Aws.CloudWatch;
using Route53 = Pulumi.Aws.Route53;
using Sns = Pulumi.Aws.Sns;

namespace Keel.Aws;

/// <summary>What <see cref="Alarms"/> sends and to whom.</summary>
public sealed class AlarmsArgs
{
    /// <summary>The addresses alarms are e-mailed to; each confirms its subscription from the first message AWS sends.</summary>
    public required IReadOnlyList<string> Emails { get; init; }
}

/// <summary>The comparison an <see cref="Alarms.Metric"/> alarm makes against its threshold.</summary>
public enum AlarmWhen
{
    Above,
    Below,
}

/// <summary>
/// An alarm topic with e-mail subscribers, CloudWatch metric alarms that notify it (on alarm and on recovery), and uptime checks
/// from outside AWS: Route 53 health checks probe a public address from several regions and alarm in us-east-1, where their
/// metrics live, through a second topic with the same subscribers. Other AWS services (AWS Backup) may publish to the topic.
/// </summary>
public sealed class Alarms : ComponentResource
{
    /// <summary>Route 53 health-check metrics exist only in this region.</summary>
    public const string HealthCheckRegion = "us-east-1";

    private readonly string _name;
    private readonly AlarmsArgs _args;
    private Sns.Topic? _uptimeTopic;

    public Alarms(string name, AlarmsArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:Alarms", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Emails.Count == 0)
        {
            throw new ArgumentException("Alarms go to at least one address.", nameof(args));
        }

        _name = name;
        _args = args;
        var topic = Topic(name, region: null);
        TopicArn = topic.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["topicArn"] = TopicArn });
    }

    /// <summary>The topic alarms notify, in the stack's region.</summary>
    public Output<string> TopicArn { get; }

    /// <summary>
    /// Alarms when <paramref name="statistic"/> of a metric stays <paramref name="when"/> <paramref name="threshold"/> for
    /// <paramref name="periods"/> consecutive periods of <paramref name="periodSeconds"/>. Missing data counts as fine.
    /// <paramref name="statistic"/> is a statistic (Sum, Average, Maximum) or a percentile (p95).
    /// </summary>
    public void Metric(
        string name,
        string description,
        string metricNamespace,
        string metricName,
        InputMap<string> dimensions,
        string statistic,
        AlarmWhen when,
        double threshold,
        int periodSeconds = 300,
        int periods = 2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statistic);
        var percentile = statistic.StartsWith('p');
        _ = new CloudWatch.MetricAlarm($"{_name}-{name}", new CloudWatch.MetricAlarmArgs
        {
            AlarmDescription = description,
            Namespace = metricNamespace,
            MetricName = metricName,
            Dimensions = dimensions,
            Statistic = percentile ? null! : statistic,
            ExtendedStatistic = percentile ? statistic : null!,
            ComparisonOperator = when == AlarmWhen.Above ? "GreaterThanThreshold" : "LessThanThreshold",
            Threshold = threshold,
            Period = periodSeconds,
            EvaluationPeriods = periods,
            TreatMissingData = "notBreaching",
            AlarmActions = { TopicArn },
            OkActions = { TopicArn },
            Tags = Tags.Named($"{_name}-{name}"),
        }, new CustomResourceOptions { Parent = this });
    }

    /// <summary>
    /// Probes <c>https://<paramref name="host"/><paramref name="path"/></c> every 30 seconds from several regions and alarms
    /// when it fails three checks in a row (a non-2xx/3xx answer or no answer within four seconds).
    /// </summary>
    public void Uptime(string name, string host, string path = "/health")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (!path.StartsWith('/'))
        {
            throw new ArgumentException("The path starts with '/'.", nameof(path));
        }

        var child = new CustomResourceOptions { Parent = this };
        var check = new Route53.HealthCheck($"{_name}-{name}", new Route53.HealthCheckArgs
        {
            Type = "HTTPS",
            Fqdn = host,
            Port = 443,
            ResourcePath = path,
            EnableSni = true,
            RequestInterval = 30,
            FailureThreshold = 3,
            MeasureLatency = true,
            Tags = Tags.Named($"{_name}-{name}"),
        }, child);

        _uptimeTopic ??= Topic($"{_name}-uptime", HealthCheckRegion);
        _ = new CloudWatch.MetricAlarm($"{_name}-{name}-up", new CloudWatch.MetricAlarmArgs
        {
            Region = HealthCheckRegion,
            AlarmDescription = $"{host}{path} is not answering",
            Namespace = "AWS/Route53",
            MetricName = "HealthCheckStatus",
            Dimensions = { ["HealthCheckId"] = check.Id },
            Statistic = "Minimum",
            ComparisonOperator = "LessThanThreshold",
            Threshold = 1,
            Period = 60,
            EvaluationPeriods = 2,
            TreatMissingData = "breaching",
            AlarmActions = { _uptimeTopic.Arn },
            OkActions = { _uptimeTopic.Arn },
            Tags = Tags.Named($"{_name}-{name}-up"),
        }, child);
    }

    private Sns.Topic Topic(string name, string? region)
    {
        var child = new CustomResourceOptions { Parent = this };
        var topic = new Sns.Topic(name, new Sns.TopicArgs { Region = region!, Tags = Tags.Named(name) }, child);
        _ = new Sns.TopicPolicy(name, new Sns.TopicPolicyArgs
        {
            Region = region!,
            Arn = topic.Arn,
            Policy = topic.Arn.Apply(arn => JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new
                    {
                        Sid = "AwsServicesPublish",
                        Effect = "Allow",
                        Principal = new { Service = new[] { "cloudwatch.amazonaws.com", "backup.amazonaws.com" } },
                        Action = "SNS:Publish",
                        Resource = arn,
                    },
                },
            })),
        }, child);
        for (var i = 0; i < _args.Emails.Count; i++)
        {
            _ = new Sns.TopicSubscription($"{name}-{i}", new Sns.TopicSubscriptionArgs
            {
                Region = region!,
                Topic = topic.Arn,
                Protocol = "email",
                Endpoint = _args.Emails[i],
            }, child);
        }

        return topic;
    }
}
