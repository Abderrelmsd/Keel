using Pulumi;

namespace Keel;

/// <summary>The tags every Keel resource carries: its name, and that Keel manages it.</summary>
internal static class Tags
{
    public static InputMap<string> Named(string name) => new()
    {
        ["Name"] = name,
        ["managed-by"] = "keel",
    };
}
