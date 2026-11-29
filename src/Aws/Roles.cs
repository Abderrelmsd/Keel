namespace Keel.Aws;

/// <summary>Where Keel's IAM roles live, so a deploy role can be allowed to manage them and nothing else.</summary>
public static class Roles
{
    /// <summary>The IAM path of every role Keel creates (<c>arn:aws:iam::…:role/keel/…</c>).</summary>
    public const string Path = "/keel/";

    /// <summary>
    /// The deploy role's own path, outside <see cref="Path"/>: a deployment that may manage Keel's roles cannot change the role
    /// it runs as. Create it from a separate stack that people run, never from the one CI deploys.
    /// </summary>
    public const string DeployPath = "/keel-deploy/";
}
