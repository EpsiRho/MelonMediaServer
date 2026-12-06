using System.Reflection;
using System.Security.Claims;
using MongoDB.Driver;
using System.Security.Cryptography.X509Certificates;
using Melon.LocalClasses;
using Melon.LocalClasses.Networking;
using Melon.Models;
using MelonLib.API;
using MelonInstaller.Classes;
using MelonWebApi.Middleware;
using MelonWebApi.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Threading.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Serilog;

namespace MelonWebApi
{
    public static class Program
    {
        private static readonly HttpClient UpdateDownloads = new();
        public static MWebApi mWebApi;
        public const string Version = "0.9.0.1";
        public const string Branch = "Beta";
        public const string AuthRateLimit = "auth", AnonymousArtRateLimit = "anonymous-art";
        public const long MaxRequestBodyBytes = 1024 * 1024;

        /// <summary>
        /// One server per data folder. After an update on Linux/macOS the new server is started before the old one has
        /// exited (--updated), so it waits for the folder to be let go.
        /// </summary>
        private static FileStream OpenLock(TimeSpan wait)
        {
            var deadline = DateTime.UtcNow + wait;
            while (true)
            {
                try
                {
                    return new FileStream(Path.Combine(StateManager.melonPath, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(500); }
            }
        }

        public static async Task<int> Main(string[] args)
        {
            // Response models are projections of the stored documents; tolerate fields they don't declare
            // instead of failing the whole request (e.g. Collection.StaticMembership broke collections/search).
            MongoDB.Bson.Serialization.Conventions.ConventionRegistry.Register("MelonIgnoreExtraElements",
                new MongoDB.Bson.Serialization.Conventions.ConventionPack { new MongoDB.Bson.Serialization.Conventions.IgnoreExtraElementsConvention(true) }, _ => true);
            StateManager.Version = Version;
            StateManager.Branch = Branch;
            StateManager.ParseArgs(args);
            if (StateManager.LaunchArgs.ContainsKey("version"))
            {
                Console.WriteLine(Version);
                return 0;
            }
            var admin = ServerAdministration.Instance;
            // The bundle root holds Server (this exe), Controller, CLI and Installer.
            var bundleRoot = new DirectoryInfo(AppContext.BaseDirectory).Parent!.FullName;
            admin.Updates = new UpdateHooks(
                Stage: (url, digest, progress, verifying) => BundleUpdate.Stage(UpdateDownloads, bundleRoot, url, digest, null, progress, verifying),
                SwapInPlace: BundleUpdate.SwapInPlace,
                LaunchWindowsSwap: stage => BundleUpdate.LaunchWindowsSwap(stage, Environment.ProcessId, StateManager.melonPath,
                    Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()),
                IsBundleAsset: BundleUpdate.IsBundleAsset,
                CleanStale: () => BundleUpdate.CleanStale(bundleRoot));
            if (StateManager.LaunchArgs.ContainsKey("help"))
            {
                foreach (var option in admin.GetHelp()) Console.WriteLine($"{option.Key}  {option.Value}");
                return 0;
            }
            if (StateManager.LaunchArgs.ContainsKey("openFolder"))
            {
                Console.WriteLine(StateManager.melonPath);
                return 0;
            }
            if (StateManager.LaunchArgs.TryGetValue("dataPath", out var path))
                StateManager.melonPath = Path.GetFullPath(path);
            Directory.CreateDirectory(StateManager.melonPath);
            using var ownership = OpenLock(StateManager.LaunchArgs.ContainsKey("updated") ? TimeSpan.FromMinutes(1) : TimeSpan.Zero);
            if (StateManager.LaunchArgs.ContainsKey("setup"))
                Console.WriteLine("Open a local controller to configure MongoDB and create the first administrator.");
            bool restart, updateSettled = false;
            do
            {
                restart = false;
                using var stopping = new CancellationTokenSource();
                void Shutdown(bool again) { restart = again; stopping.Cancel(); }
                void Interrupt(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; Shutdown(false); }
                mWebApi = new MWebApi();
                StateManager.Initialize(mWebApi);
                admin.BeginRun();
                // Secrets in request URLs (?jwt= media tokens, old ?password= logins) are masked before any sink sees them.
                // The file rolls at the configured size and only the newest files are kept.
                var logLimits = StateManager.MelonSettings;
                Log.Logger = new LoggerConfiguration().Enrich.With<LogRedaction>()
                    .WriteTo.File(Path.Combine(StateManager.melonPath, "MelonWebLogs.txt"),
                        fileSizeLimitBytes: Math.Clamp(logLimits?.LogFileMegabytes ?? 100, 1, 1024) * 1024L * 1024,
                        rollOnFileSizeLimit: true, retainedFileCountLimit: Math.Clamp(logLimits?.LogFilesKept ?? 5, 1, 100))
                    .WriteTo.Console().CreateLogger();
                if (!updateSettled) { updateSettled = true; admin.FinishUpdate(); }
                admin.ShutdownRequested += Shutdown;
                Console.CancelKeyPress += Interrupt;
                var control = new LocalControllerServer(admin, LocalControllerClient.GetPipeName(StateManager.melonPath)).RunAsync(stopping.Token);
                var cleaner = Task.CompletedTask;
                var network = Task.CompletedTask;
                var tagWriter = Task.CompletedTask;
                var purge = Task.CompletedTask;
                var loudness = Task.CompletedTask;
                var collections = Task.CompletedTask;
                try
                {
                    if (control.IsFaulted) await control;
                    try { admin.ConnectDatabase(); }
                    catch (Exception ex) { Log.Warning("Database unavailable ({ErrorType}). Local management is available.", ex.GetType().Name); }
                    admin.ReloadPlugins(true);
                    cleaner = QueuesCleaner.RunAsync(stopping.Token);
                    network = RemoteAccessService.RunAsync(stopping.Token);
                    tagWriter = TagWriter.RunAsync(stopping.Token);
                    purge = LibraryEditor.RunPurgeAsync(stopping.Token);
                    loudness = LoudnessService.Instance.RunAsync(stopping.Token);
                    collections = CollectionUpdater.RunAsync(stopping.Token);
                    var web = RunWebAsync(stopping.Token);
                    if (await Task.WhenAny(web, control) == control)
                    {
                        stopping.Cancel();
                        await control;
                    }
                    await web;
                }
                finally
                {
                    stopping.Cancel();
                    await control;
                    await cleaner;
                    await tagWriter;
                    await purge;
                    await loudness;
                    await collections;
                    try { await network; } catch (Exception ex) { Log.Warning(ex, "Remote Access stopped with an error."); }
                    while (MelonScanner.Scanning) await Task.Delay(100);
                    admin.UnloadPlugins();
                    StateManager.DbClient?.Dispose();
                    Log.CloseAndFlush();
                    admin.ShutdownRequested -= Shutdown;
                    Console.CancelKeyPress -= Interrupt;
                }
            } while (restart);
            return 0;
        }

        private static async Task RunWebAsync(CancellationToken stopping)
        {
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    ApplicationName = typeof(Program).Assembly.GetName().Name,
                    ContentRootPath = AppContext.BaseDirectory
                });
                builder.WebHost.UseStaticWebAssets();

                // The models are plain DTOs without nullable annotations: a field a client leaves null (e.g. a track's Chapters
                // on files scanned before chapters existed) must not fail validation as "required".
                builder.Services.AddControllers(o =>
                {
                    o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
                    o.Filters.Add<PagingLimits>();
                }).AddNewtonsoftJson();

                // Clients behind a local reverse proxy or tunnel arrive from loopback; take their address from
                // X-Forwarded-For (trusted from loopback only, the framework default) so rate limits apply per client.
                builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor);

                builder.Services.AddRateLimiter(o =>
                {
                    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                    // Sign-in, invite and reset endpoints: per client address.
                    o.AddPolicy(AuthRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
                    // Artwork without a token (resizing costs CPU): per client address; signed-in callers aren't limited.
                    o.AddPolicy(AnonymousArtRateLimit, context => context.User.Identity?.IsAuthenticated == true
                        ? RateLimitPartition.GetNoLimiter("signed-in")
                        : RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                            _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
                });

                builder.Logging.ClearProviders();

                // Automatic: HTTPS with Melon's own certificate, which apps pin by fingerprint, and an HTTP port that serves the
                // home network only when plain HTTP is turned on (otherwise just the identity check). Outside addresses are refused
                // unless Remote Access is on (NetworkGate). Custom: as set up by hand.
                bool automatic = RemoteAccessService.Automatic;
                if (automatic)
                {
                    var settings = StateManager.MelonSettings;
                    _ = NetworkIdentity.Certificate; // made (or its upgrade scheduled) now, not on the first connection
                    builder.WebHost.ConfigureKestrel(options =>
                    {
                        options.ListenAnyIP(settings.HttpPort);
                        // Read per handshake, so a scheduled certificate upgrade takes effect without a restart.
                        options.ListenAnyIP(settings.HttpsPort, listen => listen.UseHttps(https =>
                            https.ServerCertificateSelector = (_, _) => NetworkIdentity.Certificate));
                    });
                }
                else
                {
                    builder.WebHost.UseUrls(StateManager.MelonSettings.ListeningURL);
                    var sslConfig = Security.GetSSLConfig();
                    if (!string.IsNullOrEmpty(sslConfig.PathToCert))
                    {
                        if (Security.VerifySSLConfig(sslConfig) != "Valid") throw new InvalidOperationException("Invalid HTTPS certificate.");
                        var certificate = X509CertificateLoader.LoadPkcs12FromFile(sslConfig.PathToCert, sslConfig.Password);
                        if (!NetworkIdentity.IsCurrentStrength(certificate))
                            Log.Warning("The HTTPS certificate uses a key that's no longer recommended. Replace it with an ECDSA P-384 or RSA 3072-bit certificate.");
                        builder.WebHost.ConfigureKestrel(options => options.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate));
                    }
                }
                builder.Host.UseSerilog();
                builder.Host.UseWindowsService();

                builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                        .AddJwtBearer(x =>
                        {
                            x.RequireHttpsMetadata = false; // Set to true in production
                            x.SaveToken = true;
                            x.TokenValidationParameters = new TokenValidationParameters
                            {
                                ValidateIssuerSigningKey = true,
                                // Resolved per request: "sign out every device" swaps the key while the server runs.
                                IssuerSigningKeyResolver = (_, _, _, _) => [new SymmetricSecurityKey(StateManager.JWTKey)],
                                ClockSkew = TimeSpan.FromMinutes(1),
                                ValidateIssuer = false,
                                ValidateAudience = false
                            };
                            x.Events = new JwtBearerEvents
                            {
                                OnTokenValidated = async context =>
                                {
                                    var principal = context.Principal!;
                                    var id = principal.FindFirstValue(ClaimTypes.UserData);
                                    var failure = TokenRules.Check(context.HttpContext, principal);
                                    if (failure != null) { context.Fail(failure); return; }
                                    var account = await StateManager.DbClient.GetDatabase("Melon").GetCollection<User>("Users")
                                        .Find(u => u._id == id).Project(u => new { u.Password, u.Type, u.Username }).FirstOrDefaultAsync(context.HttpContext.RequestAborted);
                                    if (account == null || account.Username != principal.Identity?.Name || !principal.IsInRole(account.Type) ||
                                        principal.FindFirstValue("melon_session") != Security.SessionStamp(account.Password))
                                        context.Fail("Account credentials have changed.");
                                },
                                OnMessageReceived = context =>
                                {
                                    // First, check if the token is present in the Authorization header
                                    var authHeader = context.Request.Headers["Authorization"].ToString();
                                    if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                                    {
                                        context.Token = authHeader.Substring("Bearer ".Length).Trim();
                                    }
                                    else
                                    {
                                        // If not found, check if the token is present in the query string
                                        var token = context.Request.Query["jwt"];
                                        if (!string.IsNullOrEmpty(token))
                                        {
                                            context.Token = token;
                                            context.HttpContext.Items[TokenRules.FromQueryKey] = true;
                                        }
                                    }

                                    return Task.CompletedTask;
                                }
                            };
                        });
                builder.Services.Configure<KestrelServerOptions>(options =>
                {
                    options.AllowSynchronousIO = false;
                    // Requests are small JSON or query strings; endpoints that take uploads raise this with [RequestSizeLimit].
                    options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
                });

                await using var app = builder.Build();

                app.Use(NetworkGate.Outer);
                app.UseForwardedHeaders();
                app.Use(NetworkGate.Inner);
                app.UseAuthentication();
                // Security events recorded during this request name the caller and their address.
                app.Use((context, next) =>
                {
                    SecurityLog.SetOrigin(context.User.FindFirstValue(ClaimTypes.UserData), context.Connection.RemoteIpAddress?.ToString());
                    return next(context);
                });
                app.UseAuthorization();
                app.UseRateLimiter();
                // Automatic mode answers plain HTTP itself (NetworkGate), and a redirect to a self-signed address wouldn't help.
                if (!automatic) app.UseHttpsRedirection();
                app.UseMiddleware<PluginMiddleware>();

                var webSocketOptions = new WebSocketOptions
                {
                    KeepAliveInterval = TimeSpan.FromMinutes(2)
                };

                app.UseWebSockets(webSocketOptions);

                app.MapControllers();

                app.UseStaticFiles();

                await app.RunAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                Log.Error(ex, "Web listener unavailable. Correct settings through local management and restart.");
                try { await Task.Delay(Timeout.Infinite, stopping); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            }
        }
    }
}
