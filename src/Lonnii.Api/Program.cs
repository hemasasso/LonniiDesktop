using Microsoft.AspNetCore.Connections;
using System.Net.Sockets;
using Lonnii.Data;
using Lonnii.Data.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

// Note: issuing a customer's credentials file lives in tools/Lonnii.Setup, not here.
// Local-mode customers receive this program, so a licence generator inside it would let a
// shop grant itself any number of machines.

// The live PostgreSQL holds Lonnii Business's plain "timestamp" columns, written by Node with no
// time zone attached. Npgsql 6+ refuses to write a DateTime whose Kind is Unspecified (every
// date built from a calendar date, e.g. a filter range) or Utc into a column of the other kind,
// which turned every dated query and every new sale into a 500. The legacy behaviour accepts
// both, as Npgsql 5 did. Must be set before the first Npgsql use. SQLite is unaffected.
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

// --- Where the data lives -------------------------------------------------
// The database stays on the host laptop and is never copied to a client. ProgramData is
// used rather than a user profile so the API can run as a service later without the file
// moving, and so backups have one fixed path to target.
var dataDirectory = builder.Configuration["Lonnii:DataDirectory"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lonnii");
Directory.CreateDirectory(dataDirectory);

var databasePath = Path.Combine(dataDirectory, "lonnii.db");

// A host's API runs with no console, so the log also goes to a file beside the data.
builder.Logging.AddProvider(
    new Lonnii.Api.Features.Infrastructure.FileLoggerProvider(Path.Combine(dataDirectory, "logs")));

// Local mode unless told otherwise, so an existing host laptop keeps working untouched.
var databaseOptions = new DatabaseOptions();
builder.Configuration.GetSection(DatabaseOptions.SectionName).Bind(databaseOptions);
databaseOptions.Validate();

// A shop's computer runs on its own SQLite file, never PostgreSQL: the licence rules treat a PostgreSQL
// installation as our own server, so a shop that moved its data into one would never be locked.
if (Lonnii.Api.Features.Infrastructure.ShippedHost.IsShipped && databaseOptions.IsPostgres)
    throw new InvalidOperationException(
        "Cette version de Lonnii est celle des boutiques : elle fonctionne uniquement avec sa base locale.");

builder.Services.AddSingleton(databaseOptions);

// The server's own database. On a shop's host that is its SQLite file; on the licence server it
// is the live PostgreSQL.
void ConfigureControlDb(DbContextOptionsBuilder options)
{
    if (databaseOptions.IsPostgres)
        options.UseNpgsql(databaseOptions.ConnectionString);
    else
        // Foreign keys are off by default in SQLite; the schema relies on them.
        options.UseSqlite($"Data Source={databasePath};Foreign Keys=True");
}

builder.Services.AddHttpContextAccessor();

// Every save on this host is reported here (see DataChangeSignal): it wakes the cloud backup today,
// and is where live sync will listen.
builder.Services.AddSingleton<Lonnii.Api.Features.Sync.DataChangeSignal>();
builder.Services.AddSingleton<Lonnii.Api.Features.Sync.DataChangeInterceptor>();

// A remote session (an administrator viewing an online shop from afar) reads the shop's copy of
// its data instead: RemoteRoutingMiddleware leaves the copy's path on the request, and every
// context created for that request is pointed at it. Everything else uses the server's database.
builder.Services.AddDbContext<LonniiDbContext>((services, options) =>
{
    var replicaPath = services.GetService<IHttpContextAccessor>()?.HttpContext?
        .Items[Lonnii.Api.Features.Remote.RemoteKeys.ReplicaPath] as string;

    if (replicaPath is not null)
        options.UseSqlite($"Data Source={replicaPath};Foreign Keys=True");
    else
    {
        ConfigureControlDb(options);
        // Only this host's own data: a shop's copy read from afar is not ours to send anywhere.
        options.AddInterceptors(services.GetRequiredService<Lonnii.Api.Features.Sync.DataChangeInterceptor>());
    }
});

var controlOptionsBuilder = new DbContextOptionsBuilder<LonniiDbContext>();
ConfigureControlDb(controlOptionsBuilder);
builder.Services.AddSingleton(new Lonnii.Api.Features.Remote.ControlDbOptions(controlOptionsBuilder.Options));
builder.Services.AddScoped<Lonnii.Api.Features.Remote.ControlDb>();

// --- Authentication -------------------------------------------------------
var jwtOptions = new JwtOptions();
builder.Configuration.GetSection(JwtOptions.SectionName).Bind(jwtOptions);

if (string.IsNullOrWhiteSpace(jwtOptions.Secret))
    jwtOptions.Secret = TokenService.LoadOrCreateSecret(Path.Combine(dataDirectory, "jwt.key"));

var tokenService = new TokenService(jwtOptions);
builder.Services.AddSingleton(jwtOptions);
builder.Services.AddSingleton(tokenService);

var authentication = builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => options.TokenValidationParameters = tokenService.ValidationParameters);

builder.Services.AddAuthorization();

// The admin dashboard's own tokens, for /api/admin only (licence server). See DashboardAdminAuth.
builder.AddDashboardAdminAuth(authentication);

// --- Application services -------------------------------------------------
// Reaches our licence server during first launch. Short timeout: a shop waiting on setup
// needs an answer or a clear failure, not a two-minute hang.
builder.Services.AddHttpClient<ILicenceServer, HttpLicenceServer>(
    client => client.Timeout = TimeSpan.FromSeconds(20));

builder.Services.AddScoped<PrivilegeResolver>();
builder.Services.AddScoped<DatabaseSeeder>();
builder.Services.AddSingleton<Lonnii.Api.Features.Live.ShopChangeNotifier>();
builder.Services.AddSingleton<Lonnii.Api.Features.Print.PrintQueue>();
builder.Services.AddScoped<Lonnii.Api.Features.Print.PrintRelay>();
builder.Services.AddSingleton<Lonnii.Api.Features.Auth.LoginThrottle>();
builder.Services.AddScoped<GroupSessionService>();
// Who the caller is and whether the shop's licence is current are facts of the server's own
// database, even when the request's data comes from a shop's copy.
builder.Services.AddScoped<Lonnii.Api.Features.Remote.RemoteCommandApplier>();
builder.Services.AddScoped<Lonnii.Api.Features.Remote.RemoteRequestReplayer>();
// A change made from afar is replayed through this host's own API, so it meets every check it would at the shop.
builder.Services.AddHttpClient(Lonnii.Api.Features.Remote.RemoteRequestReplayer.HttpClientName, client =>
{
    client.BaseAddress = new Uri($"http://127.0.0.1:{builder.Configuration.GetValue("Lonnii:Port", 5280)}/");
    client.Timeout = TimeSpan.FromMinutes(2);
});
// The newest licence issue time and latest moment seen, kept in the registry and a file outside the
// data folder: shop computers only, decided by the build
// (not ShippedHost.IsShipped, which the tests flip) so development and tests never write to the
// registry of the machine they run on.
if (Lonnii.Api.Features.Infrastructure.ShippedHost.CompiledAsShipped && OperatingSystem.IsWindows())
    builder.Services.AddSingleton<ILicenceWatermark, HostLicenceWatermark>();
builder.Services.AddScoped<LicenceGuard>(services =>
    // The key that licences are checked against is built in (LicenceToken.PublicKey), never read
    // from configuration: a key a shop could set is a key a shop could sign its own licence with.
    new LicenceGuard(
        services.GetRequiredService<Lonnii.Api.Features.Remote.ControlDb>().Db,
        watermark: services.GetService<ILicenceWatermark>(),
        security: services.GetService<HostSecurityLog>(),
        connections: services.GetService<Lonnii.Api.Features.Admin.ShopConnectionLog>()));
// Signs licences on the licence server; holds no key (and signs nothing) on a shop's host.
builder.Services.AddSingleton<LicenceSigner>();

// Populated per request by GroupScopeFilter, then injected into group-scoped endpoints.
builder.Services.AddScoped<GroupScope>();
builder.Services.AddScoped<GroupScopeFilter>();
builder.Services.AddScoped<RequireAdminFilter>();

// Product and category photos live on the host laptop's disk, beside the database.
builder.Services.AddSingleton(new ImageStorageService(dataDirectory));

// Exporting or importing a whole espace builds its .db file here first - beside the
// database, not in the system temp folder, since it can be hundreds of megabytes.
builder.Services.AddSingleton(new EspaceTransferPaths(dataDirectory));
builder.Services.AddSingleton(new Lonnii.Api.Features.Updates.UpdatePaths(dataDirectory));
// Keeps a shop's computer from sleeping (the screen still turns off); our server only reports "not supported".
builder.Services.AddSingleton(sp => new Lonnii.Api.Features.Infrastructure.HostPower(
    dataDirectory, enabled: !databaseOptions.IsPostgres,
    sp.GetRequiredService<ILogger<Lonnii.Api.Features.Infrastructure.HostPower>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Lonnii.Api.Features.Infrastructure.HostPower>());
builder.Services.AddSingleton(new Lonnii.Api.Features.Auth.PendingEspaceStore(dataDirectory));
builder.Services.AddScoped<EspaceTransferService>();

// Cloud backup. On the OCI server these are the receiving end (BackupEndpoints); on a shop's
// host the same binary also runs the sending side (CloudBackupService). Which one does
// anything depends only on whether the workspace has a licence server to answer to.
builder.Services.AddSingleton(new BackupTokens(jwtOptions.Secret));
builder.Services.AddSingleton(new BackupStore(dataDirectory));
// Attempts to get round the licence: noticed on a shop's computer and queued for the next check-in,
// and kept per espace on our server for the dashboard and the morning report.
// Only a shop's computer (SQLite) notes attempts for a check-in: on our server phones are refused a
// machine check as a normal step before their remote session, and there is nobody to report to.
if (!databaseOptions.IsPostgres)
    builder.Services.AddSingleton(new HostSecurityLog(dataDirectory));
builder.Services.AddSingleton(new SecurityEventStore(dataDirectory));
// Who signed in to an espace through our server (phones away from the shop, phone-only shops): the
// devices table only knows machines bound at the shop, so the dashboard saw none of these.
builder.Services.AddSingleton(new Lonnii.Api.Features.Admin.ShopConnectionLog(dataDirectory));
// Who is working right now (dashboard "Temps réel"), in memory: noted on every espace request.
builder.Services.AddSingleton(new Lonnii.Api.Features.Admin.ShopPresence(isServer: databaseOptions.IsPostgres));
// Remote assistance (RustDesk) open at a shop: in memory on a shop's host, also kept on disk on our server.
builder.Services.AddSingleton(new Lonnii.Api.Features.Admin.AssistanceSessions(databaseOptions.IsPostgres ? dataDirectory : null));
builder.Services.AddSingleton(new Lonnii.Api.Features.Remote.RemoteSessionTokens(jwtOptions.Secret));
builder.Services.AddSingleton(new Lonnii.Api.Features.Remote.RemoteCommandStore(dataDirectory));
// Mode secours: on our server, sales from "i" mode while a shop's server is silent (see SecoursMode).
builder.Services.AddSingleton(new Lonnii.Api.Features.Remote.SecoursMode(dataDirectory,
    TimeSpan.FromMinutes(Math.Max(1, builder.Configuration.GetValue("Lonnii:Secours:SilenceMinutes", 3)))));
// Lonnii's own settings (dashboard Paramètres) on our server; on a shop's computer, what our server sends it.
builder.Services.AddSingleton(sp => new Lonnii.Api.Features.Platform.PlatformSettingsStore(dataDirectory,
    sp.GetRequiredService<Lonnii.Api.Features.Remote.SecoursMode>()));
builder.Services.AddSingleton(new Lonnii.Api.Features.Platform.NoticeRelay(dataDirectory));
// WhatsApp payment reminders through Meta, billed per reminder (only used on our server: a shop's computer asks it).
builder.Services.AddSingleton(new Lonnii.Api.Features.Reminders.WhatsAppReminderStore(dataDirectory));
builder.Services.AddSingleton<Lonnii.Api.Features.Reminders.IWhatsAppSender, Lonnii.Api.Features.Reminders.MetaWhatsAppSender>();
builder.Services.AddSingleton<Lonnii.Api.Features.Reminders.ISmsSender, Lonnii.Api.Features.Reminders.OrangeSmsSender>();
builder.Services.AddHttpClient(Lonnii.Api.Features.Reminders.OrangeSmsSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<Lonnii.Api.Features.Reminders.WhatsAppReminderService>();
builder.Services.AddHttpClient(Lonnii.Api.Features.Reminders.MetaWhatsAppSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
// The yearly subscription paid from the app, through Lonnii's own LigdiCash account (only used on our server).
builder.Services.AddSingleton(new Lonnii.Api.Features.Subscriptions.SubscriptionPayStore(dataDirectory));
builder.Services.AddSingleton<Lonnii.Api.Features.Subscriptions.ILigdiCashGateway, Lonnii.Api.Features.Subscriptions.LigdiCashGateway>();
builder.Services.AddSingleton<Lonnii.Api.Features.Subscriptions.SubscriptionPayService>();
builder.Services.AddHttpClient(Lonnii.Api.Features.Subscriptions.LigdiCashGateway.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
// Shops' sales paid by mobile money through the API (their own LigdiCash keys; Lonnii's fee from a prepaid credit).
builder.Services.AddSingleton(new Lonnii.Api.Features.ShopPayments.ShopPayStore(dataDirectory));
builder.Services.AddSingleton<Lonnii.Api.Features.ShopPayments.ShopPayService>();
builder.Services.AddScoped<Lonnii.Api.Features.ShopPayments.ShopPayAppEndpoints.Ctx>();
// On a shop's computer: the daily run that hands the clients due a reminder to our server.
builder.Services.AddSingleton(sp => new Lonnii.Api.Features.Reminders.ShopReminderRunner(
    sp.GetRequiredService<IServiceScopeFactory>(), dataDirectory, sp.GetRequiredService<ILogger<Lonnii.Api.Features.Reminders.ShopReminderRunner>>()));
if (!databaseOptions.IsPostgres) builder.Services.AddHostedService<Lonnii.Api.Features.Reminders.ShopReminderService>();
builder.Services.AddSingleton<Lonnii.Api.Features.Reminders.CloudReminderRunner>();
if (databaseOptions.IsPostgres) builder.Services.AddHostedService<Lonnii.Api.Features.Reminders.CloudReminderService>();
if (!databaseOptions.IsPostgres) builder.Services.AddHostedService<Lonnii.Api.Features.Platform.NoticeRelayService>();
else
{
    builder.Services.AddSingleton<Lonnii.Api.Features.Platform.PlatformNotifier>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Lonnii.Api.Features.Platform.PlatformNotifier>());
}
builder.Services.AddSingleton(sp => new Lonnii.Api.Features.Remote.ReplicaStore(
    sp.GetRequiredService<BackupStore>(), dataDirectory));
builder.Services.AddSingleton(new CloudBackupPaths(databasePath));
builder.Services.AddHttpClient(CloudBackupClient.HttpClientName, client =>
{
    // A snapshot crossing a shop's connection can take a while; the ordinary 20 seconds is
    // right for a licence check and wrong for this.
    client.Timeout = TimeSpan.FromMinutes(30);
});
builder.Services.AddScoped<CloudBackupClient>();
builder.Services.AddScoped<CloudBackupRunner>();
builder.Services.AddScoped<CloudRestoreService>();
builder.Services.AddScoped<Lonnii.Api.Features.Updates.UpdateDownloader>();
builder.Services.AddSingleton<Lonnii.Api.Features.Updates.IUpdateLauncher, Lonnii.Api.Features.Updates.ScheduledTaskLauncher>();
// On the licence server: a shop with no host gets its backup built from the live data (see LiveSnapshotBuilder).
builder.Services.AddScoped<LiveSnapshotBuilder>();
// The sending side of the backup belongs to a shop's own host (SQLite). The licence server runs on
// PostgreSQL and is the one that *receives* backups: it has no cloud_backup_state table, and a job
// asking for it would only log a failure every interval.
if (!databaseOptions.IsPostgres)
{
    builder.Services.AddHostedService<CloudBackupService>();
    // The same host also looks for changes administrators asked for from afar (see RemoteCommandApplier).
    builder.Services.AddHostedService<Lonnii.Api.Features.Remote.RemoteCommandService>();
    // And prints for phones signed in online, relaying their jobs from our server to its postes.
    builder.Services.AddHostedService<Lonnii.Api.Features.Print.PrintRelayService>();
    // And fetches new versions of the app for itself and its tills - online espaces only.
    builder.Services.AddHostedService<Lonnii.Api.Features.Updates.UpdateService>();
    // And installs it by itself at night when nobody left the app open (the app does it when it is open).
    builder.Services.AddHostedService<Lonnii.Api.Features.Updates.NightInstallService>();
    // And renews its espaces' licences every hour, whether or not anyone has the app open.
    builder.Services.AddHostedService<Lonnii.Api.Features.Licensing.LicenceRenewalService>();
    // And tells our server who is working at the shop right now, for the dashboard's "Temps réel".
    builder.Services.AddHostedService<Lonnii.Api.Features.Licensing.PresencePushService>();
    // And wakes administrators' phones for new alerts (stock, open tills...), since it has the live data.
    builder.Services.AddHttpClient(Lonnii.Api.Features.Notifications.PushAlertService.HttpClientName,
        client => client.Timeout = TimeSpan.FromSeconds(20));
    builder.Services.AddHostedService<Lonnii.Api.Features.Notifications.PushAlertService>();
}
// Lets a till on the same network find this host without being told its address.
builder.Services.AddHostedService<LanDiscoveryService>();

// Registration (OCI only - see RegistrationEndpoints). The confirmation code goes out by SMTP;
// the log sender exists for development and is never used in production.
var emailOptions = new EmailOptions();
builder.Configuration.GetSection(EmailOptions.SectionName).Bind(emailOptions);
builder.Services.AddSingleton(emailOptions);
builder.Services.AddSingleton(new RegistrationLimiter());
builder.Services.AddSingleton(new PasswordResetStore());
builder.Services.AddSingleton(new PendingRegistrationStore(dataDirectory));

if (builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(emailOptions.Host))
    builder.Services.AddSingleton<IEmailSender, LogEmailSender>();
else
    builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();

builder.Services.AddOpenApi();

// --- Listening address ----------------------------------------------------
// The host laptop reaches the API on localhost; the other machines reach it on the host's
// LAN address, so Kestrel binds every interface. Plain HTTP on purpose: a self-signed
// certificate on a local network buys nothing and every client would have to trust it.
// Do not expose this port beyond the local network.
var port = builder.Configuration.GetValue("Lonnii:Port", 5280);
// On the OCI server set Lonnii__BindAddress=127.0.0.1 so only the reverse proxy in front of it can
// reach the API; a shop's host keeps the default, since its tills connect over the LAN.
// The default "*" listens on IPv6 and IPv4 together: with IPv4 only, anything asking for
// "localhost" tried ::1 first and waited ~2 s for Windows to give up on it.
var bindAddress = builder.Configuration["Lonnii:BindAddress"] is { Length: > 0 } configured ? configured : "*";
builder.WebHost.UseUrls($"http://{bindAddress}:{port}");

// Behind a reverse proxy every request arrives from the proxy, so the client's real address (which the
// sign-up rate limit and the access log depend on) is only in X-Forwarded-For. Trusted only when told
// the proxy exists - otherwise anyone could forge it.
if (builder.Configuration.GetValue("Lonnii:BehindProxy", false))
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                                   | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        options.KnownProxies.Add(System.Net.IPAddress.Loopback);
        options.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
    });
}

var app = builder.Build();

// --- Start-up work --------------------------------------------------------
using (var startupScope = app.Services.CreateScope())
{
    var seeder = startupScope.ServiceProvider.GetRequiredService<DatabaseSeeder>();

    if (databaseOptions.AllowsAutomaticMigration)
    {
        await seeder.MigrateAndSeedAsync();

        var sessions = startupScope.ServiceProvider.GetRequiredService<GroupSessionService>();
        await sessions.PurgeExpiredAsync();
    }
    else
    {
        // PostgreSQL is the licence server, sharing its database with Lonnii Business. It writes
        // only what licensing needs (shops, devices, registrations, backups), and at start-up it
        // writes nothing at all:
        //  - no schema changes: EF never migrates it (see DatabaseOptions.AllowsAutomaticMigration);
        //  - no privilege seeding: that would rewrite the display names, categories and the
        //    is_admin_only flag of rows the web app enforces, and add desktop-only privileges to
        //    its lists - and the server has no use for them, privileges only matter on a shop's host;
        //  - no session purge: groupe_sessions belongs to the web app.
        app.Logger.LogInformation(
            "PostgreSQL : aucune migration ni écriture au démarrage (serveur de licences). " +
            "Le schéma se modifie par SQL additif écrit à la main, jamais par les migrations EF.");
    }
}

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

if (builder.Configuration.GetValue("Lonnii:BehindProxy", false)) app.UseForwardedHeaders();

// Before authentication, so a browser's preflight for the admin routes is answered.
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<Lonnii.Api.Features.Remote.RemoteRoutingMiddleware>();

app.MapAuthEndpoints();
app.MapActivationEndpoints();
app.MapSetupEndpoints();
app.MapLicenceEndpoints();
app.MapDeviceEndpoints();
app.MapGroupEndpoints();
app.MapPrivilegeEndpoints();
Lonnii.Api.Features.Remote.RemoteEndpoints.MapRemoteEndpoints(app);
Lonnii.Api.Features.Live.LiveEndpoints.MapLiveEndpoints(app);
app.MapStockEndpoints();
app.MapEmballagesEndpoints();
app.MapVentesEndpoints();
app.MapGroupePaymentEndpoints();
app.MapClientsEndpoints();
app.MapServeursEndpoints();
app.MapCaisseEndpoints();
app.MapChargesEndpoints();
app.MapMargesEndpoints();
app.MapAmortissementEndpoints();
app.MapBilanEndpoints();
app.MapProgrammeEndpoints();
app.MapNotificationEndpoints();
Lonnii.Api.Features.Print.PrintEndpoints.MapPrintEndpoints(app);
app.MapParametresEndpoints();
app.MapEspaceTransferEndpoints();
app.MapConsommationEndpoints();
app.MapConnexionEndpoints();
app.MapAuditEndpoints();
app.MapBackupEndpoints();
app.MapRegistrationEndpoints();
app.MapHostRegistrationEndpoints();
app.MapPasswordResetEndpoints();
app.MapCloudBackupEndpoints();
app.MapImageEndpoints();
app.MapDesktopAdminEndpoints();
app.MapAssistanceEndpoints();
app.MapUpdateEndpoints();
app.MapMobileUpdateEndpoints();
Lonnii.Api.Features.Platform.PlatformEndpoints.MapNoticeEndpoints(app);
Lonnii.Api.Features.Reminders.ShopReminderEndpoints.MapShopReminderEndpoints(app);
Lonnii.Api.Features.ShopPayments.ShopPayAppEndpoints.MapShopPayApp(app);
// Installing is a shop computer's business; the licence server never installs anything.
if (!databaseOptions.IsPostgres) app.MapUpdateInstallEndpoints();
if (!databaseOptions.IsPostgres) Lonnii.Api.Features.Subscriptions.SubscriptionPayEndpoints.MapSubscriptionPayHost(app);
Lonnii.Api.Features.Subscriptions.SubscriptionPayEndpoints.MapSubscriptionPayApp(app);
// The page a customer opens by scanning a till's QR code: only on our server.
if (databaseOptions.IsPostgres)
{
    Lonnii.Api.Features.ShopPayments.ShopPayEndpoints.MapShopPayPublic(app);
    Lonnii.Api.Features.ShopPayments.PayPage.MapPayPage(app);
    Lonnii.Api.Features.ShopPayments.PayPage.MapPayLogos(app);
}

/// <summary>Lets a client confirm it is talking to a Lonnii host before signing in.</summary>
app.MapGet("/api/health", () => Results.Ok(new
{
    Service = "Lonnii Desktop API",
    Status = "ok",
    // Names the provider, not the connection string: health is unauthenticated, and a
    // PostgreSQL connection string carries the server address and password.
    Database = databaseOptions.IsPostgres
        ? DatabaseOptions.Postgres
        : Path.GetFileName(databasePath),
    Time = DateTime.UtcNow,
})).WithTags("Health");

app.Logger.LogInformation(
    "Lonnii Desktop API listening on port {Port}; provider {Provider}; {Location}; shipped host: {Shipped}",
    port,
    databaseOptions.IsPostgres ? DatabaseOptions.Postgres : DatabaseOptions.Sqlite,
    databaseOptions.IsPostgres ? "base distante" : databasePath,
    Lonnii.Api.Features.Infrastructure.ShippedHost.IsShipped);

try
{
    app.Run();
}
catch (IOException e) when (IsPortAlreadyInUse(e))
{
    // By far the most likely cause on the host laptop is a copy already running, often
    // one started from an IDE. An unexplained stack trace sends people hunting for a bug
    // that is not there, so say what happened and what to do about it.
    //
    // Written straight to stderr rather than through app.Logger: by the time a bind
    // failure surfaces, the host has disposed its logging providers and logging here
    // throws an ObjectDisposedException over the top of the real message.
    Console.Error.WriteLine(
        $"""

        Le port {port} est déjà utilisé.

        Une autre instance du serveur Lonnii est probablement déjà démarrée sur cet
        ordinateur - vérifiez notamment si Visual Studio en exécute une.

        Fermez-la, ou choisissez un autre port en définissant Lonnii__Port, puis relancez.

        """);

    return 1;
}

return 0;

/// <summary>
/// True when a start-up failure was caused by the port already being taken.
/// Kestrel reports this as IOException -> AddressInUseException -> SocketException, so
/// the whole chain is walked rather than only the first inner exception.
/// </summary>
static bool IsPortAlreadyInUse(Exception? exception)
{
    for (var e = exception; e is not null; e = e.InnerException)
    {
        if (e is AddressInUseException) return true;
        if (e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }) return true;
    }

    return false;
}

/// <summary>Exposed so the integration tests can spin the API up in-process.</summary>
public partial class Program;
