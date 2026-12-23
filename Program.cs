
using System.Text.Json.Nodes;

using System.Net;
using System.Net.Http.Headers;

using Microsoft.AspNetCore.HttpOverrides;

using DRMCheckIn.Services;

var builder = WebApplication.CreateBuilder(args);


// Add services to the container.
builder.Services.AddControllersWithViews();

builder.Services.AddHttpContextAccessor();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;

    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(24);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.Path = "/";
    options.Cookie.SameSite = SameSiteMode.Lax;
});

var apiDomain = Environment.GetEnvironmentVariable("APIDomain");
var bearerToken = Environment.GetEnvironmentVariable("ApiBearerToken");

if (string.IsNullOrWhiteSpace(apiDomain))
{
    throw new InvalidOperationException(
        "ApiSettings:APIDomain is not configured.");
}

if (string.IsNullOrWhiteSpace(bearerToken))
{
    throw new InvalidOperationException(
        "ApiSettings:BearerToken is not configured.");
}

builder.Services.AddTransient<DRMApiLoggingHandler>();

builder.Services.AddHttpClient(ActivityLogService.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(4);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 20,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        SslOptions =
        {
            CertificateRevocationCheckMode =
                System.Security.Cryptography.X509Certificates
                    .X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback =
                (sender, cert, chain, errors) => true
        }
    });

builder.Services.AddSingleton<ActivityLogService>();

var isCheckCert = string.Equals(
    Environment.GetEnvironmentVariable("isCheckCert"),
    "true",
    StringComparison.OrdinalIgnoreCase);

var httpClientBuilder = builder.Services
    .AddHttpClient("DRMApi", client =>
    {
        client.BaseAddress =
            new Uri($"{apiDomain.TrimEnd('/')}/DrmCheckIn/api/");

        client.Timeout = TimeSpan.FromSeconds(30);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", bearerToken);
    })
    .ConfigurePrimaryHttpMessageHandler((sp) =>
    {
        var connLogger = sp
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("DRMApi.Connect");

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,

            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 50,

            ConnectTimeout = TimeSpan.FromSeconds(15)
        };

        handler.ConnectCallback = async (ctx, ct) =>
        {
            string hostName = ctx.DnsEndPoint.Host;
            int port = ctx.DnsEndPoint.Port;

            var swDns = System.Diagnostics.Stopwatch.StartNew();

            System.Net.IPAddress[] addresses =
                await System.Net.Dns.GetHostAddressesAsync(hostName, ct);

            swDns.Stop();
            long dnsMs = swDns.ElapsedMilliseconds;

            var ordered = addresses
                .OrderBy(a =>
                    a.AddressFamily
                        == System.Net.Sockets.AddressFamily.InterNetwork
                            ? 0
                            : 1)
                .ToArray();

            var swConn = System.Diagnostics.Stopwatch.StartNew();

            Exception? connectError = null;
            System.Net.IPAddress? usedAddress = null;
            System.Net.Sockets.Socket? connectedSocket = null;

            foreach (var addr in ordered)
            {
                var socket = new System.Net.Sockets.Socket(
                    System.Net.Sockets.SocketType.Stream,
                    System.Net.Sockets.ProtocolType.Tcp)
                {
                    NoDelay = true
                };

                try
                {
                    using var attemptCts =
                        CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(10));

                    await socket.ConnectAsync(addr, port, attemptCts.Token);
                    usedAddress = addr;
                    connectedSocket = socket;
                    break;
                }
                catch (Exception exAddr)
                {
                    socket.Dispose();

                    if (ct.IsCancellationRequested)
                    {
                        throw;
                    }

                    connectError = exAddr;
                    connLogger.LogWarning(
                        "[CONNECT] {Host}:{Port} addr={Addr} " +
                        "FAILED after {Ms}ms: {Err}",
                        hostName, port, addr,
                        swConn.ElapsedMilliseconds,
                        exAddr.Message);
                }
            }

            if (connectedSocket == null)
            {
                throw connectError
                    ?? new System.Net.Sockets.SocketException();
            }

            swConn.Stop();

            connLogger.LogInformation(
                "[CONNECT] {Host}:{Port} OPENED NEW connection " +
                "dns={DnsMs}ms connect={ConnectMs}ms " +
                "addrCount={Count} usedAddr={Used}",
                hostName, port, dnsMs,
                swConn.ElapsedMilliseconds,
                ordered.Length, usedAddress);

            try
            {
                return new System.Net.Sockets.NetworkStream(
                    connectedSocket, ownsSocket: true);
            }
            catch
            {
                connectedSocket.Dispose();
                throw;
            }
        };

        if (!isCheckCert)
        {
            handler.SslOptions.CertificateRevocationCheckMode =
                System.Security.Cryptography.X509Certificates
                    .X509RevocationMode.NoCheck;

            handler.SslOptions.RemoteCertificateValidationCallback =
                (sender, cert, chain, errors) => true;
        }

        return handler;
    })
    .AddHttpMessageHandler<DRMApiLoggingHandler>();

builder.Services.AddScoped<DRMService>();

builder.Services.AddHttpClient("Api", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() =>
{
    var handler = new SocketsHttpHandler();
    if (!isCheckCert)
    {
        handler.SslOptions.CertificateRevocationCheckMode =
            System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        handler.SslOptions.RemoteCertificateValidationCallback =
            (sender, cert, chain, errors) => true;
    }
    return handler;
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();

app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();


app.Run();
