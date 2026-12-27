using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class InstalledBuildVersionTests
{
    private const string Commit = "8C5b7F4df66708dc229b100deeb7506585cc3bda";

    [Theory]
    [InlineData("1.0.0+")]
    [InlineData("1.0.0-rc.1+build.metadata.")]
    public void Reads_and_preserves_the_complete_commit(string prefix) =>
        Assert.Equal(Commit, InstalledBuildVersion.ReadCommit(prefix + Commit));

    [Theory]
    [InlineData(null)]
    [InlineData("1.0.0")]
    [InlineData("1.0.0." + Commit)]
    [InlineData("1.0.0+8C5b7F4")]
    [InlineData("1.0.0+8C5b7F4df66708dc229b100deeb7506585cc3bdg")]
    [InlineData("1.0.0+0000000000000000000000000000000000000000")]
    [InlineData("1.0.0+" + Commit + ".extra")]
    public void Unusable_build_metadata_has_no_commit(string? informationalVersion) =>
        Assert.Null(InstalledBuildVersion.ReadCommit(informationalVersion));
}
