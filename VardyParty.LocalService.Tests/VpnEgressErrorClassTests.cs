using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 56: the forced-family probe could not tell a definitive "this host has no address in that family" from a timeout or a 5xx,
/// so every not-found answer was re-read on the short retry TTL. A definitive answer (no DNS answer, no route, refused) is now kept for
/// the whole baseline; a transient one is still re-read after <see cref="VpnEgressGuard.OtherFamilyRetryTtl"/>.
/// Not pinned: a connect timeout against a black-holed IPv6 route (a timeout is transient by this rule, so that host still pays the
/// bounded 8 s once per retry TTL) and a real DNS answer without records for a family (the resolver is the machine's).
/// </summary>
public sealed class VpnEgressErrorClassTests
{
    private const string Proxy = "http://127.0.0.1:3128";
    private const string HostV4Ip = "198.51.100.7";
    private const string HostV6Ip = "2001:db8:aaaa::7";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    // Unit
    [Theory]
    [InlineData(SocketError.HostNotFound, true)]
    [InlineData(SocketError.NoData, true)]
    [InlineData(SocketError.NetworkUnreachable, true)]
    [InlineData(SocketError.HostUnreachable, true)]
    [InlineData(SocketError.ConnectionRefused, true)]
    [InlineData(SocketError.AddressFamilyNotSupported, true)]
    [InlineData(SocketError.AddressNotAvailable, true)]
    [InlineData(SocketError.TimedOut, false)]
    [InlineData(SocketError.ConnectionReset, false)]
    [InlineData(SocketError.TryAgain, false)]
    public void IsNoAddressInFamily_ClassifiesTheSocketError_EvenWhenWrappedByTheHttpStack(SocketError error, bool expected)
    {
        // Arrange
        var wrapped = new HttpRequestException("connect failed", new SocketException((int)error));

        // Act
        var bare = HttpVpnSelfTestProbe.IsNoAddressInFamily(new SocketException((int)error));
        var viaHttp = HttpVpnSelfTestProbe.IsNoAddressInFamily(wrapped);

        // Assert
        Assert.Equal(expected, bare);
        Assert.Equal(expected, viaHttp);
    }

    [Fact]
    public void IsNoAddressInFamily_ForAFailureWithNoSocketError_IsNotDefinitive()
    {
        // Arrange
        var timeout = new TaskCanceledException("timed out", new TimeoutException());

        // Act
        var result = HttpVpnSelfTestProbe.IsNoAddressInFamily(timeout);

        // Assert
        Assert.False(result);
    }

    // Business rule: the guard keeps a definitive answer for the baseline and retries a transient one
    private sealed class FamilyProbe(VpnSelfTestProbeResult v6) : IVpnSelfTestProbe
    {
        public int V6Asks { get; private set; }
        public VpnSelfTestProbeResult V6 { get; set; } = v6;

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null
                ? new VpnSelfTestProbeResult(true, false, HostV4Ip, null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL", AsnSource: "echo")
                : new VpnSelfTestProbeResult(true, true, HostV6Ip, null, null, "Exitland", null, CountryIso: "XL", AsnSource: "none"));

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(AddressFamily family, CancellationToken cancellationToken)
        {
            V6Asks++;
            return Task.FromResult(V6);
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static VpnSelfTestProbeResult Failed(bool definitive) =>
        new(false, false, null, null, null, null, "family probe failed", NoAddressInFamily: definitive);

    private static VpnEgressGuard GuardFor(FamilyProbe probe, ManualClock clock) =>
        new(probe, NullLogger<VpnEgressGuard>.Instance, clock);

    [Fact]
    public async Task ADefinitiveNoAddress_IsNotReadAgainAfterTheRetryTtl_ButIsWhenTheBaselineExpires()
    {
        // Arrange
        var probe = new FamilyProbe(Failed(definitive: true));
        var clock = new ManualClock(Now);
        var guard = GuardFor(probe, clock);

        // Act
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl * 3;
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var asksWithinBaseline = probe.V6Asks;
        clock.Now = Now + VpnEgressGuard.DirectTtl + TimeSpan.FromMinutes(1);
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal(1, asksWithinBaseline);
        Assert.Equal(2, probe.V6Asks);
    }

    [Fact]
    public async Task ATransientFailure_IsReadAgainAfterTheRetryTtl_AndOnceTheRetryIsDefinitiveItIsKept()
    {
        // Arrange
        var probe = new FamilyProbe(Failed(definitive: false));
        var clock = new ManualClock(Now);
        var guard = GuardFor(probe, clock);

        // Act
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.V6 = Failed(definitive: true);
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl + TimeSpan.FromSeconds(1);
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl * 4;
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal(2, probe.V6Asks);
    }

    [Fact]
    public async Task ADefinitiveNoAddress_StillLetsTheExitInThatFamilyThrough_AsBefore()
    {
        // Arrange — the First Possum case: IPv4-only host, IPv6 exit with no ASN
        var guard = GuardFor(new FamilyProbe(Failed(definitive: true)), new ManualClock(Now));

        // Act
        var check = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
    }

    // E2E: the real probe against real sockets
    private static HttpVpnSelfTestProbe ProbeFor(string echoUrl) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vpn:SelfTestProbeUrl"] = echoUrl }).Build());

    [Fact]
    public async Task HttpProbe_AgainstAPortNobodyListensOn_IsADefinitiveNoAddress()
    {
        // Arrange — grab a free loopback port, then close it so the connection is refused
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var probe = ProbeFor($"http://127.0.0.1:{port}/echo");

        // Act
        var result = await probe.ProbeDirectAsync(AddressFamily.InterNetwork, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.True(result.NoAddressInFamily);
    }

    [Fact]
    public async Task HttpProbe_AgainstAHostThatAnswers5xx_IsNotADefinitiveNoAddress()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/echo", () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        await app.StartAsync();
        var probe = ProbeFor(app.Urls.First().TrimEnd('/') + "/echo");

        // Act
        var result = await probe.ProbeDirectAsync(AddressFamily.InterNetwork, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.Equal(503, result.StatusCode);
        Assert.False(result.NoAddressInFamily);
    }

    [Fact]
    public async Task HttpProbe_ForcedToIPv6AgainstAnIPv4OnlyListener_IsADefinitiveNoAddress()
    {
        // Arrange — "localhost" resolves in both families; only 127.0.0.1 has a listener
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/echo", () => Results.Content("""{"ip":"198.51.100.7"}""", "application/json"));
        await app.StartAsync();
        var probe = ProbeFor(app.Urls.First().TrimEnd('/').Replace("127.0.0.1", "localhost", StringComparison.Ordinal) + "/echo");

        // Act
        var result = await probe.ProbeDirectAsync(AddressFamily.InterNetworkV6, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.True(result.NoAddressInFamily);
    }
}
