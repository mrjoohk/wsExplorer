using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Deployment;

public sealed class DeploymentRulesTests
{
    [Theory]
    [InlineData("192.168.0.10", "192.168.0.10")]
    [InlineData("  10.0.0.1 ", "10.0.0.1")]
    [InlineData("0.0.0.0", "0.0.0.0")]
    [InlineData("fe80::1", "fe80::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("TEST-PC", "TEST-PC")]
    [InlineData("build_01", "build_01")]
    [InlineData("srv01.lab.local.", "srv01.lab.local")]
    public void ValidHostsAreAccepted(string input, string expected)
    {
        var result = DeploymentRules.ValidateHost(input);
        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("256.1.1.1")]
    [InlineData("192.168.0")]
    [InlineData("192.168.000.10")]
    [InlineData("1.2.3.4.5")]
    [InlineData(@"\\192.168.0.10")]
    [InlineData("192.168.0.10\\share")]
    [InlineData("http://server")]
    [InlineData("my pc")]
    [InlineData("-pc")]
    [InlineData("pc-")]
    [InlineData("a..b")]
    [InlineData("fe80::zz")]
    public void InvalidHostsAreRejected(string? input) => Assert.False(DeploymentRules.ValidateHost(input).IsSuccess);

    [Theory]
    [InlineData("deploy", "deploy", "")]
    [InlineData(@"deploy\app\bin", "deploy", @"app\bin")]
    [InlineData("deploy/app/", "deploy", "app")]
    [InlineData(@" D$\work ", "D$", "work")]
    public void DestinationSplitsShareAndSubPath(string input, string share, string sub)
    {
        var result = DeploymentRules.ValidateDestination(input);
        Assert.True(result.IsSuccess);
        Assert.Equal(share, result.Value!.Share);
        Assert.Equal(sub, result.Value.SubPath);
        Assert.Equal(share.EndsWith('$'), result.Value.IsAdminShare);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\\host\share")]
    [InlineData(@"\share")]
    [InlineData(@"C:\deploy")]
    [InlineData(@"deploy\..\other")]
    [InlineData(@"deploy\.\app")]
    [InlineData(@"deploy\\app")]
    [InlineData(@"deploy\a*b")]
    [InlineData(@"deploy\CON")]
    [InlineData(@"deploy\name.")]
    public void InvalidDestinationsAreRejected(string? input) => Assert.False(DeploymentRules.ValidateDestination(input).IsSuccess);

    [Fact]
    public void UncPathsUseHostShareAndSubPath()
    {
        var destination = DeploymentRules.ValidateDestination(@"deploy\app").Value!;
        Assert.Equal(@"\\192.168.0.10\deploy", DeploymentRules.ShareUnc("192.168.0.10", destination));
        Assert.Equal(@"\\192.168.0.10\deploy\app", DeploymentRules.DestinationUnc("192.168.0.10", destination));
        Assert.Equal(@"\\fe80--1s4.ipv6-literal.net\deploy\app", DeploymentRules.DestinationUnc("fe80::1%4", destination));
        Assert.Equal(@"\\pc\deploy", DeploymentRules.DestinationUnc("pc", DeploymentRules.ValidateDestination("deploy").Value!));
    }

    [Fact]
    public void TargetOverrideWinsOverProfileDestination()
    {
        var profile = new DeployProfile(Guid.NewGuid(), "p", 1, DeployProfile.SmbProtocol, [], [], @"deploy\app", "", new());
        Assert.Equal(@"deploy\app", DeploymentRules.DestinationFor(profile, new(Guid.NewGuid(), "pc")).Value!.RelativePath);
        Assert.Equal(@"other\x", DeploymentRules.DestinationFor(profile, new(Guid.NewGuid(), "pc", DestinationOverride: @"other\x")).Value!.RelativePath);
        Assert.Equal(@"deploy\app", DeploymentRules.DestinationFor(profile, new(Guid.NewGuid(), "pc", DestinationOverride: "  ")).Value!.RelativePath);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 2)]
    [InlineData(9, 4)]
    public void ParallelTargetsAreClamped(int value, int expected) => Assert.Equal(expected, DeploymentRules.ClampParallelTargets(value));
}
