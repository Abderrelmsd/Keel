using System.Text.Json;
using Pulumi;
using Iam = Pulumi.Aws.Iam;

namespace Keel.Aws;

/// <summary>What <see cref="GitHubDeployRole"/> builds.</summary>
public sealed class GitHubDeployRoleArgs
{
    /// <summary>The repository, as <c>owner/name</c>.</summary>
    public required string Repository { get; init; }

    /// <summary>
    /// Who may assume the role, as the token's subject after <c>repo:owner/name:</c>: a branch (<c>ref:refs/heads/main</c>,
    /// the default) or a GitHub environment (<c>environment:production</c>).
    /// </summary>
    public IReadOnlyList<string> Subjects { get; init; } = ["ref:refs/heads/main"];

    /// <summary>What a deployment may do, as a policy document.</summary>
    public required Input<string> Policy { get; init; }

    /// <summary>
    /// The account's GitHub OIDC provider, when it exists already (an account has one per URL); created when null.
    /// </summary>
    public Input<string>? ProviderArn { get; init; }
}

/// <summary>
/// The role GitHub Actions assumes through OIDC to deploy, so no AWS keys are stored anywhere: only the named repository's
/// named branches or environments get it, for an hour at a time.
/// </summary>
public sealed class GitHubDeployRole : ComponentResource
{
    public const string Issuer = "token.actions.githubusercontent.com";

    public GitHubDeployRole(string name, GitHubDeployRoleArgs args, ComponentResourceOptions? options = null)
        : base("keel:aws:GitHubDeployRole", name, options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Repository.Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
        {
            throw new ArgumentException("The repository is owner/name.", nameof(args));
        }

        if (args.Subjects.Count == 0 || args.Subjects.Any(s => s.Contains('*', StringComparison.Ordinal)))
        {
            throw new ArgumentException("Name the branches or environments exactly: no wildcards.", nameof(args));
        }

        var child = new CustomResourceOptions { Parent = this };
        var provider = args.ProviderArn ?? new Iam.OpenIdConnectProvider(name, new Iam.OpenIdConnectProviderArgs
        {
            Url = $"https://{Issuer}",
            ClientIdLists = { "sts.amazonaws.com" },
            Tags = Tags.Named(name),
        }, child).Arn;

        var subjects = args.Subjects.Select(s => $"repo:{args.Repository}:{s}").ToArray();
        var role = new Iam.Role(name, new Iam.RoleArgs
        {
            Path = Roles.DeployPath,
            MaxSessionDuration = 3600,
            AssumeRolePolicy = provider.ToOutput().Apply(arn => JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new
                    {
                        Effect = "Allow",
                        Principal = new { Federated = arn },
                        Action = "sts:AssumeRoleWithWebIdentity",
                        Condition = new Dictionary<string, Dictionary<string, object>>
                        {
                            ["StringEquals"] = new() { [$"{Issuer}:aud"] = "sts.amazonaws.com", [$"{Issuer}:sub"] = subjects },
                        },
                    },
                },
            })),
            Tags = Tags.Named(name),
        }, child);
        _ = new Iam.RolePolicy(name, new Iam.RolePolicyArgs { Role = role.Id, Policy = args.Policy }, child);

        RoleArn = role.Arn;
        RegisterOutputs(new Dictionary<string, object?> { ["roleArn"] = RoleArn });
    }

    /// <summary>For <c>aws-actions/configure-aws-credentials</c>' <c>role-to-assume</c>.</summary>
    public Output<string> RoleArn { get; }
}
