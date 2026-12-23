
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

var pfxPath = Environment.GetEnvironmentVariable("PATH_CERT");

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
        else if (!string.IsNullOrWhiteSpace(pfxPath))
        {

            var trustedCerts = new System.Security.Cryptography
                .X509Certificates.X509Certificate2Collection();
            var pfxLoaded = false;

            {
                // path แบบ relative อ้างอิงจาก ContentRoot (โฟลเดอร์ Frontend / Docker /app)
                var fullPfxPath = Path.GetFullPath(
                    pfxPath, builder.Environment.ContentRootPath);

                var passCert = Environment.GetEnvironmentVariable("PASS_CERT");

                try
                {
                    // EphemeralKeySet: ไม่เก็บ private key ลงดิสก์
                    var pfxCerts = System.Security.Cryptography
                        .X509Certificates.X509CertificateLoader
                        .LoadPkcs12CollectionFromFile(
                            fullPfxPath,
                            // PASS_CERT ว่าง/ไม่ตั้ง = เปิดแบบไม่ใส่รหัส
                            string.IsNullOrWhiteSpace(passCert)
                                ? null : passCert,
                            System.Security.Cryptography.X509Certificates
                                .X509KeyStorageFlags.EphemeralKeySet);

                    // เก็บเฉพาะ public cert (ไม่ถือ private key)
                    foreach (var pfxCert in pfxCerts)
                    {
                        trustedCerts.Add(
                            System.Security.Cryptography.X509Certificates
                                .X509CertificateLoader
                                .LoadCertificate(pfxCert.RawData));
                        pfxCert.Dispose();
                    }

                    pfxLoaded = trustedCerts.Count > 0;

                    connLogger.LogInformation(
                        "[CERT] Loaded {Count} cert(s) from PATH_CERT: {Path}",
                        pfxCerts.Count, fullPfxPath);
                }
                catch (Exception exPfx)
                {
                    pfxLoaded = false;
                    // ห้าม log PASS_CERT
                    connLogger.LogWarning(
                        "[CERT] Cannot load PATH_CERT {Path}: {Err}",
                        fullPfxPath, exPfx.GetType().Name);
                }
            }

            handler.SslOptions.RemoteCertificateValidationCallback =
                (sender, cert, chain, errors) =>
                {
                    // โหลด PATH_CERT ไม่ได้ = ปฏิเสธทุกการเชื่อมต่อ (fail closed)
                    if (!pfxLoaded || cert == null)
                    {
                        return false;
                    }

                    // ยกเว้นได้เฉพาะชื่อโฮสต์ไม่ตรง (SAN ไม่มี IP) และ chain error
                    // ที่ตรวจต่อด้วย CustomRootTrust; error อื่นปฏิเสธ
                    var allowedErrors =
                        System.Net.Security.SslPolicyErrors
                            .RemoteCertificateNameMismatch
                        | System.Net.Security.SslPolicyErrors
                            .RemoteCertificateChainErrors;
                    if ((errors & ~allowedErrors) != 0)
                    {
                        return false;
                    }

                    using var leaf =
                        new System.Security.Cryptography.X509Certificates
                            .X509Certificate2(cert);

                    // pinning: leaf ต้องตรงกับ cert ใบใดใบหนึ่งใน pfx (SHA-256)
                    var leafHash = leaf.GetCertHashString(
                        System.Security.Cryptography.HashAlgorithmName.SHA256);
                    var pinned = false;
                    foreach (var t in trustedCerts)
                    {
                        if (string.Equals(
                                t.GetCertHashString(
                                    System.Security.Cryptography
                                        .HashAlgorithmName.SHA256),
                                leafHash,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            pinned = true;
                            break;
                        }
                    }
                    if (!pinned)
                    {
                        return false;
                    }

                    var nowUtc = DateTime.UtcNow;
                    if (nowUtc < leaf.NotBefore.ToUniversalTime()
                        || nowUtc > leaf.NotAfter.ToUniversalTime())
                    {
                        return false;
                    }

                    if ((errors & System.Net.Security.SslPolicyErrors
                            .RemoteCertificateChainErrors) == 0)
                    {
                        // chain ผ่านแล้ว (เหลือแค่ชื่อไม่ตรงหรือไม่มี error)
                        return true;
                    }

                    using var customChain =
                        new System.Security.Cryptography.X509Certificates
                            .X509Chain();
                    customChain.ChainPolicy.TrustMode =
                        System.Security.Cryptography.X509Certificates
                            .X509ChainTrustMode.CustomRootTrust;
                    customChain.ChainPolicy.CustomTrustStore
                        .AddRange(trustedCerts);
                    customChain.ChainPolicy.RevocationMode =
                        System.Security.Cryptography.X509Certificates
                            .X509RevocationMode.NoCheck;

                    return customChain.Build(
                        new System.Security.Cryptography.X509Certificates
                            .X509Certificate2(cert));
                };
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
