using System.Diagnostics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging.EventLog;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using VardyParty.LocalService;
using VardyParty.LocalService.Auth;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.LocalService.Compute;
using VardyParty.LocalService.Discovery;
using VardyParty.LocalService.ScrapeHealth;
using VardyParty.LocalService.Tls;

// First, before any file or socket: the Linux snap daemon starts as root and continues as the service account (local-service #62).
VardyParty.LocalService.SnapServiceAccount.DropPrivileges(
    new VardyParty.LocalService.LinuxSnapHost(), Environment.ProcessPath, Environment.GetCommandLineArgs().Skip(1).ToArray());

var builder = WebApplication.CreateBuilder(args);

// Test and conformance hosts are isolated: a developer's local settings file and user
// secrets (real identity provider values) must never reach them, so they run on the mock
// values they are given and nothing else.
var isolatedHost = builder.Environment.IsEnvironment("Testing")
    || builder.Configuration.GetValue("Conformance:Enabled", false);
if (!isolatedHost)
{
    InsertLocalAppSettings(builder);

    // Always allow local Auth0 secrets (dotnet user-secrets), including when
    // ASPNETCORE_ENVIRONMENT is not Development (e.g. --no-launch-profile).
    builder.Configuration.AddUserSecrets(typeof(Program).Assembly, optional: true);
}

builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Http.Result", LogLevel.None);

// WebApplicationFactory / CI host tests set ASPNETCORE_ENVIRONMENT=Testing and skip LAN bind,
// discovery, and browser install so endpoints can be exercised without live dependencies.
var testingHost = builder.Environment.IsEnvironment("Testing")
    || builder.Configuration.GetValue("Testing:SkipLanHost", false);
// Conformance host: a real, socket-listening LocalService for protocol conformance runs.
// Explicit ports and data directory, no discovery, firewall, service-host, browser install
// or scrape plugins, and an ephemeral key seal, so it never touches an installed service.
var conformance = ConformanceHostOptions.FromConfiguration(builder.Configuration);
var skipLanHost = testingHost || conformance is not null;

var loopbackAuthBypass = LoopbackAuthBypassHandler.IsEnabled();
var selectedHttpPort = 0;
var selectedHttpsPort = 0;
// HTTP stays for one release for clients that predate HTTPS (deprecated, see LocalServiceListeners).
// Tls:HttpEnabled=false turns LAN HTTP off now; a loopback listener stays for remote-compute self-calls.
var httpEnabled = builder.Configuration.GetValue("Tls:HttpEnabled", true);
if (conformance is not null)
{
    selectedHttpPort = conformance.HttpPort;
    selectedHttpsPort = conformance.HttpsPort;
    builder.WebHost.ConfigureKestrel(kestrel => LocalServiceListeners.Configure(
        kestrel,
        selectedHttpPort,
        selectedHttpsPort,
        httpEnabled,
        loopbackOnly: !conformance.BindAllInterfaces,
        certificate: () => kestrel.ApplicationServices.GetRequiredService<LocalServiceCertificateStore>().Certificate));
}
else if (!skipLanHost)
{
    selectedHttpPort = DiscoveryProtocol.HttpPorts
        .Where(port => port > 0)
        .Distinct()
        .FirstOrDefault(port => IsHttpPortAvailable(port));

    if (selectedHttpPort == 0)
    {
        throw new InvalidOperationException(
            $"No available HTTP port found in configured range: {string.Join(", ", DiscoveryProtocol.HttpPorts)}");
    }

    if (loopbackAuthBypass)
    {
        // Probe bypass must not listen on LAN — pair with LoopbackAuthBypassHandler.
        // Loopback only, plain HTTP: no certificate and no HTTPS port.
        builder.WebHost.ConfigureKestrel(kestrel => LocalServiceListeners.Configure(
            kestrel, selectedHttpPort, httpsPort: 0, httpEnabled: true, loopbackOnly: true, certificate: () => throw new InvalidOperationException()));
    }
    else
    {
        // Explicitly bind to all interfaces (0.0.0.0) for LAN discoverability as a service.
        // HTTPS (own self-generated certificate, pinned by clients) is the transport clients
        // should use; plain HTTP is deprecated and kept for one release.
        selectedHttpsPort = LocalServiceListeners.SelectHttpsPort(selectedHttpPort, IsHttpPortAvailable);
        if (selectedHttpsPort == 0)
        {
            throw new InvalidOperationException(
                $"No available HTTPS port found in configured range: {string.Join(", ", LocalServiceListeners.HttpsPorts)}");
        }

        builder.WebHost.ConfigureKestrel(kestrel => LocalServiceListeners.Configure(
            kestrel,
            selectedHttpPort,
            selectedHttpsPort,
            httpEnabled,
            loopbackOnly: false,
            certificate: () => kestrel.ApplicationServices.GetRequiredService<LocalServiceCertificateStore>().Certificate));
    }
}

var mpScrapeGate = V2ScrapeGate.FromEnvironment();
builder.Services.AddSingleton(mpScrapeGate);
builder.Services.AddSingleton<BrowserReadiness>();
// Developer-only: a source run as a normal user keeps its VPN profile in a separate user-owned
// store. Never on test/conformance hosts (ephemeral seal already) and ignored by the real service.
var vpnDevProfile = skipLanHost
    ? VpnDevProfileDecision.Off
    : VpnDevProfile.Resolve(
        builder.Configuration.GetValue(VpnDevProfile.ConfigKey, false),
        VpnProfileAccess.IsServiceProcess,
        builder.Configuration["Vpn:ProfilePath"]);
var vpnCapabilityGate = VpnCapabilityGate.ForHost(testingHost: skipLanHost, devUserProfile: vpnDevProfile.Active);
builder.Services.AddSingleton(vpnCapabilityGate);
var advertisedCapabilities = vpnCapabilityGate.FilterCapabilities(
    mpScrapeGate.FilterCapabilities(DiscoveryProtocol.ServiceCapabilities));
builder.Services.AddSingleton(sp => new DiscoveryRuntimeState
{
    HttpPort = selectedHttpPort,
    HttpsPort = selectedHttpsPort,
    HttpDeprecated = selectedHttpsPort > 0,
    CertSha256 = selectedHttpsPort > 0
        ? () => sp.GetRequiredService<LocalServiceCertificateStore>().Sha256
        : null,
    Capabilities = advertisedCapabilities
});
builder.Services.AddSingleton<ComputeHostAgent>();
// Fold SCRAPE_HEALTH_ALLOWED_API_HOSTS CSV into IConfiguration before allowlist bind
// (from-source / systemd); FromConfiguration stays ambient-env-free for unit tests.
ScrapeHealthApiBaseAllowlist.ApplyCsvEnvironmentToConfiguration(builder.Configuration);
builder.Services.AddSingleton(ScrapeHealthApiBaseAllowlist.FromConfiguration(builder.Configuration));
builder.Services.AddHttpClient<ScrapeHealthReporter>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
})
.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    // Allowlist gates the requested base only; never follow 3xx off-host with Bearer/telemetry.
    AllowAutoRedirect = false
});
var hostSharePath = builder.Configuration["Compute:HostSharePath"];
if (string.IsNullOrWhiteSpace(hostSharePath) && conformance is not null)
{
    hostSharePath = Path.Combine(conformance.DataDirectory, "host-share.dat");
}
else if (string.IsNullOrWhiteSpace(hostSharePath))
{
    hostSharePath = skipLanHost
        ? Path.Combine(Path.GetTempPath(), "vardy-host-share-test", "host-share.dat")
        : HostShareStore.DefaultFilePath();
}

if (skipLanHost)
{
    builder.Services.AddDataProtection()
        .SetApplicationName("VardyParty.LocalService.Tests")
        .UseEphemeralDataProtectionProvider();
}
else
{
    var shareDirectory = Path.GetDirectoryName(Path.GetFullPath(hostSharePath))
        ?? HostShareStore.DefaultKeyDirectory();
    var keysDirectory = Path.Combine(shareDirectory, "keys");
    Directory.CreateDirectory(shareDirectory);
    Directory.CreateDirectory(keysDirectory);
    HostShareAcl.RestrictToCurrentUser(shareDirectory);
    HostShareAcl.RestrictToCurrentUser(keysDirectory);
    var dataProtection = builder.Services.AddDataProtection()
        .SetApplicationName("VardyParty.LocalService")
        .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
    if (OperatingSystem.IsWindows())
    {
        dataProtection.ProtectKeysWithDpapi();
    }
}

builder.Services.AddSingleton(sp =>
{
    var protector = new DataProtectionHostShareProtector(
        sp.GetRequiredService<IDataProtectionProvider>().CreateProtector(DataProtectionHostShareProtector.Purpose));
    return new HostShareStore(hostSharePath, protector);
});
// The TLS identity is sealed beside the host-share file with the same Data Protection keys.
var tlsCertificatePath = builder.Configuration["Tls:CertificatePath"];
if (string.IsNullOrWhiteSpace(tlsCertificatePath))
{
    tlsCertificatePath = LocalServiceCertificateStore.DefaultFilePath(hostSharePath);
}

builder.Services.AddSingleton(sp => new LocalServiceCertificateStore(
    tlsCertificatePath,
    new DataProtectionHostShareProtector(
        sp.GetRequiredService<IDataProtectionProvider>().CreateProtector(LocalServiceCertificateStore.Purpose)),
    sp.GetRequiredService<ILogger<LocalServiceCertificateStore>>()));
var vpnProfilePath = vpnDevProfile.Active ? vpnDevProfile.ProfilePath : builder.Configuration["Vpn:ProfilePath"];
if (string.IsNullOrWhiteSpace(vpnProfilePath) && conformance is not null)
{
    vpnProfilePath = Path.Combine(conformance.DataDirectory, "vpn-profile.dat");
}
else if (string.IsNullOrWhiteSpace(vpnProfilePath))
{
    vpnProfilePath = skipLanHost
        ? Path.Combine(Path.GetTempPath(), "vardy-vpn-test", Guid.NewGuid().ToString("N"), "vpn-profile.dat")
        : VpnProfileStore.DefaultFilePath();
}

builder.Services.AddSingleton<IVpnKeySeal>(_ =>
    skipLanHost
        ? new EphemeralVpnKeySeal()
        : vpnDevProfile.Active
            ? VpnDevProfile.CreateSeal(vpnDevProfile)
            : VpnKeySeal.CreateForHost());
builder.Services.AddSingleton(sp =>
{
    if (vpnDevProfile.Active)
    {
        return VpnDevProfile.CreateStore(vpnDevProfile, sp.GetRequiredService<IVpnKeySeal>());
    }

    var protector = new VpnProfileProtector(sp.GetRequiredService<IVpnKeySeal>());
    return new VpnProfileStore(vpnProfilePath, protector, sealToService: !skipLanHost);
});
builder.Services.AddSingleton(sp => new VpnSession(
    sp.GetRequiredService<VpnProfileStore>(),
    sp.GetRequiredService<VpnTunnelHub>(),
    sp.GetRequiredService<ILogger<VpnSession>>(),
    time: sp.GetService<TimeProvider>()));
builder.Services.AddSingleton<VpnTunnelHub>();
builder.Services.AddSingleton<IVpnExitReachabilityProbe>(_ => new TcpVpnExitReachabilityProbe());
builder.Services.AddHostedService<VpnClaimSweeper>();
builder.Services.AddSingleton<IVpnSelfTestProbe, HttpVpnSelfTestProbe>();
builder.Services.AddSingleton<VpnEgressGuard>();

// Enable native service host integration where available.
if (!skipLanHost && OperatingSystem.IsWindows())
{
    ConfigureWindowsHost(builder);
}

if (!skipLanHost && OperatingSystem.IsLinux())
{
    builder.Host.UseSystemd();
}

// ── JSON serialisation: camelCase to match the existing Worker API contract ──
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.WriteIndented = false;
});

// ── CORS ─────────────────────────────────────────────────────────────────────
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        var origins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? [];
        if (origins.Length > 0)
            policy.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader();
        else
            policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    });
});

// ── Auth0 JWT (Client already sends Bearer via Auth0ApiTokenHandler) ───────────
// /health stays anonymous for LAN discovery; /play and /v2 require stream-viewer.
var auth0Settings = LocalServiceAuthExtensions.ResolveAuth0Settings(builder.Configuration);
if (conformance is { DiscoveryPort: > 0 })
{
    // Conformance host: the real UDP discovery reply, on the run's own port, no firewall rule.
    builder.Services.AddSingleton<IFirewallRuleService, NoFirewallRules>();
    builder.Services.AddHostedService<UdpDiscoveryService>();
}

builder.Services.AddLocalServiceAuth(builder.Environment, builder.Configuration, auth0Settings,
    allowOfflineSigningKeys: testingHost || conformance is not null);

// The plugin calls /play and /v2 make after a verified egress, behind a seam so a test can make them throw (local-service #55).
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<IPluginHost, ReflectionPluginHost>(builder.Services);
// The /v2 time limits, behind the same kind of seam so a test can shorten them (local-service #99).
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(builder.Services, new V2RequestSettings());

if (!skipLanHost)
{
    // ── Application services ─────────────────────────────────────────────────────
    StrategyPlugins.Register(builder.Services, builder.Configuration);

    // ── LAN discovery ─────────────────────────────────────────────────────────────
    builder.Services.AddDiscoveryServices(builder.Configuration);

    // ── Playwright first-run browser install ─────────────────────────────────────
    var configuredBrowsersPath = builder.Configuration["Playwright:BrowsersPath"] ?? "./browsers";
    var browsersPath = configuredBrowsersPath;

    if (!Path.IsPathRooted(browsersPath))
    {
        var relativePath = configuredBrowsersPath.TrimStart('.', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string? writableRoot = null;

        if (OperatingSystem.IsLinux())
        {
            writableRoot = Environment.GetEnvironmentVariable("SNAP_COMMON");
            if (string.IsNullOrWhiteSpace(writableRoot))
                writableRoot = Environment.GetEnvironmentVariable("SNAP_DATA");
            if (string.IsNullOrWhiteSpace(writableRoot))
                writableRoot = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        }

        if (string.IsNullOrWhiteSpace(writableRoot))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            writableRoot = string.IsNullOrWhiteSpace(localAppData)
                ? AppContext.BaseDirectory
                : Path.Combine(localAppData, "VardyParty.LocalService");
        }

        browsersPath = Path.Combine(writableRoot, string.IsNullOrWhiteSpace(relativePath) ? "browsers" : relativePath);
    }

    browsersPath = Path.GetFullPath(browsersPath);
    Environment.SetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH", browsersPath);

    if (!PlaywrightBrowserBootstrap.IsInstallOnStartupEnabled(builder.Configuration))
    {
        Console.WriteLine("Playwright browser installation on startup is disabled by configuration.");
    }
    else
    {
        // Installs in the background when either the V1 headless shell or the V2 full chromium is missing,
        // so the service listens first; /health says browserReady=false and /play and /v2 answer 503 until done.
        builder.Services.AddBrowserInstall(browsersPath, Microsoft.Playwright.Program.Main);
    }
}

// ─────────────────────────────────────────────────────────────────────────────

// A stop must finish inside the 12 s systemd stop timeout of the snap (issue 38).
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownAbortMiddleware.HostShutdownTimeout);

var app = builder.Build();
var logger = app.Services.GetRequiredService<ILogger<Program>>();
if (vpnDevProfile.RefusedProductionPath is not null)
{
    logger.LogWarning(VpnDevProfile.RefusedProductionPathWarningTemplate, vpnDevProfile.RefusedProductionPath, vpnDevProfile.ProfilePath);
}

if (vpnDevProfile.Active)
{
    // Path only: never the key or the conf.
    logger.LogWarning(VpnDevProfile.ActiveWarningTemplate, vpnDevProfile.ProfilePath);
}
else if (vpnDevProfile.IgnoredBecauseService)
{
    logger.LogWarning(VpnDevProfile.IgnoredForServiceWarningTemplate, VpnDevProfile.ConfigKey);
}

if (loopbackAuthBypass)
{
    logger.LogWarning(
        "VARDYPARTY_LOOPBACK_AUTH_BYPASS=1: JWT skipped for loopback clients only; " +
        "HTTP bind forced to 127.0.0.1 (never enable on a shared LAN host).");
}
else
{
    logger.LogInformation(
        "Auth0 JWT enabled for Domain={Domain} Audience={Audience} Role={Role} RoleClaimType={RoleClaimType}",
        auth0Settings.NormalizedDomain,
        string.IsNullOrWhiteSpace(auth0Settings.Audience) ? "(empty)" : "(set)",
        auth0Settings.RequiredRole,
        string.IsNullOrWhiteSpace(auth0Settings.RequiredRoleClaimType) ? "(default)" : auth0Settings.RequiredRoleClaimType);
}

// First, so every handler's cancellation token also trips when the service stops.
app.UseMiddleware<ShutdownAbortMiddleware>();

// Plain HTTP is deprecated once HTTPS is served: say so on every response that arrives over it.
app.Use(async (context, next) =>
{
    var state = context.RequestServices.GetRequiredService<DiscoveryRuntimeState>();
    if (state.HttpDeprecated && !context.Request.IsHttps)
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[LocalServiceListeners.DeprecationHeader] = "true";
            context.Response.Headers.Append("Warning", LocalServiceListeners.DeprecationWarning);
            return Task.CompletedTask;
        });
    }

    // SRV-SEC-02: a VPN secret never crosses the LAN in plain text, even for an old client.
    if (VpnSecretTransport.Refuses(context))
    {
        context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
        context.Response.Headers.Upgrade = "TLS/1.2, HTTP/1.1";
        await context.Response.WriteAsJsonAsync(new { error = VpnSecretTransport.Error });
        return;
    }

    await next();
});
app.UseCors();
app.UseWebSockets();
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    if (path.StartsWith("/v2", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/play", StringComparison.OrdinalIgnoreCase))
    {
        logger.LogInformation(
            "Incoming {Method} {Path} from {RemoteIp} authorization={HasAuthorization}",
            context.Request.Method,
            path,
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            context.Request.Headers.Authorization.Count > 0);
    }

    await next();
});
app.UseAuthentication();
app.UseAuthorization();
// After authentication, so a caller who would get 401/403 still does; a configured Chrome keeps /v2 usable.
var explicitChrome = BrowserReadinessGate.ExplicitChromeConfigured(app.Configuration);
app.Use(async (context, next) =>
{
    if (BrowserReadinessGate.Refuses(context.Request.Path, context.RequestServices.GetRequiredService<BrowserReadiness>(), explicitChrome))
    {
        logger.LogInformation("{Method} {Path} from {RemoteIp} refused: browser still installing",
            context.Request.Method, context.Request.Path.Value, context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        await BrowserReadinessGate.WriteRefusalAsync(context);
        return;
    }

    await next();
});
var runtimeState = app.Services.GetRequiredService<DiscoveryRuntimeState>();
var configuredUdpPorts = DiscoveryProtocol.DiscoveryPorts
    .Where(port => port > 0)
    .Distinct()
    .ToArray();

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services
        .GetRequiredService<IServer>()
        .Features
        .Get<IServerAddressesFeature>()?
        .Addresses
        .ToArray() ?? [];

    logger.LogInformation("✓ Listening on: {Addresses}", addresses.Length > 0 ? string.Join(", ", addresses) : "unknown");
    if (runtimeState.HttpsPort > 0)
    {
        logger.LogInformation(
            "✓ HTTPS on port {HttpsPort}; certificate SHA-256 {CertSha256}. Plain HTTP on port {HttpPort} is {HttpState}.",
            runtimeState.HttpsPort,
            runtimeState.CertSha256?.Invoke(),
            runtimeState.HttpPort,
            httpEnabled ? "deprecated (kept for one release for older clients)" : "off on the LAN (loopback kept for remote compute)");
    }
    var discoveryOn = DiscoverySwitch.IsEnabled(app.Configuration);
    if (DiscoverySwitch.InvalidValue(app.Configuration) is { } invalidDiscovery)
    {
        logger.LogWarning("{Key}='{Value}' is not true or false; discovery stays on.", DiscoverySwitch.EnabledKey, invalidDiscovery);
    }

    if (discoveryOn)
    {
        logger.LogInformation("✓ Discovery configured: UDP [{UdpPorts}], mDNS {ServiceType}, HTTP ports [{HttpPorts}], active port {HttpPort}",
            string.Join(", ", configuredUdpPorts),
            DiscoveryProtocol.ServiceType,
            string.Join(", ", DiscoveryProtocol.HttpPorts),
            runtimeState.HttpPort);
    }
    FirewallManagementSwitch.LogStartup(logger, app.Configuration, runtimeState.HttpPort, OperatingSystem.IsWindows());
    if (!skipLanHost)
    {
        _ = ResumeSavedHostShareAsync(app.Services, lifetime.ApplicationStopping);
    }
});

app.MapGet("/health", (DiscoveryRuntimeState discoveryState, BrowserReadiness browser) => Results.Ok(new
{
    status = "ok",
    browserReady = browser.IsReady,
    browser = browser.State.ToString().ToLowerInvariant(),
    version = LocalServiceHostVersion.Current,
    capabilities = discoveryState.Capabilities,
    httpsPort = discoveryState.HttpsPort > 0 ? discoveryState.HttpsPort : (int?)null,
    certSha256 = discoveryState.CertSha256?.Invoke(),
    httpDeprecated = discoveryState.HttpDeprecated ? true : (bool?)null
})).AllowAnonymous();

// GET /play/{*url}?stream={name}
// The catch-all {*url} handles encoded URLs containing colons or encoded slashes.
// Clients should encodeURIComponent the target URL before appending it to the path.
// Optional query: stream — select a named stream on multi-stream pages.
// When stream is omitted on a multi-stream page, the first listed stream is resolved.
app.MapGet("/play/{*url}", async (string url, string? stream, HttpContext httpContext, ScrapeHealthReporter scrapeHealth, ScrapeHealthApiBaseAllowlist scrapeHealthAllowlist, ILogger<Program> requestLogger, CancellationToken ct) =>
{
    var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var correlationId = CorrelationId(httpContext.Request);
    var targetUrl = Uri.UnescapeDataString(url ?? "").Trim();
    var streamName = string.IsNullOrWhiteSpace(stream) ? null : stream.Trim();
    var scrapeContext = ScrapeHealthContextReader.TryRead(httpContext.Request, scrapeHealthAllowlist);

    if (string.IsNullOrEmpty(targetUrl))
    {
        requestLogger.LogWarning("[{CorrelationId}] /play request rejected from {RemoteIp}: url parameter is required", correlationId, remoteIp);
        return Results.BadRequest(new { error = "url parameter is required" });
    }

    if (!PopProxyHeader.TryRead(httpContext.Connection.RemoteIpAddress, httpContext.Request.Headers[PopProxyHeader.Name], out var popProxy, out var popError))
    {
        requestLogger.LogWarning("[{CorrelationId}] /play request rejected from {RemoteIp}: {Error}", correlationId, remoteIp, popError);
        return Results.BadRequest(new { error = popError });
    }

    if (!PlayDns.TryReadTemplate(httpContext.Request, out var dohTemplate, out var dohError))
    {
        requestLogger.LogWarning("[{CorrelationId}] /play request rejected from {RemoteIp}: {Error}", correlationId, remoteIp, dohError);
        return Results.BadRequest(new { error = dohError });
    }

    dohTemplate = PlayDns.SuppressWhenPopProxy(dohTemplate, popProxy);
    var connectionId = ClientConnectionId(httpContext.Request);
    var vpnSession = httpContext.RequestServices.GetRequiredService<VpnSession>();
    var vpnHub = httpContext.RequestServices.GetRequiredService<VpnTunnelHub>();
    var playback = VpnPlaybackGate.Open(vpnSession, vpnHub, connectionId, ClientWantsVpn(httpContext.Request));
    if (playback.Offline)
    {
        return VpnRefused(requestLogger, "/play", correlationId, remoteIp, playback.Error);
    }

    PopConnectProxy? vpnProxy = playback.Proxy;
    // The proxy is disposed on every way out of the check (refused, stop, client abort), shared with /v2 (VpnEgressStep).
    if (await VpnEgressStep.VerifyOrEndAsync(
            vpnProxy, () => VerifyVpnEgressAsync(httpContext, vpnSession, vpnProxy!, connectionId!, ct),
            httpContext, lifetime, ct, requestLogger, new VpnEgressStep.Request("/play", correlationId, remoteIp)) is { } egressEnded)
    {
        return egressEnded;
    }

    if (vpnProxy is not null)
    {
        popProxy = vpnProxy.ProxyUrl;
        dohTemplate = null;
    }

    // The plugin lookup, the resolve, the stop / client-abort answer, the failure branch and the proxy disposal are one shared helper
    // (RouteGuard), so a throw anywhere after the verified egress still closes the proxy (local-service #55).
    return await RouteGuard.RunAsync(
        "/play", httpContext, lifetime, ct, requestLogger, correlationId, remoteIp,
        async () =>
        {
            var plugins = httpContext.RequestServices.GetRequiredService<IPluginHost>();
            var scrape = plugins.Find(httpContext.RequestServices, "play");
            if (scrape is null)
            {
                requestLogger.LogError("[{CorrelationId}] /play rejected from {RemoteIp}: play plugin not registered", correlationId, remoteIp);
                return Results.Json(new { error = "play plugin not registered" },
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            requestLogger.LogInformation(
                "[{CorrelationId}] /play request from {RemoteIp} targeting {TargetUrl}{StreamSuffix} doh={Doh} pop={Pop} connection={Connection}",
                correlationId,
                remoteIp,
                targetUrl,
                streamName is null ? "" : $" (stream={streamName})",
                PlayDns.DohFlag(dohTemplate),
                PlayDns.PopFlag(popProxy),
                connectionId ?? "(none)");

            var result = await plugins.ResolveAsync(httpContext.RequestServices, "play", targetUrl, streamName, dohTemplate, popProxy, connectionId, ct);
            var statusCode = StrategyPlugins.StatusCodeOf(result);
            requestLogger.LogInformation("[{CorrelationId}] /play response to {RemoteIp}: status {StatusCode}", correlationId, remoteIp, statusCode);
            scrapeHealth.TryReport(
                scrapeContext,
                targetUrl,
                streamName,
                StrategyPlugins.StrategyId("play"),
                ok: !string.IsNullOrWhiteSpace(StrategyPlugins.Text(result, "Url")),
                error: StrategyPlugins.Text(result, "Error"),
                httpStatus: statusCode,
                durationMs: StrategyPlugins.TimingsTotal(result));
            return Results.Json(result, statusCode: statusCode);
        },
        ex =>
        {
            requestLogger.LogError(ex,
                "[{CorrelationId}] /play failed for {RemoteIp} targeting {TargetUrl}",
                correlationId,
                remoteIp,
                targetUrl);

            scrapeHealth.TryReport(
                scrapeContext,
                targetUrl,
                streamName,
                StrategyPlugins.StrategyId("play"),
                ok: false,
                error: "play execution failed",
                httpStatus: StatusCodes.Status500InternalServerError,
                durationMs: null);

            return Task.FromResult(Results.Json(new { error = "play execution failed", correlationId },
                statusCode: StatusCodes.Status500InternalServerError));
        },
        () => vpnProxy is null ? ValueTask.CompletedTask : vpnProxy.DisposeAsync());
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

// POST /v2
// Match pages that wipe a Playwright-launched browser. The v2 plugin starts the
// Playwright-installed chromium (or an explicit / installed Chrome) itself and writes one V2PlayEvent JSON line as each chip is captured.
app.MapPost("/v2", async (HostV2Request request, HttpContext httpContext, ScrapeHealthReporter scrapeHealth, ScrapeHealthApiBaseAllowlist scrapeHealthAllowlist, ILogger<Program> requestLogger, CancellationToken ct) =>
{
    var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var correlationId = CorrelationId(httpContext.Request);
    var pageUrl = request.PageUrl?.Trim() ?? "";
    var scrapeContext = ScrapeHealthContextReader.TryRead(httpContext.Request, scrapeHealthAllowlist);
    var streamName = string.IsNullOrWhiteSpace(request.Stream) ? null : request.Stream.Trim();
    var connectionId = ClientConnectionId(httpContext.Request);
    var vpnSession = httpContext.RequestServices.GetRequiredService<VpnSession>();
    var vpnHub = httpContext.RequestServices.GetRequiredService<VpnTunnelHub>();

    // One read of the VPN state decides the route before anything else runs (so a refused request
    // never starts Chrome). The proxy it opens is disposed on every early return below.
    var playback = VpnPlaybackGate.Open(vpnSession, vpnHub, connectionId, ClientWantsVpn(httpContext.Request));
    if (playback.Offline)
    {
        return VpnRefused(requestLogger, "/v2", correlationId, remoteIp, playback.Error);
    }

    PopConnectProxy? vpnProxy = playback.Proxy;
    if (!mpScrapeGate.Enabled)
    {
        requestLogger.LogInformation("[{CorrelationId}] /v2 rejected from {RemoteIp}: v2 scrape disabled ({Env}=0)", correlationId, remoteIp, V2ScrapeGate.EnvironmentVariable);
        return await DisposeThen(vpnProxy, Results.Json(new { error = "v2 scrape disabled on this local service" }, statusCode: StatusCodes.Status503ServiceUnavailable));
    }

    if (string.IsNullOrEmpty(pageUrl))
    {
        requestLogger.LogWarning("[{CorrelationId}] /v2 request rejected from {RemoteIp}: pageUrl is required", correlationId, remoteIp);
        return await DisposeThen(vpnProxy, Results.BadRequest(new { error = "pageUrl is required" }));
    }

    if (!PopProxyHeader.TryRead(httpContext.Connection.RemoteIpAddress, httpContext.Request.Headers[PopProxyHeader.Name], out var popProxy, out var popError))
    {
        requestLogger.LogWarning("[{CorrelationId}] /v2 request rejected from {RemoteIp}: {Error}", correlationId, remoteIp, popError);
        return await DisposeThen(vpnProxy, Results.BadRequest(new { error = popError }));
    }

    if (!PlayDns.TryReadTemplate(httpContext.Request, out var dohTemplate, out var dohError))
    {
        requestLogger.LogWarning("[{CorrelationId}] /v2 request rejected from {RemoteIp}: {Error}", correlationId, remoteIp, dohError);
        return await DisposeThen(vpnProxy, Results.BadRequest(new { error = dohError }));
    }

    dohTemplate = PlayDns.SuppressWhenPopProxy(dohTemplate, popProxy);

    // Everything from here on, the VPN check and the queue included, ends within one limit (local-service #99). Read from the
    // relay's header, not from popProxy after the VPN block: a VPN request is a LAN Client with the LAN limit.
    var settings = httpContext.RequestServices.GetRequiredService<V2RequestSettings>();
    // Also read here: the VPN exit's proxy takes popProxy over below, and it must not bring the paired phone's waits with it
    // (local-service #109): a page the exit cannot load would hold the one-resolve gate for minutes.
    var phonePath = popProxy is not null;
    var limit = popProxy is null ? settings.DirectLimit : settings.RelayedLimit;
    using var deadline = new CancellationTokenSource(limit);
    using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
    var started = Stopwatch.GetTimestamp();
    var phase = V2Phase.Queued;
    var resolvingSince = 0L;
    var lineWritten = started;
    bool TimedOut() => deadline.IsCancellationRequested && !ct.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested;

    async Task<IResult> EndAtLimitAsync()
    {
        var error = V2RequestLimit.ErrorFor(phase);
        requestLogger.LogWarning("[{CorrelationId}] /v2 for {RemoteIp} ended after {Seconds}s: {Error}",
            correlationId, remoteIp, (int)Stopwatch.GetElapsedTime(started).TotalSeconds, error);
        if (!httpContext.Response.HasStarted)
        {
            httpContext.Response.StatusCode = V2RequestLimit.StatusCode;
            httpContext.Response.ContentType = V2NdjsonRelay.ContentType;
        }

        try
        {
            var line = JsonSerializer.Serialize(new { type = "error", statusCode = V2RequestLimit.StatusCode, error, reason = V2RequestLimit.Reason, correlationId });
            await httpContext.Response.WriteAsync(line + "\n", ct);
            await httpContext.Response.Body.FlushAsync(ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // the caller already left
        }

        return Results.Empty;
    }

    if (vpnProxy is not null)
    {
        phase = V2Phase.CheckingVpn;
    }

    try
    {
        if (await VpnEgressStep.VerifyOrEndAsync(
                vpnProxy, () => VerifyVpnEgressAsync(httpContext, vpnSession, vpnProxy!, connectionId!, limited.Token),
                httpContext, lifetime, ct, requestLogger, new VpnEgressStep.Request("/v2", correlationId, remoteIp)) is { } egressEnded)
        {
            return egressEnded;
        }
    }
    catch (OperationCanceledException) when (TimedOut())
    {
        // The step has already disposed the proxy.
        return await EndAtLimitAsync();
    }

    phase = V2Phase.Queued;

    if (vpnProxy is not null)
    {
        popProxy = vpnProxy.ProxyUrl;
        dohTemplate = null;
    }

    var wrote = false;
    // Set once the last line is out: from then on only the plugin's cleanup is left (local-service #101).
    var answered = false;
    var jsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    var outcome = new V2StreamOutcome();
    TimeSpan? progressInterval = V2RequestLimit.WantsProgress(httpContext.Request) ? settings.ProgressInterval : null;

    async Task WriteProgressAsync()
    {
        if (!httpContext.Response.HasStarted)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = V2NdjsonRelay.ContentType;
            httpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        }

        var line = JsonSerializer.Serialize(new
        {
            type = "progress",
            phase = phase == V2Phase.Resolving ? "resolving" : "queued",
            elapsedSeconds = (int)Stopwatch.GetElapsedTime(started).TotalSeconds
        });
        await httpContext.Response.WriteAsync(line + "\n", ct);
        await httpContext.Response.Body.FlushAsync(ct);
        lineWritten = Stopwatch.GetTimestamp();
    }

    Task<T> Waited<T>(Task<T> work, Action<Task> abandon) => V2RequestLimit.AwaitAsync(
        work,
        () => V2RequestLimit.UntilNextLine(answered ? null : progressInterval, Stopwatch.GetElapsedTime(lineWritten)),
        WriteProgressAsync, settings.UnwindGrace, abandon, limited.Token);

    // The gate, the plugin lookup and request scope, the stop/client-abort decision (RequestCancellation) and the cleanup are one shared helper
    // (V2ChromeWaitGate.RunGatedAsync over RouteGuard), so a throw anywhere after the verified egress still closes the proxy (local-service #55).
    return await V2ChromeWaitGate.RunGatedAsync(
        settings.Gate, httpContext, lifetime, ct, requestLogger, correlationId, remoteIp,
        async underGate =>
        {
            // The lookup and the request scope run before the one-resolve gate is taken (as before #55), so a missing plugin or a
            // throwing Find / Begin never queues behind an in-flight resolve; the proxy is still closed by the guard around them.
            var plugins = httpContext.RequestServices.GetRequiredService<IPluginHost>();
            var scrape = plugins.Find(httpContext.RequestServices, "v2");
            if (scrape is null)
            {
                requestLogger.LogError("[{CorrelationId}] /v2 rejected from {RemoteIp}: v2 plugin not registered", correlationId, remoteIp);
                return Results.Json(new { error = "v2 plugin not registered" },
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            requestLogger.LogInformation(
                "[{CorrelationId}] /v2 request from {RemoteIp} targeting {TargetUrl}{StreamSuffix} doh={Doh} pop={Pop} connection={Connection}",
                correlationId,
                remoteIp,
                pageUrl,
                string.IsNullOrWhiteSpace(request.Stream) ? "" : $" (stream={request.Stream})",
                PlayDns.DohFlag(dohTemplate),
                PlayDns.PopFlag(popProxy),
                connectionId ?? "(none)");

            using var requestScope = plugins.Begin(httpContext.RequestServices, "v2", dohTemplate, popProxy, phonePath);
            if (phonePath)
            {
                requestLogger.LogInformation(
                    "[{CorrelationId}] /v2 using the paired phone network; waiting {ChipSeconds}s for chips, {PlaylistSeconds}s for a playlist, {SegmentSeconds}s for segments",
                    correlationId,
                    (int)PhonePathBudget.ChipWait.TotalSeconds,
                    (int)PhonePathBudget.PlaylistWait.TotalSeconds,
                    (int)PhonePathBudget.SegmentWait.TotalSeconds);
            }

            return await underGate(async lease =>
            {
            phase = V2Phase.Resolving;
            resolvingSince = Stopwatch.GetTimestamp();
            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.ContentType = V2NdjsonRelay.ContentType;
                httpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()
                    ?.DisableBuffering();
            }

            var events = plugins.StreamAsync(httpContext.RequestServices, "v2", pageUrl, request.Stream, request.ListOnly, request.StreamResults, limited.Token)
                .GetAsyncEnumerator(limited.Token);
            var abandoned = false;
            void Abandon(Task move)
            {
                abandoned = true;
                requestLogger.LogWarning("[{CorrelationId}] /v2 resolve did not stop when cancelled; the next request waits until it does", correlationId);
                lease.HoldUntil(move.ContinueWith(
                    async ended =>
                    {
                        _ = ended.Exception;
                        try
                        {
                            await events.DisposeAsync();
                        }
                        catch (Exception disposeFailure)
                        {
                            requestLogger.LogDebug(disposeFailure, "[{CorrelationId}] /v2 abandoned resolve ended with an error", correlationId);
                        }
                    },
                    TaskScheduler.Default).Unwrap());
            }

            // The move in flight. A progress write can throw while the plugin is still working on it.
            Task<bool>? move = null;
            var finished = false;
            // A failure after the last line adds no line, and the report is the usual one, for a caller that left too.
            bool CleanupOnly(Exception failure)
            {
                if (!V2RequestLimit.IsCleanupOnly(failure, answered, lifetime.ApplicationStopping.IsCancellationRequested))
                {
                    return false;
                }

                // A cancellation is the usual end of a cleanup; anything else may have left a browser running (local-service #103).
                requestLogger.Log(failure is OperationCanceledException ? LogLevel.Debug : LogLevel.Warning,
                    failure, "[{CorrelationId}] /v2 cleanup after the last line failed", correlationId);
                return true;
            }
            try
            {
                while (true)
                {
                    if (!finished)
                    {
                        limited.Token.ThrowIfCancellationRequested();
                    }

                    move = events.MoveNextAsync().AsTask();
                    try
                    {
                        if (!await Waited(move, Abandon))
                        {
                            break;
                        }
                    }
                    catch (Exception failure) when (CleanupOnly(failure))
                    {
                        break;
                    }

                    var ev = events.Current;
                    finished = V2RequestLimit.IsLastLine(StrategyPlugins.EventType(ev), request.ListOnly);
                    // A progress line has already sent the status; the event's own stays in its line.
                    if (!wrote && !httpContext.Response.HasStarted)
                    {
                        httpContext.Response.StatusCode = StrategyPlugins.EventType(ev) == "error" && StrategyPlugins.EventStatus(ev) is int status
                            ? status
                            : StatusCodes.Status200OK;
                    }

                    wrote = true;
                    outcome.Observe(ev);

                    await httpContext.Response.WriteAsync(JsonSerializer.Serialize(ev, jsonOptions) + "\n", ct);
                    await httpContext.Response.Body.FlushAsync(ct);
                    lineWritten = Stopwatch.GetTimestamp();
                    answered |= finished;
                }

                // A plugin may end quietly when cancelled: that is the limit, not the end of the page.
                if (!finished)
                {
                    limited.Token.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                // A running iterator cannot be disposed: cancel it, and hold the gate until it ends.
                if (!abandoned && move is { IsCompleted: false })
                {
                    await limited.CancelAsync();
                    if (!await V2RequestLimit.EndsWithinAsync(move, settings.UnwindGrace, limited.Token))
                    {
                        Abandon(move);
                    }
                }

                if (!abandoned)
                {
                    // The plugin's cleanup is bounded by the limit too.
                    // Through an async method, so that a DisposeAsync that throws at once fails the task too.
                    async Task DisposeEventsAsync() => await events.DisposeAsync();
                    var disposing = DisposeEventsAsync();
                    if (await V2RequestLimit.EndsWithinAsync(disposing, settings.UnwindGrace, limited.Token))
                    {
                        try
                        {
                            await disposing;
                        }
                        catch (Exception failure) when (CleanupOnly(failure))
                        {
                            // Only a stream that is not a compiler iterator can get here: StrategyPlugins wraps the
                            // plugin's in one, whose cleanup has run inside the last MoveNextAsync.
                        }
                    }
                    else
                    {
                        requestLogger.LogWarning("[{CorrelationId}] /v2 cleanup is still running; the next request waits until it ends", correlationId);
                        lease.HoldUntil(disposing);
                    }
                }
            }

            var resultStatus = httpContext.Response.StatusCode;
            if (!wrote)
            {
                resultStatus = StatusCodes.Status404NotFound;
                if (!httpContext.Response.HasStarted)
                {
                    httpContext.Response.StatusCode = resultStatus;
                }

                await httpContext.Response.WriteAsync(
                    JsonSerializer.Serialize(new { type = "error", statusCode = 404, error = "M3U8 not captured from MP page." }, jsonOptions) + "\n",
                    ct);
            }

            requestLogger.LogInformation("[{CorrelationId}] /v2 streamed to {RemoteIp}: status {StatusCode}",
                correlationId, remoteIp, resultStatus);
            if (!request.ListOnly)
            {
                // The response status went out with the first line; a later failure is only in the stream (local-service #85, #87).
                var outcomeStatus = outcome.ReportStatus(resultStatus);
                var streamedOk = outcomeStatus is >= 200 and < 300;
                scrapeHealth.TryReport(
                    scrapeContext,
                    pageUrl,
                    streamName,
                    StrategyPlugins.StrategyId("v2"),
                    ok: streamedOk,
                    error: streamedOk ? null : "v2 stream failed",
                    httpStatus: outcomeStatus,
                    durationMs: null);
            }
            return Results.Empty;
            });
        },
        async ex =>
        {
            if (TimedOut())
            {
                // A failure is reported only where the page was really tried: not from the queue, nor after a late start.
                var streamedOk = outcome.ReportStatus(StatusCodes.Status200OK) == StatusCodes.Status200OK;
                if (phase == V2Phase.Resolving && !request.ListOnly
                    && (streamedOk || V2RequestLimit.TriedLongEnough(
                        limit, Stopwatch.GetElapsedTime(started, resolvingSince), settings.MinimumTryToReport)))
                {
                    scrapeHealth.TryReport(
                        scrapeContext,
                        pageUrl,
                        streamName,
                        StrategyPlugins.StrategyId("v2"),
                        ok: streamedOk,
                        error: streamedOk ? null : "v2 time limit reached",
                        httpStatus: streamedOk ? StatusCodes.Status200OK : outcome.FailureStatus ?? V2RequestLimit.StatusCode,
                        durationMs: null);
                }

                return await EndAtLimitAsync();
            }

            requestLogger.LogError(ex,
                "[{CorrelationId}] /v2 failed for {RemoteIp} targeting {TargetUrl}",
                correlationId,
                remoteIp,
                pageUrl);

            if (!request.ListOnly)
            {
                scrapeHealth.TryReport(
                    scrapeContext,
                    pageUrl,
                    streamName,
                    StrategyPlugins.StrategyId("v2"),
                    ok: false,
                    error: "v2 execution failed",
                    httpStatus: StatusCodes.Status500InternalServerError,
                    durationMs: null);
            }

            // Progress lines start the response too: the failure then has to be a line.
            return await V2StreamResponse.CompleteFailureAsync(httpContext, wrote || httpContext.Response.HasStarted, jsonOptions, ct, correlationId);
        },
        () => vpnProxy is null ? ValueTask.CompletedTask : vpnProxy.DisposeAsync(),
        queueToken: limited.Token,
        whileQueued: entering => Waited(entering, static _ => { }));
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapPut("/vpn/profile", async (VpnProfileBody body, VpnSession session, ILogger<Program> requestLogger) =>
{
    // A VpnProfileNotPermittedException (running from source or as a user) is mapped to a
    // named 403 by VpnProfileRefusalFilter, shared by every route that seals the profile.
    var imported = session.TryImport(body.Conf ?? "", body.Takeover, out var error);
    if (!imported)
    {
        if (error == VpnSession.ExitInUseError)
        {
            var inUse = session.Status(includeToken: false);
            return Results.Json(new { error, exitDevice = inUse.ExitDevice }, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.BadRequest(new { error });
    }

    var status = session.Status(includeToken: false);
    requestLogger.LogInformation("VPN profile stored for {ExitDevice} via {ServerLabel}", status.ExitDevice, status.ServerLabel);
    return Results.Ok(new { stored = true, exitDevice = status.ExitDevice, serverLabel = status.ServerLabel });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName)
    .AddEndpointFilter<VpnProfileRefusalFilter>();

// Reads the stored WireGuard conf for a signed-in device that is about to run
// the tunnel itself (Android TV takes the profile from the local-service
// rather than picking a file). The response carries the private key: log only
// the device and the server label, never the conf.
app.MapGet("/vpn/profile", (VpnSession session, ILogger<Program> requestLogger) =>
{
    if (!session.TryReadConf(out var conf, out var error))
    {
        var code = error == "VPN profile is sealed but unreadable"
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status404NotFound;
        return Results.Json(new { error }, statusCode: code);
    }

    var status = session.Status(includeToken: false);
    requestLogger.LogInformation(
        "VPN profile released to a signed-in client for {ExitDevice} via {ServerLabel}",
        status.ExitDevice, status.ServerLabel);
    return Results.Ok(new { conf, exitDevice = status.ExitDevice, serverLabel = status.ServerLabel });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapGet("/vpn", (VpnSession session, VpnEgressGuard egressGuard, VpnTunnelHub vpnHub, HttpContext httpContext) =>
{
    var status = session.Status(includeToken: false);
    var egressState = egressGuard.State(session.ExitIdentity(null));
    var egress = egressState?.Check;
    var exitStage = session.ExitStage;
    return Results.Ok(new
    {
        enabled = status.Enabled,
        hasProfile = status.HasProfile,
        unreadable = status.Unreadable,
        exitReady = status.ExitReady,
        // Additive: whether this service holds the asking connection's /vpn/tunnel socket, so a client
        // left with a half-open one (after a restart here) restarts it. Null without X-Vardy-Connection.
        carrierConnected = vpnHub.CarrierConnected(ClientConnectionId(httpContext.Request)),
        exitDevice = status.ExitDevice,
        serverLabel = status.ServerLabel,
        listenHost = status.ListenHost,
        listenPort = status.ListenPort,
        tunnelToken = status.TunnelToken,
        // Additive: set only while the last claim end was LocalService's own release, so a
        // client can tell that from the user switching the VPN off.
        releaseReason = status.ReleaseReason,
        releasedAtUtc = status.ReleasedAtUtc,
        // Additive: true while the claim's owner is a focused key holder.
        // Missing on older LocalService; clients treat that as false.
        ownerKeepsKey = status.OwnerKeepsKey,
        // Additive: SHA-256 of the exit proxy's per-session certificate.
        // Callers pin this and send credentials only inside TLS. Missing on
        // older LocalService.
        exitCertSha256 = status.ExitCertSha256,
        // Additive: the last proof of where VPN play traffic leaves (IP echo through the exit).
        // Additive: the exit device's WireGuard stage (shared stage model), so a client that
        // plays through another device's exit can show that device's stage.
        exitStage = exitStage is null ? null : new
        {
            stage = exitStage.Stage,
            failedAt = exitStage.FailedAt,
            reason = exitStage.Reason,
            atUtc = exitStage.AtUtc
        },
        // Additive: per-host relay outcomes through the exit since LocalService started.
        relayHosts = vpnHub.RelayStats.Snapshot()
            .OrderByDescending(kv => kv.Value.Opened + kv.Value.Failed + kv.Value.Rejected)
            .Take(30)
            .Select(kv => new { host = kv.Key, opened = kv.Value.Opened, failed = kv.Value.Failed, refused = kv.Value.Rejected }),
        egress = egress is null ? null : new
        {
            verified = egress.Verified && egress.Error is null,
            ip = egress.Ip,
            country = egress.Country,
            asn = egress.Asn,
            exitDevice = egress.ExitDevice,
            error = egress.Error,
            reason = egress.Reason,
            checkedAtUtc = egress.CheckedAtUtc,
            // Additive: "verified", "held", "not-checked" or "refused", and when the current exit last passed.
            verdict = egressState!.Verdict switch
            {
                VpnEgressVerdict.Verified => "verified",
                VpnEgressVerdict.Held => "held",
                VpnEgressVerdict.Refused => "refused",
                _ => "not-checked"
            },
            provenAtUtc = egressState.ProvenAtUtc
        }
    });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapPost("/vpn/enable", (VpnEnableBody body, VpnSession session, HttpContext httpContext) =>
{
    if (!session.TryEnable(
            body.ListenHost,
            body.ListenPort,
            body.Takeover,
            PresentedTunnelToken(httpContext.Request),
            out var error,
            body.OwnerKeepsKey,
            body.ExitCertSha256))
    {
        if (error == VpnSession.ExitInUseError)
        {
            var inUse = session.Status(includeToken: false);
            return Results.Json(new { error, exitDevice = inUse.ExitDevice }, statusCode: StatusCodes.Status409Conflict);
        }

        var code = error is "WireGuard profile is not stored" or "VPN profile is sealed but unreadable"
            ? StatusCodes.Status409Conflict
            : StatusCodes.Status400BadRequest;
        return Results.Json(new { error }, statusCode: code);
    }

    var status = session.Status(includeToken: true);
    return Results.Ok(new
    {
        enabled = true,
        exitDevice = status.ExitDevice,
        serverLabel = status.ServerLabel,
        listenHost = status.ListenHost,
        listenPort = status.ListenPort,
        tunnelToken = status.TunnelToken,
        ownerKeepsKey = status.OwnerKeepsKey,
        exitCertSha256 = status.ExitCertSha256
    });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName)
    .AddEndpointFilter<VpnProfileRefusalFilter>();

app.MapPost("/vpn/ready", async (VpnReadyBody body, VpnSession session, IVpnExitReachabilityProbe reachability, HttpContext httpContext, ILogger<Program> readyLogger) =>
{
    var token = PresentedTunnelToken(httpContext.Request);
    var connectionId = ClientConnectionId(httpContext.Request);
    // Watchers connect to the exit directly, so it is only ready when this host can connect to it too.
    var target = body.Ready ? session.ReadyProbeTarget(token, connectionId) : null;
    var reached = target is { } exit && await reachability.CanConnectAsync(exit, httpContext.RequestAborted);
    if (!session.TryMarkExitReady(reached, token, connectionId, out var error, target))
    {
        var code = error switch
        {
            "vpn is off" => StatusCodes.Status409Conflict,
            "VPN profile is sealed but unreadable" => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status401Unauthorized
        };
        return Results.Json(new { error }, statusCode: code);
    }

    if (target is { } unreached && !reached)
    {
        readyLogger.LogWarning("VPN exit not marked ready: no TCP connection to its proxy on port {Port}", unreached.Port);
        return Results.Json(new { error = TcpVpnExitReachabilityProbe.UnreachableError }, statusCode: StatusCodes.Status409Conflict);
    }

    return Results.Ok(new { exitReady = session.ExitReady });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName)
    .AddEndpointFilter<VpnProfileRefusalFilter>();

// The exit owner reports its WireGuard stage (tunnel token proves ownership).
app.MapPost("/vpn/stage", (VpnStageBody body, VpnSession session, HttpContext httpContext, ILogger<Program> stageLogger) =>
{
    if (!session.TrySetExitStage(body.Stage, body.FailedAt, body.Reason, PresentedTunnelToken(httpContext.Request), out var error))
    {
        var code = error switch
        {
            "unknown stage" => StatusCodes.Status400BadRequest,
            "vpn is off" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status401Unauthorized
        };
        return Results.Json(new { error }, statusCode: code);
    }

    stageLogger.LogInformation("VPN exit stage: {Stage}{FailedAt}", body.Stage, body.FailedAt is null ? "" : " at " + body.FailedAt);
    return Results.Ok(new { stage = body.Stage });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName)
    .AddEndpointFilter<VpnProfileRefusalFilter>();

app.MapPost("/vpn/disable", (VpnDisableBody? body, VpnSession session, HttpContext httpContext) =>
{
    if (!session.TryDisable(body?.Takeover == true, PresentedTunnelToken(httpContext.Request), out var error))
    {
        var inUse = session.Status(includeToken: false);
        return Results.Json(new { error, exitDevice = inUse.ExitDevice }, statusCode: StatusCodes.Status409Conflict);
    }

    return Results.Ok(new { enabled = false });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName)
    .AddEndpointFilter<VpnProfileRefusalFilter>();

// Client-triggered egress check: walks each hop LocalService needs to fetch
// through this connection's VPN tunnel (same path as /play and /mp), then
// probes a public IP. Used when VPN fails so VpnStatus can name the break.
app.MapPost("/vpn/self-test", async (
    HttpContext httpContext,
    VpnSession session,
    VpnTunnelHub hub,
    VpnEgressGuard egressGuard,
    CancellationToken ct) =>
{
    var connectionId = ClientConnectionId(httpContext.Request);
    var report = await VpnSelfTest.RunAsync(session, hub, connectionId, egressGuard, ct).ConfigureAwait(false);
    return Results.Json(new
    {
        ok = report.Ok,
        viaVpn = report.ViaVpn,
        failedHop = report.FailedHop,
        error = report.Error,
        ip = report.Ip,
        city = report.City,
        region = report.Region,
        country = report.Country,
        // Additive: set only when ok rests on an earlier pass because the check got no answer.
        held = report.HeldAgeSeconds is { } heldAge ? new { ageSeconds = heldAge } : null,
        hops = report.Hops.Select(h => new { id = h.Id, ok = h.Ok, detail = h.Detail, reason = h.Reason })
    }, statusCode: VpnSelfTest.StatusCodeFor(report));
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapDelete("/vpn/profile", (bool? takeover, VpnSession session, HttpContext httpContext) =>
{
    if (!session.TryDelete(takeover == true, PresentedTunnelToken(httpContext.Request), out var error))
    {
        var inUse = session.Status(includeToken: false);
        return Results.Json(new { error, exitDevice = inUse.ExitDevice }, statusCode: StatusCodes.Status409Conflict);
    }

    return Results.Ok(new { stored = false, enabled = false });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName)
    .AddEndpointFilter<VpnProfileRefusalFilter>();

app.Map("/vpn/tunnel", async (HttpContext httpContext, VpnTunnelHub hub, VpnSession session) =>
{
    if (session.ProfileUnreadable)
    {
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpContext.Response.WriteAsJsonAsync(new { error = "vpn exit is offline" });
        return;
    }

    if (!session.Enabled)
    {
        httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
        await httpContext.Response.WriteAsJsonAsync(new { error = "vpn is off" });
        return;
    }

    // The carrier websocket is authorised by the same Auth0 access token as
    // the other /vpn routes. The tunnel token is no longer required here so
    // it does not have to be published on GET /vpn (which is clear HTTP).
    var connectionId = ClientConnectionId(httpContext.Request);
    if (connectionId is null)
    {
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        await httpContext.Response.WriteAsJsonAsync(new { error = "X-Vardy-Connection is required" });
        return;
    }

    if (!httpContext.WebSockets.IsWebSocketRequest)
    {
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        await httpContext.Response.WriteAsJsonAsync(new { error = "websocket required" });
        return;
    }

    // Accept flushes the 101. ConnectAsync can return before this method continues,
    // so the tunnel is registered first and the socket is bound before the next await.
    if (!hub.TryRegister(connectionId, out var tunnel) || tunnel is null)
    {
        httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
        await httpContext.Response.WriteAsJsonAsync(new { error = "tunnel is already open" });
        return;
    }

    try
    {
        using var socket = await httpContext.WebSockets.AcceptWebSocketAsync();
        tunnel.Bind(socket);
        await tunnel.ReceiveLoopAsync(httpContext.RequestAborted);
    }
    finally
    {
        hub.Abandon(connectionId, tunnel);
    }
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapPost("/compute/host/start", async (HostStartBody body, HttpContext httpContext, ComputeHostAgent agent, ILogger<Program> requestLogger) =>
{
    if (agent.IsSharing)
    {
        return Results.Ok(new { sharing = true });
    }

    if (string.IsNullOrWhiteSpace(body.ApiBaseUrl))
    {
        return Results.BadRequest(new { error = "apiBaseUrl is required" });
    }

    var apiBaseUrl = body.ApiBaseUrl.Trim();
    var authorization = httpContext.Request.Headers.Authorization.ToString();
    try
    {
        await agent.StartAsync(apiBaseUrl, authorization, httpContext.RequestAborted, body.CorrelationId);
        httpContext.RequestServices.GetRequiredService<HostShareStore>().Save(
            new HostShareRecord(apiBaseUrl, authorization.Trim(), body.CorrelationId));
        return Results.Ok(new { sharing = true });
    }
    catch (InvalidOperationException ex)
    {
        requestLogger.LogWarning(ex, "Compute host start rejected");
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapGet("/compute/host/status", (ComputeHostAgent agent) =>
    Results.Ok(new { sharing = agent.IsSharing, inviteUsed = agent.InviteUsed })
).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapPost("/compute/host/stop", async (ComputeHostAgent agent, HostShareStore shareStore) =>
{
    shareStore.Clear();
    await agent.StopAsync();
    return Results.Ok(new { sharing = false });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

app.MapPost("/dns", async (DnsPreferenceBody body, IServiceProvider services, ILogger<Program> requestLogger) =>
{
    string? template = null;
    if (body.Enabled)
    {
        if (string.IsNullOrWhiteSpace(body.Resolver)
            || !IPAddress.TryParse(body.Resolver.Trim(), out var address))
        {
            return Results.BadRequest(new { error = "resolver IP is required when DoH is enabled" });
        }

        template = PlayDns.TemplateFor(address);
    }

    await StrategyPlugins.ApplyDnsAsync(services, template);

    requestLogger.LogInformation("DoH preference from client: doh={Doh}", PlayDns.DohFlag(template));
    return Results.Ok(new { doh = template is not null });
}).RequireAuthorization(StreamViewerAuthorization.PolicyName);

// Graceful browser manager shutdown on SIGTERM / SIGINT (no-op when not registered).
// System Chrome for /v2 is a child process; kill those trees if v2 is still in flight.
lifetime.ApplicationStopping.Register(() =>
{
    OpenedChromeShutdown.CloseAll();
    StrategyPlugins.DisposeAsync(app.Services).GetAwaiter().GetResult();
});
AppDomain.CurrentDomain.ProcessExit += (_, _) => OpenedChromeShutdown.CloseAll();

app.Run();

[SupportedOSPlatform("windows")]
static void ConfigureWindowsHost(WebApplicationBuilder builder)
{
    builder.Host.UseWindowsService();
    builder.Logging.AddEventLog(settings =>
    {
        // The callback is a separate method, so [SupportedOSPlatform] on
        // ConfigureWindowsHost does not cover these Windows-only setters.
        if (!OperatingSystem.IsWindows())
            return;

        settings.LogName = "Application";
        settings.SourceName = "VardyParty.LocalService";
    });
    builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.Information);
    builder.Logging.AddFilter<EventLogLoggerProvider>("Microsoft.AspNetCore", LogLevel.Warning);
    builder.Logging.AddFilter<EventLogLoggerProvider>("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
    builder.Logging.AddFilter<EventLogLoggerProvider>("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.None);
    builder.Logging.AddFilter<EventLogLoggerProvider>("Microsoft.AspNetCore.Http.Result", LogLevel.None);
}

static string CorrelationId(HttpRequest request) =>
    V2StreamResponse.NormalizeCorrelationId(request.Headers["X-Correlation-Id"].ToString());

// Proof the browser's VPN path leaves through the VPN: an IP echo through the same proxy,
// compared with this host's direct egress (logged; a match fails closed).
static async Task<VpnEgressCheck> VerifyVpnEgressAsync(
    HttpContext httpContext,
    VpnSession session,
    PopConnectProxy proxy,
    string connectionId,
    CancellationToken ct)
{
    var guard = httpContext.RequestServices.GetRequiredService<VpnEgressGuard>();
    VpnSelfTest.TryValidateStoredConf(session, out _, out _, out var mode);
    var exitDevice = session.Status(includeToken: false).ExitDevice;
    return await guard.VerifyAsync(connectionId, proxy.ProxyUrl, exitDevice, mode, ct, () => session.ExitIdentity(connectionId))
        .ConfigureAwait(false);
}

static IResult VpnRefused(ILogger logger, string route, string correlationId, string remoteIp, string? reason)
{
    logger.LogWarning("[{CorrelationId}] {Route} refused from {RemoteIp}: VPN is wanted ({Reason})", correlationId, route, remoteIp, reason);
    return Results.Json(new { error = reason }, statusCode: StatusCodes.Status503ServiceUnavailable);
}

static async Task<IResult> DisposeThen(PopConnectProxy? proxy, IResult result)
{
    if (proxy is not null)
    {
        await proxy.DisposeAsync();
    }

    return result;
}

static bool ClientWantsVpn(HttpRequest request) =>
    VpnPlaybackGate.ClientWantsVpn(request.Headers[VpnPlaybackGate.ClientVpnHeader].ToString());

static string? ClientConnectionId(HttpRequest request)
{
    var value = request.Headers["X-Vardy-Connection"].ToString().Trim();
    return value.Length == 0 ? null : value;
}

static string? PresentedTunnelToken(HttpRequest request)
{
    var value = request.Headers[VpnSession.TunnelTokenHeader].ToString().Trim();
    return value.Length == 0 ? null : value;
}

static void InsertLocalAppSettings(WebApplicationBuilder builder)
{
    // Testing hosts use WebApplicationFactory.UseSetting for Auth0; a developer
    // appsettings.Local.json must not override those values (or env/CLI).
    if (builder.Environment.IsEnvironment("Testing"))
        return;

    var sources = builder.Configuration.Sources;
    var insertAt = 0;
    for (var i = 0; i < sources.Count; i++)
    {
        if (sources[i] is JsonConfigurationSource json
            && json.Path is not null
            && json.Path.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            && !json.Path.Equals("appsettings.Local.json", StringComparison.OrdinalIgnoreCase))
        {
            insertAt = i + 1;
        }
    }

    // After appsettings*.json so Development overrides still apply, but before
    // user-secrets, environment variables, and command-line / UseSetting.
    // reloadOnChange is false: Auth0Settings and JwtBearer options bind once at startup.
    sources.Insert(insertAt, new JsonConfigurationSource
    {
        Path = "appsettings.Local.json",
        Optional = true,
        ReloadOnChange = false,
        FileProvider = builder.Environment.ContentRootFileProvider
    });
}

static bool IsHttpPortAvailable(int port)
{
    try
    {
        using var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        listener.Stop();
        return true;
    }
    catch (SocketException)
    {
        return false;
    }
}

static async Task ResumeSavedHostShareAsync(IServiceProvider services, CancellationToken cancellationToken)
{
    var store = services.GetRequiredService<HostShareStore>();
    var saved = store.Load();
    if (saved is null)
    {
        return;
    }

    var resumeLogger = services.GetRequiredService<ILoggerFactory>().CreateLogger("HostShareResume");
    resumeLogger.LogInformation("Resuming compute host sharing after restart");
    try
    {
        await services.GetRequiredService<ComputeHostAgent>()
            .StartAsync(saved.ApiBaseUrl, saved.Authorization, cancellationToken, saved.CorrelationId)
            .ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        if (HostShareResume.ShouldForget(ex))
        {
            store.Clear();
            resumeLogger.LogWarning("Saved host sharing was rejected; share again from the Windows client");
            return;
        }

        resumeLogger.LogWarning(ex, "Could not resume host sharing");
    }
}

public partial class Program;

sealed record DnsPreferenceBody(bool Enabled, string? Resolver);

sealed record VpnProfileBody(string? Conf, bool Takeover = false);

sealed record VpnEnableBody(string? ListenHost, int ListenPort, bool Takeover = false, bool OwnerKeepsKey = false, string? ExitCertSha256 = null);

sealed record VpnDisableBody(bool Takeover = false);

sealed record VpnReadyBody(bool Ready);

sealed record VpnStageBody(string? Stage, string? FailedAt = null, string? Reason = null);

sealed class HostStartBody
{
    public string? ApiBaseUrl { get; set; }
    public string? CorrelationId { get; set; }
}

