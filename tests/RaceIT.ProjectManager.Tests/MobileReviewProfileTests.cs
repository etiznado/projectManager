using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using RaceIT.ProjectManager.Data;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class MobileReviewProfileTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("PrivateQa")]
    public void OtherEnvironmentsIgnoreMobileSettings(string environment)
    {
        Assert.Null(MobileReviewProfile.Load(environment, "RACEIT-DEV-01", Settings()));
    }

    [Fact]
    public void RequiresExplicitActivationOnTheDedicatedHost()
    {
        var config = Settings();
        Assert.Throws<InvalidOperationException>(() => Load(config, "another-host"));
        config["MobileReview:SyntheticDataOnly"] = "false";
        Assert.Throws<InvalidOperationException>(() => Load(config));
        config["MobileReview:Enabled"] = "false";
        Assert.Null(MobileReviewProfile.Load(MobileReviewProfile.EnvironmentName, "RACEIT-DEV-01", config));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("8.8.8.8")]
    [InlineData("::1")]
    public void RejectsNonPrivateListenerAddresses(string address)
    {
        var config = Settings();
        config["MobileReview:ListenIp"] = address;
        Assert.Throws<InvalidOperationException>(() => Load(config));
    }

    [Fact]
    public void AllowsOnlyThePinnedHttpsSocketEvenWithForwardingHeaders()
    {
        var profile = Load(Settings());
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Connection.LocalIpAddress = IPAddress.Parse("192.168.8.10");
        context.Connection.LocalPort = 5443;
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.168.8.20");
        Assert.True(profile.Allows(context));
        Assert.False(AuthenticationGate.SelectorEnabled(true, true, true, context.Connection.RemoteIpAddress,
            @"Server=(localdb)\RaceIT_PM_SyntheticQA;Database=RaceIT_PM_SyntheticQA"));

        context.Request.Scheme = "http";
        Assert.False(profile.Allows(context));
        context.Request.Scheme = "https";
        context.Connection.LocalPort = 5444;
        Assert.False(profile.Allows(context));
        context.Connection.LocalPort = 5443;
        context.Request.Headers["X-Forwarded-For"] = "192.168.8.20";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.8.21");
        Assert.False(profile.Allows(context));
        context.Connection.RemoteIpAddress = IPAddress.Parse("2001:db8::c0a8:814");
        Assert.False(profile.Allows(context));
    }

    [Fact]
    public void AcceptsOnlyActiveIdentityWithExactConfiguredIdAndSyntheticEmail()
    {
        var profile = Load(Settings());
        Assert.True(profile.Matches(new Person { Id = 2, Email = "qa-user@feat033.invalid" }));
        Assert.False(profile.Matches(new Person { Id = 2, Email = "actual@example.com" }));
        Assert.False(profile.Matches(new Person { Id = 3, Email = "qa-user@feat033.invalid" }));
        Assert.False(profile.Matches(new Person { Id = 2, Email = "qa-user@feat033.invalid", IsActive = false }));

        var config = Settings();
        config["MobileReview:Identities:2"] = "actual@example.com";
        Assert.Throws<InvalidOperationException>(() => Load(config));
    }

    [Fact]
    public async Task ChecksThePinnedSqlTargetBeforeSyncOrAsyncOpen()
    {
        var guard = MobileReviewProfile.ConnectionGuard();
        using var approved = new SqlConnection(MobileReviewProfile.ConnectionString + ";Application Name=EntityFramework");
        using var refused = new SqlConnection(MobileReviewProfile.ConnectionString.Replace("RaceIT_PM_FEAT033_Synthetic", "OtherCatalog"));
        var result = default(InterceptionResult);
        Assert.False(guard.ConnectionOpening(approved, null!, result).IsSuppressed);
        Assert.False((await guard.ConnectionOpeningAsync(approved, null!, result)).IsSuppressed);
        Assert.Throws<InvalidOperationException>(() => guard.ConnectionOpening(refused, null!, result));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await guard.ConnectionOpeningAsync(refused, null!, result));
    }

    [Fact]
    public async Task ListsAndResolvesOnlyAllowedActiveSyntheticRows()
    {
        var profile = Load(Settings());
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connection).Options;
        await using var db = new ProjectManagerDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.People.AddRange(
            new Person { Id = 2, Name = "Prueba", Email = "qa-user@feat033.invalid" },
            new Person { Id = 3, Name = "Otro", Email = "qa-other@feat033.invalid" });
        await db.SaveChangesAsync();

        Assert.Equal(2, Assert.Single(await profile.ListAsync(db, CancellationToken.None)).Id);
        Assert.Equal(2, (await profile.FindAsync(db, 2))?.Id);
        Assert.Null(await profile.FindAsync(db, 1));
        Assert.Null(await profile.FindAsync(db, 3));

        var person = await db.People.FindAsync(2);
        person!.Email = "changed@feat033.invalid";
        await db.SaveChangesAsync();
        Assert.Null(await profile.FindAsync(db, 2));
        Assert.Empty(await profile.ListAsync(db, CancellationToken.None));
    }

    private static MobileReviewProfile Load(IConfiguration config, string machine = "RACEIT-DEV-01") =>
        Assert.IsType<MobileReviewProfile>(MobileReviewProfile.Load(MobileReviewProfile.EnvironmentName, machine, config));

    private static IConfigurationRoot Settings() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["MobileReview:Enabled"] = "true",
            ["MobileReview:SyntheticDataOnly"] = "true",
            ["MobileReview:ListenIp"] = "192.168.8.10",
            ["MobileReview:ClientIp"] = "192.168.8.20",
            ["MobileReview:Port"] = "5443",
            ["MobileReview:CertificatePath"] = Path.GetFullPath("example.pfx"),
            ["MobileReview:Identities:2"] = "qa-user@feat033.invalid"
        }).Build();
}
