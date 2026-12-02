using System.Reflection;
using System.Text.RegularExpressions;

namespace WebSshTerminal.Infrastructure;

public static partial class BuildInfo
{
    public const string UnknownRevision = "0000000000000000000000000000000000000000";
    public const string UnknownVersion = "0.0.0-dev";

    private static readonly string? InformationalVersion =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    /// <summary>Commit de 40 caràcters injectat per SourceRevisionId; zeros en compilacions locals.</summary>
    public static string Revision { get; } = Resolve(InformationalVersion);

    /// <summary>Versió de la release (el tag sense «v», p. ex. 1.0.10); «0.0.0-dev» en compilacions locals.</summary>
    public static string Version { get; } = ResolveVersion(InformationalVersion);

    internal static string Resolve(string? informationalVersion)
    {
        var m = informationalVersion is null ? null : RevisionRegex().Match(informationalVersion);
        return m is { Success: true } ? m.Groups[1].Value.ToLowerInvariant() : UnknownRevision;
    }

    // La versió informativa és «<versió>+<commit>»: la versió és la part anterior a «+».
    internal static string ResolveVersion(string? informationalVersion)
    {
        var m = informationalVersion is null ? null : VersionRegex().Match(informationalVersion);
        return m is { Success: true } ? m.Groups[1].Value : UnknownVersion;
    }

    [GeneratedRegex(@"\+([0-9a-fA-F]{40})$")]
    private static partial Regex RevisionRegex();

    [GeneratedRegex(@"^(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)(?:\+|$)")]
    private static partial Regex VersionRegex();
}
