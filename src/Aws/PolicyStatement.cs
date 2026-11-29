namespace Keel.Aws;

/// <summary>An allow statement: <paramref name="Actions"/> on <paramref name="Resources"/> (ARNs, wildcards allowed).</summary>
public sealed record PolicyStatement(IReadOnlyList<string> Actions, IReadOnlyList<string> Resources);
