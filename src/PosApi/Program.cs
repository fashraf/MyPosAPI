using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using PosApi.Audit;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Features.Access;
using PosApi.Features.Catalog;
using PosApi.Features.Devices;
using PosApi.Features.Finance;
using PosApi.Features.Sales;
using PosApi.Features.Settings;
using PosApi.Localization;
using Serilog;

/*==============================================================================
  Nazad POS API — startup

  All of startup runs inside a try/catch that logs and reports. Without it,
  anything thrown while the host is being built disappears: Serilog has already
  replaced the default console logger by that point, and a Serilog with no sink
  makes the process exit in silence.
==============================================================================*/

/*
 * A bootstrap logger, before any configuration is read.
 *
 * UseSerilog replaces the default logging pipeline, so between that call and
 * the sinks being configured there is a window where log output goes nowhere.
 * An exception thrown in that window is invisible. This writes to the console
 * from the first line of the program, so no such window exists.
 */
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting Nazad POS API...");

    var builder = WebApplication.CreateBuilder(args);

    // "dotnet PosApi.dll --migrate": update the configured database (any engine) and exit. Used by every deploy.
    if (args.Contains("--migrate"))
        return PosApi.Data.Migrations.SchemaMigrator.Run(builder.Configuration);

    // SaaS mode: "dotnet PosApi.dll --create-admin you@example.com "Your Name"" creates the first super admin and prints
    // a one-time password. Needs ConnectionStrings__Control.
    // "dotnet PosApi.dll --zatca-sandbox-check [environment] [otp]": the full ZATCA journey against ZATCA's own servers.
    if (Array.IndexOf(args, "--zatca-sandbox-check") is var zcAt and >= 0)
        return await PosApi.Features.Zatca.ZatcaSandboxCheck.RunAsync(builder.Configuration,
            zcAt + 1 < args.Length ? args[zcAt + 1] : "sandbox", zcAt + 2 < args.Length ? args[zcAt + 2] : "123345");

    // "dotnet PosApi.dll --zatca-samples <dir> <cert.pem> <key.pem>": write signed sample invoices to check with ZATCA's SDK.
    if (Array.IndexOf(args, "--zatca-samples") is var zsAt and >= 0 && zsAt + 3 < args.Length)
        return zsAt + 4 < args.Length
            ? PosApi.Features.Zatca.ZatcaSamples.WriteRandom(args[zsAt + 1], args[zsAt + 2], args[zsAt + 3], int.Parse(args[zsAt + 4]), 7)
            : PosApi.Features.Zatca.ZatcaSamples.WriteAll(args[zsAt + 1], args[zsAt + 2], args[zsAt + 3]);

    if (Array.IndexOf(args, "--create-admin") is var adminAt and >= 0 && adminAt + 1 < args.Length)
        return await PosApi.Features.SuperAdmin.SuperAdminSetup.CreateAdminAsync(builder.Configuration, args[adminAt + 1],
            adminAt + 2 < args.Length ? args[adminAt + 2] : "Super admin");

    if (Array.IndexOf(args, "--reset-admin-2fa") is var r2At and >= 0 && r2At + 1 < args.Length)
        return await PosApi.Features.SuperAdmin.SuperAdminSetup.ResetTwoFactorAsync(builder.Configuration, args[r2At + 1]);

    if (Array.IndexOf(args, "--register-main") is var mainAt and >= 0 && mainAt + 1 < args.Length)
        return await PosApi.Features.SuperAdmin.SuperAdminSetup.RegisterMainAsync(builder.Configuration, args[mainAt + 1],
            mainAt + 2 < args.Length ? args[mainAt + 2] : "Main");

    // "dotnet PosApi.dll --seed seed/tenant-alnoor.json": add missing setup data (branches, users, roles, catalog). Never
    // overwrites anything and never creates activity. Run after --migrate.
    if (Array.IndexOf(args, "--seed") is var seedAt and >= 0 && seedAt + 1 < args.Length)
    {
        var seedServices = new ServiceCollection();
        seedServices.AddSingleton<IConfiguration>(builder.Configuration);
        seedServices.AddDatabase(builder.Configuration);
#pragma warning disable ASP0000 // a one-off command run, not the web host
        await using var seedProvider = seedServices.BuildServiceProvider();
#pragma warning restore ASP0000
        return await PosApi.Data.Seeding.TenantSeeder.RunAsync(seedProvider.GetRequiredService<PosApi.Data.IDb>(), args[seedAt + 1], Console.Out);
    }

    /*
     * Read Serilog's settings from configuration, but always keep a console
     * sink whatever that configuration says.
     *
     * WriteTo.Console() here is not a duplicate of any appsettings entry — it is
     * the guarantee. A Serilog section with no WriteTo array produces a logger
     * with zero sinks, and a logger with zero sinks is indistinguishable from a
     * dead process: no "Now listening on", no errors, nothing at all.
     */
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console(
            outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}"));

    /*
     * Validate the container while building it, in Development.
     *
     * A registration that cannot be constructed then fails at startup, by name,
     * rather than as a 500 the first time an endpoint happens to need it.
     */
    builder.Host.UseDefaultServiceProvider((context, options) =>
    {
        options.ValidateScopes = context.HostingEnvironment.IsDevelopment();
        options.ValidateOnBuild = context.HostingEnvironment.IsDevelopment();
    });

    /*------------------------------------------------------------------ URLs */

    /*
     * Bind explicitly when nothing else has.
     *
     * launchSettings.json applies only to `dotnet run` from the project folder.
     * Run the published output, or pass --no-launch-profile, and without this
     * the app binds a port chosen for it — which is how "it started but nothing
     * answers on 5001" happens.
     */
    if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]) &&
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    {
        builder.WebHost.UseUrls("http://localhost:5001");
    }

    /*--------------------------------------------------------------- options */

    builder.Services.Configure<AuthOptions>(
        builder.Configuration.GetSection(AuthOptions.SectionName));
    builder.Services.Configure<JwtOptions>(
        builder.Configuration.GetSection(JwtOptions.SectionName));
    builder.Services.Configure<LicensingOptions>(
        builder.Configuration.GetSection(LicensingOptions.SectionName));

    var jwt = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
              ?? new JwtOptions();
    var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()
               ?? new AuthOptions();

    /*
     * Stamp the running build.
     *
     * "Did my change deploy?" has cost several rounds of debugging a fix that
     * was already written but never rebuilt. The assembly's write time answers
     * it in one line: if it predates the edit, the binary is stale whatever the
     * source says.
     */
    var assemblyPath = System.Reflection.Assembly.GetExecutingAssembly().Location;
    var builtAtUtc = string.IsNullOrEmpty(assemblyPath)
        ? (DateTime?)null
        : File.GetLastWriteTimeUtc(assemblyPath);

    Log.Information("Build compiled at: {BuiltAt:yyyy-MM-dd HH:mm:ss} UTC",
        builtAtUtc ?? DateTime.MinValue);
    Log.Information("Environment: {Environment}", builder.Environment.EnvironmentName);
    Log.Information("Login mode:  {LoginMode}", auth.LoginMode);

    /*
     * The development OTP is an authentication bypass: it lets anyone who knows
     * the fixed code sign in as anybody. Refusing to start is deliberate — a
     * config file copied to production should be a loud crash at boot, not a
     * quiet hole nobody notices until it is used.
     */
    /* Staging is allowed too: it holds test data only, and without an SMS/e-mail sender the fixed code is the
       only way testers and the QA suite can sign in there. Production still refuses to start. */
    /* Temporarily allowed everywhere (no SMS/e-mail sender yet), but never silently. */
    /* Production never takes a fixed code: neither the dev code nor the QA account's. */
    if (builder.Environment.IsProduction() && (auth.UseFixedDevOtp || !string.IsNullOrWhiteSpace(auth.QaOtp)))
        throw new InvalidOperationException("Auth:UseFixedDevOtp / Auth:QaOtp are set in Production. Remove them: they bypass the emailed sign-in code.");
    if (auth.UseFixedDevOtp && !builder.Environment.IsDevelopment() && !builder.Environment.IsStaging())
    {
        Log.Warning("Auth:UseFixedDevOtp is ON in {Environment}: every sign-in code is {Code}. Anyone who knows a user's email can sign in. " +
                    "Turn it off as soon as an SMS/e-mail sender is connected.", builder.Environment.EnvironmentName, auth.FixedDevOtp);
    }

    /*
     * Single-step login drops the second factor. The password is still verified,
     * so this is weaker rather than open — but it is a deliberate reduction, and
     * a configuration file copied to production should not apply it quietly.
     */
    if (auth.LoginMode == LoginMode.SinglePassword && !builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            $"Auth:LoginMode is SinglePassword in the '{builder.Environment.EnvironmentName}' " +
            "environment. That skips the one-time code and is only permitted in Development. " +
            "Set it to TwoStep before deploying.");
    }

    /*
     * Resolve the signing key once, here, and share it.
     *
     * Reading Jwt:SigningKey separately for signing and for validation is what
     * allowed the two to disagree, and a disagreement surfaces only as a 401
     * whose message points at the token rather than at the configuration.
     * SigningKeyProvider validates it and hands the same instance to both.
     */
    var signingKeyProvider = new SigningKeyProvider(
        Microsoft.Extensions.Options.Options.Create(jwt));

    Log.Information("JWT signing key fingerprint: {Fingerprint}", signingKeyProvider.Fingerprint);
    Log.Information("JWT issuer: {Issuer}  audience: {Audience}", jwt.Issuer, jwt.Audience);

    /*-------------------------------------------------------------- services */

    /* Dapper cannot pass DateOnly to SQL Server unaided — see the handlers.
       Registered before anything can run a query. */
    DapperConfiguration.Configure();

    builder.Services.AddHttpContextAccessor();

    /* Audit and timing are queued and drained in the background — see
       AuditWriter for why they are not written inline. */
    builder.Services.AddSingleton<IAuditWriter, AuditWriter>();
    builder.Services.AddHostedService<AuditDrainService>();
    builder.Services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();   // legacy SQL Server features (being moved to IDb)
    builder.Services.AddDatabase(builder.Configuration);                               // engine chosen by Database:Provider
    builder.Services.AddSingleton<IPasswordHasher, PasswordHasher>();
    builder.Services.AddSingleton<LicenseGuard>();
    builder.Services.AddSingleton(signingKeyProvider);
    builder.Services.AddSingleton<IJwtTokenService, JwtTokenService>();
    builder.Services.AddScoped<IOtpService, OtpService>();
    /* Email (Resend): the key lives only in the server's appsettings.Production.json (Email:ApiKey, Email:From). */
    builder.Services.Configure<PosApi.Features.Notifications.EmailOptions>(builder.Configuration.GetSection("Email"));
    builder.Services.AddHttpClient("resend", c => c.Timeout = TimeSpan.FromSeconds(15));
    builder.Services.AddHttpClient("backup");
    builder.Services.AddScoped<PosApi.Features.Notifications.MessagingStore>();
    builder.Services.AddScoped<PosApi.Features.Notifications.Notifier>();
    builder.Services.AddScoped<ICurrentUser, CurrentUser>();
    builder.Services.Configure<PosApi.Tenancy.TenancyOptions>(builder.Configuration.GetSection(PosApi.Tenancy.TenancyOptions.Section));
    builder.Services.AddSingleton<PosApi.Tenancy.ControlStore>();
    builder.Services.AddSingleton<PosApi.Tenancy.AccountLocator>();
    builder.Services.AddHostedService<PosApi.Tenancy.DatabaseLockdown>();
    builder.Services.AddHostedService<PosApi.Tenancy.WarmKeeper>();   // first sign-in and the page after a quiet spell stay fast
    builder.Services.AddSingleton<PosApi.Tenancy.ClientMetrics>();
    builder.Services.AddSingleton<PosApi.Observability.ErrorLog>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PosApi.Observability.ErrorLog>());
    builder.Services.AddSingleton<PosApi.Observability.ServerSampler>();
    builder.Services.AddSingleton<PosApi.Observability.ServerInfo>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PosApi.Observability.ServerSampler>());
    builder.Services.AddSingleton<PosApi.Features.Zatca.ZatcaClient>();
    builder.Services.AddSingleton<PosApi.Features.Zatca.ZatcaService>();
    builder.Services.AddHostedService<PosApi.Features.Zatca.ZatcaWorker>();   // sends and retries ZATCA documents for every client
    builder.Services.AddScoped<PosApi.Features.Reports.PlatformReport>();
    builder.Services.AddScoped<PosApi.Features.Reports.ReportRunner>();
    builder.Services.AddScoped<PosApi.Features.Backups.BackupRunner>();
    builder.Services.AddScoped<PosApi.Features.Backups.BackupSummary>();
    builder.Services.AddHostedService<PosApi.Features.Backups.BackupScheduler>();   // Ayn's off-server backups and their daily summary
    builder.Services.AddHostedService<PosApi.Features.Reports.ReportScheduler>();   // Ayn's scheduled platform report emails
    builder.Services.AddScoped<PosApi.Features.Reports.ReportService>();
    builder.Services.AddHostedService<PosApi.Features.Reports.ClientReportScheduler>();   // POSMAIN report schedules for every client
    builder.Services.AddHostedService<PosApi.Features.MenuAi.MenuWorker>();
    builder.Services.AddHostedService<PosApi.Features.Billing.BillingLaunch>();   // once: new plans, default reminders, existing clients
    builder.Services.AddSingleton<PosApi.Features.Billing.ReminderWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PosApi.Features.Billing.ReminderWorker>());   // subscription reminders, hourly   // reads uploaded menu files with Claude, in the background
    builder.Services.AddSingleton<PosApi.Features.OrderLight.OrderFeed>();   // new orders in memory, for the order light
    builder.Services.AddScoped<ILanguageContext, LanguageContext>();

    builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
    builder.Services.AddSingleton<LivePermissions>();
    builder.Services.AddSingleton<SignInThrottle>();
    builder.Services.AddSingleton<IAuthorizationHandler, PermissionHandler>();

    /*
     * Stop .NET rewriting the claim names.
     *
     * By default the JWT handler maps short claims to long WS-Federation URIs,
     * so "sub" silently becomes ClaimTypes.NameIdentifier and "unique_name"
     * becomes ClaimTypes.Name. Code reading the short name then finds nothing —
     * which showed up here as an empty cashier name on every sale rather than as
     * an error.
     */
    JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwt.Issuer,
                ValidAudience = jwt.Audience,
                /* The same instance the token service signs with. Not a second
                   read of configuration — that is precisely what drifted. */
                IssuerSigningKey = signingKeyProvider.Key,
                // No leeway. The default five minutes means an expired token
                // keeps working for five more, which is five minutes too many.
                ClockSkew = TimeSpan.Zero
            };
        });

    builder.Services.AddAuthorization();

    /*
     * Rate limiting on the auth endpoints.
     *
     * A four-digit OTP has ten thousand possibilities. Without a limit at the
     * edge, per-challenge attempt counting is not enough — an attacker simply
     * requests fresh challenges. This caps the whole flow per caller.
     */
    /* Behind IIS/nginx every request arrives from 127.0.0.1. Read the visitor's address from X-Forwarded-For (sent by
       the local reverse proxy only: loopback is the default trusted proxy), so rate limits, the audit trail and
       login attempts see real addresses instead of one shared one. */
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                           | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1;
    });

    var authPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:AuthPermitLimit", 10));
    /* 300 requests a minute per person; a load or QA run may raise it (RateLimiting:StandardPermitLimit). */
    var standardPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:StandardPermitLimit", 300));
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy("auth", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    /* 10 a minute per address in production; staging raises it (RateLimiting:AuthPermitLimit) so the QA
                       suite, which signs in many times from one address, is not refused. */
                    PermitLimit = authPermitLimit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));

        options.AddPolicy("standard", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: context.User.Identity?.Name
                              ?? context.Connection.RemoteIpAddress?.ToString()
                              ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = standardPermitLimit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));
    });

    var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                         ?? Array.Empty<string>();

    builder.Services.AddCors(options =>
        options.AddDefaultPolicy(policy =>
        {
            if (builder.Environment.IsDevelopment())
            {
                /* Any localhost port, and only in Development. Vite does not
                   always get the port it asks for, and a CORS rejection at that
                   moment is indistinguishable from the server being down. */
                policy.SetIsOriginAllowed(origin =>
                          Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                          (uri.Host == "localhost" || uri.Host == "127.0.0.1"))
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders("X-Client")
                      .AllowCredentials();
            }
            else
            {
                /* An explicit list in production. AllowAnyOrigin together with
                   credentials would let any site on the internet act as a
                   signed-in user. */
                policy.WithOrigins(allowedOrigins)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders("X-Client")
                      .AllowCredentials();
            }
        }));

    /*
     * Make Dapper's rows serialise like everything else.
     *
     * A Dapper row is an IDictionary<string, object>, and System.Text.Json
     * writes dictionary keys exactly as they are — so an endpoint returning a
     * typed record produced "invoiceNumber" while one returning a raw query
     * produced "InvoiceNumber". The client read the camelCase name, got
     * undefined, and rendered "Sale undefined completed".
     *
     * PropertyNamingPolicy alone does not fix it: that governs properties on
     * typed objects. DictionaryKeyPolicy is the one that applies to keys, and
     * without it the two halves of the API disagree about their own casing.
     */
    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        options.SerializerOptions.DefaultIgnoreCondition =
            JsonIgnoreCondition.WhenWritingNull;
    });

    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "Nazad POS API",
            Version = "v1",
            Description =
                "Sign in first: POST /api/auth/login with " +
                "{\"identifier\": \"owner@demo.com\", \"password\": \"1234\"}, " +
                "then paste the accessToken into Authorize."
        });

        /*
         * Declare the bearer scheme.
         *
         * Without this Swagger has no idea the API uses tokens, so it renders no
         * Authorize button and every protected endpoint returns 401 with no way
         * to fix it from the page.
         */
        options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description =
                "Paste only the token itself. Swagger adds the \"Bearer \" prefix, " +
                "so including it yourself produces \"Bearer Bearer ...\" and a 401."
        });

        /* Padlock only where a token is genuinely required — see the filter. */
        options.OperationFilter<AuthorizeCheckOperationFilter>();
    });

    var app = builder.Build();
    app.UseForwardedHeaders();   // first: everything after it sees the real client address
    /* SaaS mode: which client (and so which database) this request is for, before anything reads a database. */
    /* Requests per minute for the server load gauge. */
    app.Use(async (context, next) => { await next(); PosApi.Observability.ServerSampler.CountRequest(context.Response.StatusCode); });
    /* API contract version: headers on every response, too-old / too-new clients told before anything runs. */
    app.Use((context, next) => PosApi.Common.ApiContract.Middleware(context, () => next()));
    app.Use((context, next) => PosApi.Auth.SignInThrottle.Middleware(context, () => next()));   // SEC-MOD-05, before tenant lookup
    app.UseMiddleware<PosApi.Tenancy.TenantResolutionMiddleware>();

    /*------------------------------------------------------------- pipeline */

    // One error shape for everything, and never the stack trace: an exception
    // message can name tables, paths and versions an attacker would rather not
    // have to guess.
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();

        /*
         * A malformed request is the caller's mistake, not a fault.
         *
         * Model binding throws BadHttpRequestException for a missing or
         * unparseable parameter, and without this it lands here and is reported
         * as 500 — which says the server broke when it did not, and hides the
         * one detail that would fix it: which parameter.
         */
        if (feature?.Error is BadHttpRequestException badRequest)
        {
            logger.LogWarning("Bad request on {Path}: {Message}",
                context.Request.Path, badRequest.Message);

            context.Response.StatusCode = StatusCodes.Status400BadRequest;

            await context.Response.WriteAsJsonAsync(ApiError.Create(
                "bad_request",
                badRequest.Message,
                "الطلب غير صحيح. تحقّق من البيانات المُرسلة."));

            return;
        }

        /* RBAC-01 matrix finding: a few old routes were written for SQL Server only (T-SQL through Dapper). The app does not
           call them on a Postgres server (their data moved to the synced store), but a direct call answered 500. Say plainly
           that the route is not available here instead of reporting a crash. */
        if (feature?.Error is PosApi.Data.LegacyRouteUnavailableException
            || (feature?.Error is Npgsql.PostgresException { SqlState: "42601" or "42P01" or "42883" or "42704" } pg
                && pg.StackTrace?.Contains("Dapper", StringComparison.Ordinal) == true))
        {
            logger.LogWarning("Legacy SQL Server route called on Postgres: {Path}", context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status501NotImplemented;
            await context.Response.WriteAsJsonAsync(ApiError.Create("not_available",
                "This older endpoint is not available on this server; the app uses the synced store for it.",
                "هذه الواجهة القديمة غير متاحة على هذا الخادم."));
            return;
        }

        logger.LogError(feature?.Error, "Unhandled exception on {Path}", context.Request.Path);
        /* Ayn's Errors page: one row per distinct error, with how often it happened. */
        context.RequestServices.GetService<PosApi.Observability.ErrorLog>()?.Report(new PosApi.Observability.ErrorReport(
            PosApi.Observability.ErrorLog.SourceOf(feature?.Error), "api", feature?.Error.Message ?? "Unhandled error", feature?.Error.ToString(),
            context.Request.Path + context.Request.QueryString, context.Request.Method, 500,
            context.User.Identity?.Name, context.Request.Headers.UserAgent.ToString(), context.Connection.RemoteIpAddress?.ToString(),
            PosApi.Tenancy.TenantContext.Current?.Id));

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;

        /*
         * In Development, say what actually happened.
         *
         * A generic message is right in production — an exception can name
         * tables, paths and versions an attacker would rather not have to
         * guess. But it is the wrong trade while building: a 500 saying "try
         * again" sends you hunting through console output for a line you may
         * have already scrolled past.
         *
         * The correlation id is returned either way, so a production report can
         * still be matched to the logged exception.
         */
        var correlationId = context.Items["CorrelationId"] as string;

        if (context.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment())
        {
            var error = feature?.Error;

            await context.Response.WriteAsJsonAsync(new
            {
                code = "server_error",
                messageEn = "Something went wrong. Please try again.",
                messageAr = "حدث خطأ ما. حاول مرة أخرى.",
                correlationId,
                /* Development only. */
                developerMessage = error?.Message,
                exceptionType = error?.GetType().FullName,
                innerMessage = error?.InnerException?.Message,
                stackTrace = error?.StackTrace?.Split('\n').Take(8).ToArray()
            });

            return;
        }

        await context.Response.WriteAsJsonAsync(ApiError.Create(
            "server_error",
            "Something went wrong. Please try again.",
            "حدث خطأ ما. حاول مرة أخرى.") with { TraceId = correlationId });
    }));

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/swagger/v1/swagger.json", "Nazad POS API v1");
            options.RoutePrefix = "swagger";
        });
    }

    /*
     * Never redirect in Development.
     *
     * Redirecting the plain-HTTP port to HTTPS sends the browser to a
     * certificate it has not been asked to trust. The request fails at the TLS
     * handshake, and what surfaces in the console is "Failed to fetch" — which
     * reads like a CORS problem and sends you looking in the wrong place.
     *
     * In production TLS is terminated by the reverse proxy, so it belongs there.
     */
    if (!app.Environment.IsDevelopment())
    {
        app.UseHttpsRedirection();
        app.UseHsts();
    }

    // CORS before authentication: a rejected preflight carries no credentials
    // and must not have to pass an authorization check.
    app.UseCors();
    /* Above authentication on purpose: a rejected request is still an event
       worth recording, and placing this below would miss every 401 and 403. */
    app.UseAuditTrail();
    app.UseSerilogRequestLogging();
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseMiddleware<PosApi.Tenancy.TenantTokenGuardMiddleware>();
    app.UseMiddleware<LivePermissionsMiddleware>();
    app.UseAuthorization();
    app.UseMiddleware<PosApi.Features.Billing.PlanGateMiddleware>();   // plan, expiry and sales-cap checks on writes

    app.MapAuthEndpoints();
    app.MapCatalogEndpoints();

    app.MapSalesEndpoints();
    PosApi.Features.OrderLight.OrderLightEndpoints.MapOrderLightEndpoints(app);
    PosApi.Features.Kitchen.KitchenTicketEndpoints.MapKitchenTicketEndpoints(app);
    PosApi.Features.Store.TenantStoreEndpoints.MapTenantStoreEndpoints(app);
    PosApi.Features.Orders.OrderTimelineEndpoints.MapOrderTimelineEndpoints(app);
    PosApi.Features.Sales.CreditNoteEndpoints.MapCreditNoteEndpoints(app);
    PosApi.Features.Sales.LoyaltyEndpoints.MapLoyaltyEndpoints(app);
    PosApi.Features.Zatca.ZatcaEndpoints.MapZatcaEndpoints(app);
    PosApi.Features.SuperAdmin.SuperAdminEndpoints.MapSuperAdminEndpoints(app);
    PosApi.Features.Access.BusinessEndpoints.MapBusinessEndpoints(app);
    PosApi.Features.Notifications.NotificationEndpoints.MapNotificationEndpoints(app);
    PosApi.Features.Devices.DeviceHealthEndpoints.MapDeviceHealthEndpoints(app);
    PosApi.Features.SuperAdmin.ConsoleEndpoints.MapConsoleEndpoints(app);
    PosApi.Observability.ObservabilityEndpoints.MapObservabilityEndpoints(app);
    PosApi.Observability.AynEndpoints.MapAynEndpoints(app);
    PosApi.Features.SuperAdmin.ClientBusinessEndpoints.MapClientBusinessEndpoints(app);
    PosApi.Features.SuperAdmin.MaintenanceEndpoints.MapMaintenanceEndpoints(app);
    PosApi.Features.Reports.ReportEndpoints.MapReportEndpoints(app);
    PosApi.Features.Reports.ClientReportEndpoints.MapClientReportEndpoints(app);
    PosApi.Features.Backups.BackupEndpoints.MapBackupEndpoints(app);
    PosApi.Features.Settings.PlatformSettings.MapPlatformSettings(app);
    PosApi.Features.Catalog.MenuImport.MapMenuImport(app);
    PosApi.Features.MenuAi.MenuImportEndpoints.MapMenuAiImport(app);
    PosApi.Features.MenuAi.AynMenuEndpoints.MapAynMenuImport(app);
    PosApi.Features.Billing.BillingEndpoints.MapBillingEndpoints(app);
    PosApi.Features.Billing.AynBillingEndpoints.MapAynBilling(app);
    PosApi.Features.Billing.Cancellation.MapCancellation(app);
    PosApi.Features.Legal.Legal.MapLegal(app);
    app.MapCustomerEndpoints();
    app.MapFinanceEndpoints();
    app.MapReferenceEndpoints();
    app.MapInventoryEndpoints();
    PosApi.Features.Catalog.StockLedger.Map(app);
    app.MapExpenseEndpoints();
    app.MapKitchenEndpoints();
    app.MapDiscountEndpoints();
    app.MapUserEndpoints();
    app.MapAdminWriteEndpoints();
    app.MapAccessEndpoints();
    PosApi.Features.Access.RoleEndpoints.MapRoleEndpoints(app);
    PosApi.Features.Sales.SaleGuards.MapApprovalEndpoints(app);
    app.MapBranchEndpoints();
    app.MapCashEndpoints();
    app.MapRestaurantSessionEndpoints();
    app.MapPrinterEndpoints();
    app.MapPayrollEndpoints();
    app.MapNotificationEndpoints();
    app.MapActivationEndpoints();
    app.MapDeviceEndpoints();
    app.MapDiscoveryEndpoints();
    app.MapAuditEndpoints();

    /* Which API contract this server speaks (no sign-in, no client database): apps check it on start. */
    app.MapGet("/api/version", () => Results.Ok(PosApi.Common.ApiContract.Describe())).AllowAnonymous().WithTags("Health");

    app.MapGet("/health", () => Results.Ok(new
    {
        status = "ok",
        utc = DateTime.UtcNow,
        /* Which binary is answering. Compare against when you last built. */
        builtAtUtc,
        /* The deployed image tag (sha-… or v…), set by deploy/compose.yml. */
        version = PosApi.Common.AppVersion.Number, build = Environment.GetEnvironmentVariable("APP_VERSION") ?? "dev",
        environment = app.Environment.EnvironmentName
    }))
       .AllowAnonymous()
       .WithTags("Health");

    app.MapGet("/health/db", async (PosApi.Data.IDb db, CancellationToken ct) =>
    {
        await using var connection = await db.OpenAsync(ct);
        var q = db.Query(connection);
        // Proof that this is the database the migrations ran on: latest schema version and table/user counts.
        long? schemaVersion = null; int tables = 0, users = 0;
        try
        {
            schemaVersion = await SqlKata.Execution.QueryExtensions.MaxAsync<long?>(q.Query("VersionInfo"), "Version", cancellationToken: ct);
            tables = await SqlKata.Execution.QueryExtensions.CountAsync<int>(
                q.Query("information_schema.tables").WhereIn("table_schema", new[] { "core", "audit" }), cancellationToken: ct);
            users = await SqlKata.Execution.QueryExtensions.CountAsync<int>(q.Query("core.app_user"), cancellationToken: ct);
        }
        catch (Exception) { /* not migrated yet: report what we have */ }
        return Results.Ok(new { status = "ok", provider = db.Provider.Name, database = connection.Database, schemaVersion, tables, users });
    }).AllowAnonymous().WithTags("Health");

    /*
     * Print where it is actually listening.
     *
     * Kestrel logs this too, but only if a sink exists — and the addresses are
     * the one thing worth never having to guess, so they are stated here as well.
     */
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var addresses = app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()
            ?.Addresses;

        if (addresses is null || addresses.Count == 0)
        {
            Log.Warning("Started, but no listening address was reported.");
            return;
        }

        foreach (var address in addresses)
        {
            Log.Information("Listening on {Address}", address);
            Log.Information("  health   {Address}/health", address);
            Log.Information("  database {Address}/health/db", address);

            if (app.Environment.IsDevelopment())
            {
                Log.Information("  swagger  {Address}/swagger", address);
            }
        }

        Log.Information("Press Ctrl+C to stop.");
    });

    app.Run();

    return 0;
}
catch (Exception ex)
{
    /*
     * The reason this file has this shape.
     *
     * Anything thrown above — a bad connection string, a missing signing key, a
     * DI registration that cannot be built, a port already in use — lands here
     * and is printed. Without it the process exits with a status code and no
     * output, which looks exactly like "it built and then did nothing".
     */
    Log.Fatal(ex, "The API failed to start.");

    // Also written plainly to stderr, in case the logger itself is the problem.
    Console.Error.WriteLine();
    Console.Error.WriteLine("=== STARTUP FAILED ===");
    Console.Error.WriteLine(ex.ToString());
    Console.Error.WriteLine();

    return 1;
}
finally
{
    // Serilog buffers. Without this the last messages — usually the ones
    // explaining the crash — are lost as the process exits.
    Log.CloseAndFlush();
}

// Exposed so integration tests can drive the app through WebApplicationFactory.
public partial class Program;
