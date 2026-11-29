using System.Text.Json;

namespace Keel.Aws;

/// <summary>IAM policy documents as JSON.</summary>
public static class Policies
{
    /// <summary>A trust policy that lets <paramref name="service"/> (for example <c>ecs-tasks.amazonaws.com</c>) assume the role.</summary>
    public static string AssumedBy(string service) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new[]
        {
            new { Effect = "Allow", Principal = new { Service = service }, Action = "sts:AssumeRole" },
        },
    });

    /// <summary>A policy of allow statements, each actions on resources.</summary>
    public static string Allow(params PolicyStatement[] statements) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = statements.Select(s => new { Effect = "Allow", Action = s.Actions, Resource = s.Resources }).ToArray(),
    });
}
