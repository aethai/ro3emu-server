using System.Net;
using Microsoft.Extensions.Configuration;
using Ro3Emu.Server;

namespace Ro3Emu.Tests;

public sealed class ServerOptionsTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void LoopbackPublicHostUsesLoopbackListener(string publicHost)
    {
        var options = new ServerOptions { PublicHost = publicHost };

        Assert.Equal(IPAddress.Loopback, options.ListenAddress());
    }

    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("invalid-host")]
    public void NonLoopbackOrInvalidPublicHostUsesWildcardListener(string publicHost)
    {
        var options = new ServerOptions { PublicHost = publicHost };

        Assert.Equal(IPAddress.Any, options.ListenAddress());
    }

    [Theory]
    [InlineData("127.0.0.1", "192.0.2.5")]
    [InlineData("127.0.0.1", "0.0.0.0")]
    [InlineData("203.0.113.7", "127.0.0.1")]
    [InlineData("127.0.0.1", "::")]
    public void ExplicitBindAddressOverridesPublicHost(string publicHost, string bindAddress)
    {
        var options = new ServerOptions { PublicHost = publicHost, BindAddress = bindAddress };

        Assert.Equal(IPAddress.Parse(bindAddress), options.ListenAddress());
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("203.0.113.7", "0.0.0.0")]
    public void EmptyBindAddressFallsBackToPublicHostRule(string publicHost, string expected)
    {
        var options = new ServerOptions { PublicHost = publicHost, BindAddress = "" };

        Assert.Equal(IPAddress.Parse(expected), options.ListenAddress());
    }

    // Retain the activities branch's interface/NAT cases under master's canonical BindAddress contract.
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("192.0.2.10")]
    public void ListenersUseTheConfiguredInterface(string host)
    {
        Assert.Equal(IPAddress.Parse(host), new ServerOptions { BindAddress = host }.ListenAddress());
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:0.0.0.0")]
    public void ExplicitWildcardBindAddressesArePreserved(string host)
    {
        Assert.Equal(IPAddress.Parse(host), new ServerOptions { BindAddress = host }.ListenAddress());
    }

    [Fact]
    public void NatAdvertisementDoesNotBindThePublicAddress()
    {
        var options = new ServerOptions { PublicHost = "203.0.113.10" };
        Assert.Equal(IPAddress.Any, options.ListenAddress());
        options.BindAddress = "192.0.2.10";
        Assert.Equal(IPAddress.Parse("192.0.2.10"), options.ListenAddress());
        Assert.Equal("203.0.113.10", options.PublicHost);
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("192.0.2.999")]
    [InlineData("127.0.0.1:5380")]
    public void InvalidExplicitBindAddressIsRejected(string bindAddress)
    {
        Assert.Throws<FormatException>(() => new ServerOptions { BindAddress = bindAddress }.ListenAddress());
    }

    [Theory] // #633: a meditation recovery below the original's or past 1000% stops the start
    [InlineData(99)]
    [InlineData(1001)]
    public void AMeditationRecoveryOutsideItsRangeIsRefused(int percent) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerHost.ResolveOptions([$"--Ro3Emu:MeditationRecoveryPercent={percent}"]));

    [Fact]
    public void MeditationRecoversAsTheOriginalByDefault()
    {
        Assert.Equal(100, new ServerOptions().MeditationRecoveryPercent);
        Assert.Equal(300, ServerHost.ResolveOptions(["--Ro3Emu:MeditationRecoveryPercent=300"]).MeditationRecoveryPercent);
    }

    [Fact]
    public void CollectionAfterPreloadRequiresAnExplicitOptIn()
    {
        var configuration = new ConfigurationManager();
        ShippedDefaults.AddTo(configuration);
        Assert.False(Assert.IsType<ServerOptions>(configuration.GetSection("Ro3Emu").Get<ServerOptions>()).CollectAfterPreload);
        configuration.AddCommandLine(["--Ro3Emu:CollectAfterPreload=true"]);
        Assert.True(Assert.IsType<ServerOptions>(configuration.GetSection("Ro3Emu").Get<ServerOptions>()).CollectAfterPreload);
        Assert.False(new ServerOptions().CollectAfterPreload);
    }

    [Fact]
    public void TheReleasedServerSplitsItsLoopUnlessTheOperatorSaysOtherwise()
    {
        static LoopOptions Loops(params string[] args)
        {
            var configuration = new ConfigurationManager();
            configuration.AddCommandLine(args);
            ShippedDefaults.AddTo(configuration);
            return configuration.GetSection("Ro3Emu").Get<ServerOptions>()!.Loops;
        }

        var shipped = Loops();
        Assert.InRange(shipped.MapLoops, 2, 8);
        Assert.True(shipped.Threads);
        var operatorChoice = Loops("--Ro3Emu:Loops:Threads=false", "--Ro3Emu:Loops:MapLoops=0");
        Assert.Equal(0, operatorChoice.MapLoops);
        Assert.False(operatorChoice.Threads);
        Assert.Equal(0, new ServerOptions().Loops.MapLoops); // the tests' hosts keep one thread
    }
}
