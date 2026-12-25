
using System.Text.Json.Nodes;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.HttpOverrides;
using DRMCheckIn.Services;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();

builder.Services.AddHttpContextAccessor();

var pathBase = Environment.GetEnvironmentVariable("PathBase");

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;

    options.KnownIPNetworks.Clear();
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

var isCheckCert = string.Equals(
    Environment.GetEnvironmentVariable("isCheckCert"),
    "true",
    StringComparison.OrdinalIgnoreCase);

var pfxPath = Environment.GetEnvironmentVariable("Path_Cert");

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

        var logPfxPath = string.IsNullOrWhiteSpace(pfxPath)
            ? null
            : Path.GetFullPath(
                pfxPath,
                builder.Environment.ContentRootPath);

        connLogger.LogInformation(
            "[CERT-CONFIG] IsCheckCert={CheckCert}, HasPfxPath={HasPfxPath}, PfxExists={PfxExists}",
            isCheckCert,
            !string.IsNullOrWhiteSpace(pfxPath),
            logPfxPath != null && File.Exists(logPfxPath));
            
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

                var passCert = Environment.GetEnvironmentVariable("Pass_Cert");

                try
                {
                    // EphemeralKeySet: ไม่เก็บ private key ลงดิสก์
                    var pfxCerts = System.Security.Cryptography
                        .X509Certificates.X509CertificateLoader
                        .LoadPkcs12CollectionFromFile(
                            fullPfxPath,
                            // Pass_Cert ว่าง/ไม่ตั้ง = เปิดแบบไม่ใส่รหัส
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
                        "[CERT] Loaded {Count} cert(s) from Path_Cert: {Path}",
                        pfxCerts.Count, fullPfxPath);
                }
                catch (Exception exPfx)
                {
                    pfxLoaded = false;
                    // ห้าม log Pass_Cert
                    connLogger.LogWarning(
                        "[CERT] Cannot load Path_Cert {Path}: {Err}",
                        fullPfxPath, exPfx.GetType().Name);
                }
            }

            handler.SslOptions.RemoteCertificateValidationCallback =
                (sender, cert, chain, errors) =>
                {
                    connLogger.LogWarning(
                    "[SSL-DEBUG] Callback invoked. Errors={Errors}, Subject={Subject}",
                    errors,
                    cert?.Subject ?? "NULL");

                    if (cert == null)
                        return false;

                    using var debugCert = new X509Certificate2(cert);

                    var debugHash = debugCert.GetCertHashString(
                        HashAlgorithmName.SHA256);

                    connLogger.LogWarning(
                        "[SSL-DEBUG] Server Thumbprint SHA256={Hash}",
                        debugHash);

                    foreach (var t in trustedCerts)
                    {
                        connLogger.LogWarning(
                            "[SSL-DEBUG] PFX Subject={Subject}, SHA256={Hash}",
                            t.Subject,
                            t.GetCertHashString(HashAlgorithmName.SHA256));
                    }

                    // โหลด Path_Cert ไม่ได้ = ปฏิเสธทุกการเชื่อมต่อ (fail closed)
                    if (!pfxLoaded || cert == null)
                    {
                        return false;
                    }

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
    });

builder.Services.AddScoped<DRMService>();

var app = builder.Build();

#region ReletivePath

app.UseForwardedHeaders();

#region ตัด script hot-reload / Browser Link

app.Use(async (context, next) =>
{
    string path = context.Request.Path.Value ?? string.Empty;

    bool isDevInjectEndpoint =
        path.Contains("_vs/browserLink", StringComparison.OrdinalIgnoreCase)
        || path.Contains("aspnetcore-browser-refresh", StringComparison.OrdinalIgnoreCase)
        || path.Contains("browserLink", StringComparison.OrdinalIgnoreCase);

    if (isDevInjectEndpoint)
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return;
    }

    await next();
});

app.Use(async (context, next) =>
{
    var originalBody = context.Response.Body;

    using var buffer = new MemoryStream();
    context.Response.Body = buffer;

    try
    {
        await next();

        buffer.Seek(0, SeekOrigin.Begin);

        var contentType = context.Response.ContentType ?? string.Empty;

        if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(
                buffer,
                System.Text.Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                leaveOpen: true);

            string html = await reader.ReadToEndAsync();

            string cleaned = System.Text.RegularExpressions.Regex.Replace(
                html,
                @"<script[^>]*aspnetcore-browser-refresh[^>]*>.*?</script>",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline
                | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned,
                @"<script[^>]*browserLink[^>]*>.*?</script>",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline
                | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned,
                @"<script[^>]*/_framework/aspnetcore-browser-refresh\.js[^>]*>.*?</script>",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline
                | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var bytes = System.Text.Encoding.UTF8.GetBytes(cleaned);

            context.Response.Body = originalBody;
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes);
        }
        else
        {
            buffer.Seek(0, SeekOrigin.Begin);
            context.Response.Body = originalBody;
            await buffer.CopyToAsync(originalBody);
        }
    }
    finally
    {
        context.Response.Body = originalBody;
    }
});

#endregion

app.Use(async (context, next) =>
{
    var forwardedPrefix =
        context.Request.Headers["X-Forwarded-Prefix"].ToString();

    var effectivePrefix =
        !string.IsNullOrEmpty(forwardedPrefix)
            ? forwardedPrefix
            : pathBase;

    if (!string.IsNullOrEmpty(effectivePrefix))
    {
        effectivePrefix = "/" + effectivePrefix.Trim('/');
        context.Request.PathBase = effectivePrefix;

        if (context.Request.Path.StartsWithSegments(
                effectivePrefix, out var remainingPath))
        {
            context.Request.Path = remainingPath;
        }
    }

    await next();
});

#endregion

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
