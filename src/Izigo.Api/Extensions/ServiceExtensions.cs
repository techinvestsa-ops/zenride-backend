using System.Text;
using System.Threading.RateLimiting;
using Hangfire;
using Hangfire.SqlServer;
using Izigo.Api.Hubs;
using Izigo.Api.Services;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Infrastructure.Jobs;
using Izigo.Infrastructure.Jobs.Processors;
using Izigo.Infrastructure.Persistence;
using Izigo.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

// Infrastructure using aliases handled by project references

namespace Izigo.Api.Extensions;

public static class ServiceExtensions
{
    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<ApplicationDbContext>(opts =>
            opts.UseSqlServer(config.GetConnectionString("DefaultConnection"),
                sql => sql.EnableRetryOnFailure(3)));

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<ApplicationDbContext>());
        return services;
    }

    public static IServiceCollection AddJwtAuth(this IServiceCollection services, IConfiguration config)
    {
        var secret = config["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret required");
        var key = Encoding.UTF8.GetBytes(secret);
        var issuer = config["Jwt:Issuer"] ?? "izigo-api";
        var appAudience = config["Jwt:Audience"] ?? "izigo-apps";
        var adminAudience = config["Jwt:AdminAudience"] ?? "izigo-admin";
        var clockSkew = TimeSpan.FromSeconds(
            int.TryParse(config["Jwt:ClockSkewSeconds"], out var s) ? s : 30);

        services.AddAuthentication(opts =>
        {
            opts.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            opts.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer("AppBearer", opts =>
        {
            // Keep JWT claim names as issued ("role", "phone", …). Inbound remapping
            // breaks RequireClaim("role") and other short-name policy checks.
            opts.MapInboundClaims = false;
            opts.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidateAudience = true,
                ValidateLifetime = true, ValidateIssuerSigningKey = true,
                ValidIssuer = issuer, ValidAudience = appAudience,
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ClockSkew = clockSkew,
                RoleClaimType = "role",
            };
            // SignalR WebSocket connections pass the JWT as ?access_token= since
            // browsers cannot set Authorization headers on WebSocket upgrade requests.
            opts.Events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    var token = ctx.Request.Query["access_token"];
                    if (!string.IsNullOrEmpty(token) &&
                        ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                        ctx.Token = token;
                    return Task.CompletedTask;
                }
            };
        })
        .AddJwtBearer("AdminBearer", opts =>
        {
            opts.MapInboundClaims = false;
            opts.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidateAudience = true,
                ValidateLifetime = true, ValidateIssuerSigningKey = true,
                ValidIssuer = issuer, ValidAudience = adminAudience,
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ClockSkew = clockSkew,
                RoleClaimType = "role",
            };
            opts.Events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    var token = ctx.Request.Query["access_token"];
                    if (!string.IsNullOrEmpty(token) &&
                        ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                        ctx.Token = token;
                    return Task.CompletedTask;
                }
            };
        });

        services.AddAuthorizationBuilder()
            .AddPolicy("AppPolicy", p =>
                p.AddAuthenticationSchemes("AppBearer").RequireAuthenticatedUser())
            .AddPolicy("AdminPolicy", p =>
                p.AddAuthenticationSchemes("AdminBearer").RequireAuthenticatedUser()
                 .RequireClaim("is_staff", "true"))
            .AddPolicy("RiderPolicy", p =>
                p.AddAuthenticationSchemes("AppBearer").RequireAuthenticatedUser()
                 .RequireRole("rider"))
            .AddPolicy("DriverPolicy", p =>
                p.AddAuthenticationSchemes("AppBearer").RequireAuthenticatedUser()
                 .RequireRole("driver"));

        return services;
    }

    /// <summary>
    /// Rate limits. Signed-in calls count per account, anonymous ones per IP address.
    /// Mobile networks put many customers behind one IP, so the anonymous limits
    /// leave room for that; the per-phone OTP cap (Otp:MaxPerHour) is the strict one.
    /// - "otp"          20 / 10 min  sending a code (each one is an SMS we pay for)
    /// - "auth"         60 / 10 min  guessing a code or password
    /// - "check_avail"  20 / 1 min   availability checks
    /// - everything     300 / 1 min
    /// </summary>
    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(opts =>
        {
            opts.RejectionStatusCode = 429;
            opts.OnRejected = async (ctx, ct) =>
            {
                ctx.HttpContext.Response.ContentType = "application/json";
                await ctx.HttpContext.Response.WriteAsync(
                    """{"success":false,"error":{"code":"RATE_LIMITED","message":"Too many requests. Please wait a moment and try again."}}""", ct);
            };

            opts.AddPolicy("otp",         ctx => PerIp(ctx, 20, TimeSpan.FromMinutes(10)));
            opts.AddPolicy("auth",        ctx => PerIp(ctx, 60, TimeSpan.FromMinutes(10)));
            opts.AddPolicy("check_avail", ctx => PerIp(ctx, 20, TimeSpan.FromMinutes(1)));

            opts.AddPolicy("share_reply", ctx => PerIp(ctx, 30, TimeSpan.FromMinutes(5)));

            opts.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                // Every colleague's request comes from the dashboard's own server, so they share
                // one address. With the public limit a few busy screens would lock out the whole team.
                if (ctx.Request.Path.StartsWithSegments("/api/v1/admin") &&
                    !ctx.Request.Path.StartsWithSegments("/api/v1/admin/auth"))   // guessing passwords stays slow
                    return Window($"admin-ip:{ctx.Connection.RemoteIpAddress}", 3000, TimeSpan.FromMinutes(1));

                var user = ctx.User.Identity?.IsAuthenticated == true ? ctx.User.FindFirst("sub")?.Value : null;
                return user is null ? PerIp(ctx, 300, TimeSpan.FromMinutes(1)) : Window($"user:{user}", 300, TimeSpan.FromMinutes(1));
            });
        });

        return services;

        static RateLimitPartition<string> PerIp(HttpContext ctx, int permits, TimeSpan window) =>
            Window($"ip:{ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"}", permits, window);

        static RateLimitPartition<string> Window(string key, int permits, TimeSpan window) =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                Window = window, PermitLimit = permits, QueueLimit = 0, AutoReplenishment = true,
            });
    }

    public static IServiceCollection AddHangfire(this IServiceCollection services, IConfiguration config)
    {
        services.AddHangfire(h => h
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSqlServerStorage(config.GetConnectionString("DefaultConnection"),
                new SqlServerStorageOptions
                {
                    CommandBatchMaxTimeout        = TimeSpan.FromMinutes(5),
                    SlidingInvisibilityTimeout    = TimeSpan.FromMinutes(5),
                    QueuePollInterval             = TimeSpan.Zero,
                    UseRecommendedIsolationLevel  = true,
                    DisableGlobalLocks            = true
                }));

        // Always start the Hangfire server — required for jobs to actually run.
        // Dispatch rounds, offer expiries, broadcasts and reports share these
        // workers; with too few, offers queue behind each other at peak.
        services.AddHangfireServer(opts =>
        {
            opts.WorkerCount = config.GetValue("Hangfire:WorkerCount", 10);
            opts.Queues      = ["default"];
        });

        return services;
    }

    public static IServiceCollection AddApplicationSettings(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<OtpSettings>       (config.GetSection("Otp"));
        services.Configure<AppSettings>        (config.GetSection("App"));
        services.Configure<QuoteSettings>      (config.GetSection("Quote"));
        services.Configure<OpsSettings>        (config.GetSection("Ops"));
        services.Configure<SafetySettings>     (config.GetSection("Safety"));
        services.Configure<AdminAuthSettings>  (config.GetSection("AdminAuth"));
        services.Configure<DispatchSettings>   (config.GetSection("DispatchDefaults"));
        return services;
    }

    public static IServiceCollection AddInfrastructureServices(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<ITokenService, TokenService>();
        services.AddScoped<IPasswordHasher, PasswordHasher>();
        services.AddScoped<IOtpService, OtpService>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<ICurrentStaffService, CurrentStaffService>();
        services.AddScoped<IAuditService, AuditService>();
        services.AddScoped<IFileStorageService, LocalFileStorageService>();
        services.AddScoped<IIdempotencyService, IdempotencyService>();
        services.AddScoped<IGeoService, GoogleMapsService>();
        services.AddScoped<IPaymentGateway, PaymentGatewayService>();
        services.AddSingleton<AdminStaffPresenceTracker>();
        services.AddSingleton<AdminStaffPresenceService>();
        services.AddSingleton<IRealtimeService, SignalRRealtimeService>();
        services.AddSingleton<IPushService, FcmPushService>();
        services.AddScoped<IEmailService, SmtpEmailService>();
        services.AddScoped<ISmsService>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var provider = cfg["Sms:Provider"]?.Trim() ?? "Termii";
            ISmsService sms = provider.Equals("ProSmsMtn", StringComparison.OrdinalIgnoreCase)
                ? ActivatorUtilities.CreateInstance<ProSmsMtnSmsService>(sp)
                : ActivatorUtilities.CreateInstance<TermiiSmsService>(sp);
            return ActivatorUtilities.CreateInstance<CountedSmsService>(sp, sms);
        });
        services.AddScoped<IJobDispatcher, HangfireJobDispatcher>();
        // Hangfire job processors — must be registered so DI can inject their dependencies
        services.AddScoped<ReportJobProcessor>();
        services.AddScoped<BroadcastJobProcessor>();
        services.AddScoped<GenericJobProcessor>();
        services.AddScoped<DispatchJobProcessor>();
        services.AddScoped<LocationPointCleanupJob>();
        services.AddScoped<Izigo.Application.Features.Sharing.TripWatch>();
        services.AddScoped<TripWatchJob>();
        services.AddHttpClient("fcm");
        // CinetPay rejects requests without a User-Agent (its error 1010).
        services.AddHttpClient("payment", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Izigo-API/1.0");
            c.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHttpClient("maps");
        // A build hook address is a secret, and the default logging writes addresses down.
        services.AddHttpClient("website").RemoveAllLoggers();
        services.AddScoped<IWebsite, Website>();
        services.AddHttpClient("sms");
        return services;
    }

    public static IServiceCollection AddMediatRServices(this IServiceCollection services)
    {
        services.AddMediatR(cfg =>
            cfg.RegisterServicesFromAssembly(
                typeof(Application.Common.Models.ApiResponse).Assembly));
        return services;
    }

    public static IServiceCollection AddSwaggerServices(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(opts =>
        {
            opts.SwaggerDoc("v1", new OpenApiInfo
            {
                Title   = "Izigo API",
                Version = "v1",
                Description = "Rider + Driver API and Admin Console — Ride, Co-Ride, Package verticals"
            });

        // Use the full namespace-qualified name as schema ID to prevent collisions
        // when the same simple type name appears in both app and admin namespaces
        // (e.g. ForgotPasswordRequest in Features.Auth.Dtos vs Features.Admin.Auth.Dtos).
        opts.CustomSchemaIds(type =>
            (type.FullName ?? type.Name)
                .Replace("+", ".")           // flatten nested types
                .Replace("Izigo.Application.Features.", "")  // trim long common prefix
                .Replace("Izigo.Api.Controllers.", ""));

        // If a route still has ambiguous actions, take the first rather than throw.
        opts.ResolveConflictingActions(apiDescriptions => apiDescriptions.First());

            // Bearer token auth in Swagger UI
            var scheme = new OpenApiSecurityScheme
            {
                Name         = "Authorization",
                Type         = SecuritySchemeType.Http,
                Scheme       = "bearer",
                BearerFormat = "JWT",
                In           = ParameterLocation.Header,
                Description  = "Paste your access_token here (without 'Bearer ' prefix)"
            };
            opts.AddSecurityDefinition("Bearer", scheme);
            opts.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference
                        {
                            Type = ReferenceType.SecurityScheme,
                            Id   = "Bearer"
                        }
                    },
                    Array.Empty<string>()
                }
            });
        });

        return services;
    }
}
