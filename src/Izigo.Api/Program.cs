using Hangfire;
using Izigo.Api.Extensions;
using Izigo.Api.Hubs;
using Izigo.Api.Middleware;
using Izigo.Infrastructure.Persistence;
using Izigo.Infrastructure.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((ctx, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .WriteTo.Console());

    // ── Infrastructure ──────────────────────────────────────────────────────
    builder.Services.AddDatabase(builder.Configuration);
    builder.Services.AddJwtAuth(builder.Configuration);
    builder.Services.AddApiRateLimiting();
    builder.Services.AddHangfire(builder.Configuration);
    builder.Services.AddApplicationSettings(builder.Configuration);
    builder.Services.AddInfrastructureServices();
    builder.Services.AddMediatRServices();

    // ── API ─────────────────────────────────────────────────────────────────
    builder.Services.AddControllers()
        .AddJsonOptions(opts =>
        {
            opts.JsonSerializerOptions.PropertyNamingPolicy =
                System.Text.Json.JsonNamingPolicy.SnakeCaseLower;
            opts.JsonSerializerOptions.Converters.Add(new Izigo.Application.Common.Json.UtcDateTimeConverter());
            opts.JsonSerializerOptions.DefaultIgnoreCondition =
                System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        });

    builder.Services.AddSwaggerServices();
    builder.Services.AddSingleton<Microsoft.AspNetCore.SignalR.IUserIdProvider, IzigoUserIdProvider>();
    var signalR = builder.Services.AddSignalR(options =>
    {
        options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
        // Exception details help in development but leak internals in production.
        options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    }).AddJsonProtocol(options =>
    {
        options.PayloadSerializerOptions.PropertyNamingPolicy =
            System.Text.Json.JsonNamingPolicy.SnakeCaseLower;
        options.PayloadSerializerOptions.Converters.Add(new Izigo.Application.Common.Json.UtcDateTimeConverter());
    });

    // With more than one API instance, connections are spread across servers
    // and a rider and their driver may land on different ones. Azure SignalR
    // Service relays messages between them. Set Azure:SignalR:ConnectionString
    // (app setting Azure__SignalR__ConnectionString) before scaling out;
    // without it, run a single instance.
    var azureSignalR = builder.Configuration["Azure:SignalR:ConnectionString"];
    if (!string.IsNullOrWhiteSpace(azureSignalR))
        signalR.AddAzureSignalR(azureSignalR);

    var corsOrigins = (builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [])
        .Append(builder.Environment.IsDevelopment() ? "http://localhost:3000" : "")
        .Append("https://admin-dashboard-tisa.azurewebsites.net")
        .Append("https://admin.zenride.app")
        .Where(origin => !string.IsNullOrWhiteSpace(origin))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    builder.Services.AddCors(opts =>
    {
        opts.AddDefaultPolicy(p => p
            .WithOrigins(corsOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
        opts.AddPolicy(Izigo.Api.Controllers.V1.SafetyController.PublicCors, p => p
            .AllowAnyOrigin().AllowAnyHeader().WithMethods("GET", "POST"));
    });

    // ── App ─────────────────────────────────────────────────────────────────
    var app = builder.Build();

    if (!app.Environment.IsDevelopment())
        ProductionConfigCheck.Log(app.Configuration);

    // App Service's front end passes the caller's address in X-Forwarded-For; without
    // this every caller has the same IP and shares one rate limit. Only trusted there,
    // where nothing can reach the app except through that front end.
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME")))
    {
        var forwarded = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1,
        };
        forwarded.KnownNetworks.Clear();
        forwarded.KnownProxies.Clear();
        app.UseForwardedHeaders(forwarded);
    }

    // CORS has to wrap error responses. Otherwise a failed login is reported
    // by the browser as a CORS error and the real status never surfaces.
    app.UseCors();
    app.UseMiddleware<ExceptionMiddleware>();
    app.UseSerilogRequestLogging();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseRateLimiter();   // after authorization, so signed-in users are limited per account
    app.UseMiddleware<AccountLockMiddleware>();

    var uploadRoot = LocalFileStorageService.ResolveRoot(builder.Configuration);
    Directory.CreateDirectory(uploadRoot);
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/uploads", out var file) &&
            !LocalFileStorageService.MayServe(app.Configuration, file.Value?.TrimStart('/') ?? "",
                ctx.Request.Query["exp"], ctx.Request.Query["sig"]))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await next();
    });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(uploadRoot),
        RequestPath = "/uploads",
    });

    app.MapControllers();
    app.MapHub<IzigoHub>("/hubs/izigo");
    app.MapHub<AdminHub>("/hubs/admin");

    // Lists every endpoint, admin ones included, so it stays off public servers
    // unless Swagger:Enabled is set (staging).
    if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
    {
        app.UseSwagger();
        app.UseSwaggerUI(opts =>
        {
            opts.SwaggerEndpoint("v1/swagger.json", "Izigo API v1");
            opts.RoutePrefix = "swagger";
        });
    }
    if (app.Environment.IsDevelopment())
    {
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
    }
    app.UseHangfireDashboard(
        builder.Configuration["Hangfire:DashboardPath"] ?? "/admin/jobs");

    // Seed PlatformConfig + initial super-admin on every startup (idempotent)
    await DbSeeder.SeedAsync(app.Services);

    // Nightly at 03:00 UTC, a quiet hour in West Africa. A Hangfire problem
    // must not stop the API from starting.
    try
    {
        app.Services.GetRequiredService<Hangfire.IRecurringJobManager>()
            .AddOrUpdate<Izigo.Infrastructure.Jobs.Processors.LocationPointCleanupJob>(
                "driver-location-cleanup", j => j.RunAsync(CancellationToken.None), Hangfire.Cron.Daily(3));
        app.Services.GetRequiredService<Hangfire.IRecurringJobManager>()
            .AddOrUpdate<Izigo.Infrastructure.Jobs.Processors.TripWatchJob>(
                "trip-watch", j => j.RunAsync(CancellationToken.None), Hangfire.Cron.Minutely());
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Could not register the recurring jobs");
    }

    // The OTP code in API responses lets anyone sign in as any phone number.
    // Fine on a developer machine, never on a server users can reach.
    if (!app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Otp:ExposeDevCode"))
        Log.Warning("Otp:ExposeDevCode is ON in {Env}: login codes are returned in API responses. Turn it off before real users sign in.",
            app.Environment.EnvironmentName);

    Log.Information("Izigo API starting on {Env}", app.Environment.EnvironmentName);
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application failed to start");
}
finally
{
    Log.CloseAndFlush();
}

// Required for WebApplicationFactory<Program> in integration tests
public partial class Program { }
