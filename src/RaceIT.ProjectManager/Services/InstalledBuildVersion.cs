using System.Reflection;

namespace RaceIT.ProjectManager.Services;

public static class InstalledBuildVersion
{
    private const int FullCommitLength = 40;
    private const int ShortCommitLength = 7;

    public static string? FullCommit { get; } = ReadCommit(typeof(InstalledBuildVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static string? ShortCommit => FullCommit?[..ShortCommitLength];

    public static string? ReadCommit(string? informationalVersion)
    {
        if (informationalVersion is null) return null;
        var metadataStart = informationalVersion.IndexOf('+');
        if (metadataStart < 0) return null;

        // The SDK appends SourceRevisionId after '+' or after existing dot-separated metadata.
        var commitStart = Math.Max(metadataStart, informationalVersion.LastIndexOf('.')) + 1;
        var commit = informationalVersion[commitStart..];
        return commit.Length == FullCommitLength && commit.All(char.IsAsciiHexDigit) && commit.Any(digit => digit != '0')
            ? commit
            : null;
    }
}
