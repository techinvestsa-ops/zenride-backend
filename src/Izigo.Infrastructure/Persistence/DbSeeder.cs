using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace Izigo.Infrastructure.Persistence;

/// <summary>
/// Seeds the minimum data required for the system to be usable on first boot.
/// All methods are idempotent — safe to call on every startup.
///
/// Seeded data:
///   1. PlatformConfig (CI + NG)
///   2. Super-admin staff account
///   3. FareRules for CI market (ZenCar, ZenBike, ZenCoRide, PackageSmall, PackageLarge)
///   4. DispatchConfig for CI + NG
///   5. CommissionConfig for CI + NG
///   6. FeatureFlags for CI + NG
///
/// Note: NG FareRules are intentionally not seeded here.
/// The CreateQuoteHandler does not yet filter rules by market (TODO 2.3).
/// Seed NG rules when market assignment is implemented to avoid ambiguous rule lookups.
/// </summary>
public static class DbSeeder
{
    public static async Task SeedAsync(IServiceProvider services)
    {
        using var scope  = services.CreateScope();
        var db           = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var config       = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var hasher       = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        var logger       = scope.ServiceProvider.GetRequiredService<ILogger<ApplicationDbContext>>();

        await db.Database.MigrateAsync();

        await SeedPlatformConfigAsync(db, logger);
        await SeedSuperAdminAsync(db, config, hasher, logger);
        await MarkOpenInvitesPendingAsync(db, logger);
        await MarkApprovedPapersAsync(db, logger);
        await SeedFareRulesAsync(db, logger);
        await ApplyGuineaFaresAsync(db, logger);
        await SeedDispatchConfigsAsync(db, logger);
        await SeedCommissionConfigsAsync(db, logger);
        await ApplyGuineaMoneyAsync(db, logger);
        await SeedFeatureFlagsAsync(db, logger);
        await SeedCiZonesAsync(db, logger);
        await SeedCiContentAsync(db, logger);
        await SeedBlogAsync(db, logger);
    }

    /// <summary>
    /// Approving a driver used to leave their papers marked "submitted". Papers that were
    /// already there when the driver was approved count as approved with them.
    /// </summary>
    public static async Task MarkApprovedPapersAsync(ApplicationDbContext db, ILogger logger)
    {
        var docs = await (
            from d in db.DriverDocuments
            from p in db.DriverProfiles.Where(p => p.Id == d.DriverId || p.UserId == d.DriverId)
            from o in db.DriverOnboardings.Where(o => o.DriverId == p.Id || o.DriverId == p.UserId)
            where d.Status == OnboardingStepStatus.Submitted && p.KycStatus == KycStatus.Approved
                  && o.ReviewedAt != null && d.CreatedAt <= o.ReviewedAt
            select new { Doc = d, o.ReviewedAt }).ToListAsync();
        if (docs.Count == 0) return;
        foreach (var x in docs)
        {
            x.Doc.Status = OnboardingStepStatus.Approved;
            x.Doc.ReviewedAt = x.ReviewedAt;
        }
        await db.SaveChangesAsync();
        logger.LogInformation("[Seed] Marked {Count} papers of approved drivers as approved.", docs.Count);
    }

    /// <summary>
    /// Invited admins stay pending until they accept. Older rows were created active by mistake.
    /// </summary>
    private static async Task MarkOpenInvitesPendingAsync(ApplicationDbContext db, ILogger logger)
    {
        var openEmails = await db.StaffInvites
            .Where(i => !i.IsUsed)
            .Select(i => i.Email)
            .Distinct()
            .ToListAsync();
        if (openEmails.Count == 0) return;

        var waiting = await db.Staff
            .Where(s => openEmails.Contains(s.Email) && s.Status == StaffStatus.Active)
            .ToListAsync();
        if (waiting.Count == 0) return;

        foreach (var person in waiting)
            person.Status = StaffStatus.Pending;

        await db.SaveChangesAsync();
        logger.LogInformation("[Seed] Marked {Count} unaccepted admin invite(s) as pending", waiting.Count);
    }

    // ── PlatformConfig ────────────────────────────────────────────────────────

    private static async Task SeedPlatformConfigAsync(ApplicationDbContext db, ILogger logger)
    {
        foreach (var market in new[] { "ci", "ng" })
        {
            if (await db.PlatformConfigs.AnyAsync(c => c.Market == market))
                continue;

            var cfg = new PlatformConfig
            {
                Market               = market,
                Currency             = market == "ci" ? "GNF" : "NGN",
                CurrencySymbol       = market == "ci" ? "GNF" : "₦",
                Country              = market == "ci" ? "GN" : "NG",
                DefaultMapCenterLat  = market == "ci" ? 9.6412m  : 6.4541m,
                DefaultMapCenterLng  = market == "ci" ? -13.5784m : 3.3947m,
                SupportPhone         = "",
                SosPhone             = "",
                ReferralEnabled      = true,
                WalletEnabled        = true,
                MaintenanceModeRider  = false,
                MaintenanceModeDriver = false
            };
            db.PlatformConfigs.Add(cfg);
            logger.LogInformation("[Seed] Created PlatformConfig for market={Market}", market);
        }

        await db.SaveChangesAsync();
    }

    // ── Super admin account ───────────────────────────────────────────────────

    private static async Task SeedSuperAdminAsync(ApplicationDbContext db,
        IConfiguration config, IPasswordHasher hasher, ILogger logger)
    {
        if (await db.Staff.AnyAsync(s => s.RoleKey == "super_admin"))
            return;

        var email    = config["Seed:SuperAdminEmail"]    ?? "admin@zenride.app";
        var name     = config["Seed:SuperAdminName"]     ?? "Super Admin";
        var password = config["Seed:SuperAdminPassword"] ?? "Admin@Zenride2025!";

        var staff = new Staff
        {
            Name               = name,
            Email              = email,
            RoleKey            = "super_admin",
            Markets            = ["ci", "ng"],
            Status             = StaffStatus.Active,
            TwoFaEnabled       = false,
            MustChangePassword = true,
            PasswordHash       = hasher.Hash(password)
        };
        db.Staff.Add(staff);
        await db.SaveChangesAsync();

        logger.LogInformation(
            "[Seed] Created super admin: email={Email} — CHANGE PASSWORD ON FIRST LOGIN", email);

        Console.WriteLine($"""
            ╔══════════════════════════════════════════════╗
            ║         INITIAL SUPER ADMIN CREATED          ║
            ║  Email:    {email,-34}║
            ║  Password: {password,-34}║
            ║  !! Change this password immediately !!      ║
            ╚══════════════════════════════════════════════╝
            """);
    }

    // Prices are in Guinean francs and sit under a private taxi in Conakry
    // (about 8,000 GNF per km, and 30,000–70,000 GNF for a short hop).

    private static async Task SeedFareRulesAsync(ApplicationDbContext db, ILogger logger)
    {
        if (await db.FareRules.AnyAsync(r => r.Market == "ci"))
            return;

        foreach (var rate in GuineaRates)
            db.FareRules.Add(NewGuineaRule(rate, version: 1));

        await db.SaveChangesAsync();
        logger.LogInformation("[Seed] Created Guinea fare rules for market=ci");
    }

    /// <summary>
    /// Replaces the old CFA-sized rates once. After that, admin edits stick
    /// because a car rate of 3,000 GNF per km is left alone.
    /// </summary>
    private static async Task ApplyGuineaFaresAsync(ApplicationDbContext db, ILogger logger)
    {
        var car = await db.FareRules
            .Where(r => r.Market == "ci" && r.IsActive && r.ServiceClass == ServiceClass.ZenCar)
            .OrderByDescending(r => r.Version)
            .FirstOrDefaultAsync();
        if (car is not null && car.PerKm >= 1_000)
            return;

        var config = await db.PlatformConfigs.FirstOrDefaultAsync(c => c.Market == "ci");
        if (config is not null)
        {
            config.Currency = "GNF";
            config.CurrencySymbol = "GNF";
            config.Country = "GN";
            config.DefaultMapCenterLat = 9.6412m;
            config.DefaultMapCenterLng = -13.5784m;
        }

        var active = await db.FareRules.Where(r => r.Market == "ci" && r.IsActive).ToListAsync();
        foreach (var rate in GuineaRates)
        {
            var current = active.FirstOrDefault(r => r.ServiceClass == rate.ServiceClass);
            if (current is null)
            {
                db.FareRules.Add(NewGuineaRule(rate, version: 1));
                continue;
            }

            current.Base = rate.Base;
            current.PerKm = rate.PerKm;
            current.PerMin = 0;
            current.Minimum = rate.Minimum;
            current.WaitingPerMin = rate.WaitingPerMin;
            current.WaitGraceMin = 10;
            current.CancellationFee = rate.CancellationFee;
            current.TrafficDelayMin = 15;
            current.TrafficPercent = 8m;
        }

        await db.SaveChangesAsync();
        logger.LogInformation("[Seed] Set Conakry fares in GNF, under local taxi rates");
    }

    private static FareRule NewGuineaRule(GuineaRate rate, int version) => new()
    {
        ServiceClass = rate.ServiceClass,
        Base = rate.Base,
        PerKm = rate.PerKm,
        PerMin = 0,
        Minimum = rate.Minimum,
        WaitingPerMin = rate.WaitingPerMin,
        WaitGraceMin = 10,
        CancellationFee = rate.CancellationFee,
        TrafficDelayMin = 15,
        TrafficPercent = 8m,
        IsActive = true,
        Version = version,
        Market = "ci"
    };

    private readonly record struct GuineaRate(
        ServiceClass ServiceClass, long Base, long PerKm, long Minimum,
        long WaitingPerMin, long CancellationFee);

    private static readonly GuineaRate[] GuineaRates =
    [
        new(ServiceClass.ZenCar,        2_000, 3_000, 7_000, 200, 2_000),
        new(ServiceClass.ZenBike,       1_000, 1_800, 4_000, 100, 1_000),
        new(ServiceClass.ZenCoRide,       500,   800, 2_000,  50,   500),
        new(ServiceClass.PackageSmall,  1_500, 2_200, 5_000,   0,     0),
        new(ServiceClass.PackageLarge,  2_500, 3_200, 8_000,   0,     0),
    ];

    // ── Dispatch Config ───────────────────────────────────────────────────────

    private static async Task SeedDispatchConfigsAsync(ApplicationDbContext db, ILogger logger)
    {
        foreach (var market in new[] { "ci", "ng" })
        {
            var existing = await db.DispatchConfigs.FirstOrDefaultAsync(d => d.Market == market);
            // An existing market keeps whatever ops set in the dashboard.
            if (existing is not null)
                continue;

            db.DispatchConfigs.Add(new DispatchConfig
            {
                Market               = market,
                // Short enough that an unanswered offer moves on quickly
                // (a rider waits one window per round of drivers).
                OfferTimeoutSeconds  = 20,
                SearchRadiusM        = 3000,
                Strategy             = "broadcast",
                MaxConcurrentOffers  = 3,
                LocationPingOnTripS  = 5,
                LocationPingIdleS    = 20
            });
            logger.LogInformation("[Seed] Created DispatchConfig for market={Market}", market);
        }

        await db.SaveChangesAsync();
    }

    // ── Commission Config ─────────────────────────────────────────────────────

    private static async Task SeedCommissionConfigsAsync(ApplicationDbContext db, ILogger logger)
    {
        foreach (var market in new[] { "ci", "ng" })
        {
            if (await db.CommissionConfigs.AnyAsync(c => c.Market == market))
                continue;

            db.CommissionConfigs.Add(new CommissionConfig
            {
                CommissionRate       = 0.25m,   // 25% platform commission
                BonusRate            = 0.035m,  // 3.5% ChopMonie bonus pool
                BonusLabel           = "ChopMonie Bonus",
                CashSettlementCap    = market == "ci" ? 150_000 : 5_000,  // GNF / NGN
                VerticalOverridesJson = "{}",
                Version              = 1,
                Market               = market
            });
            logger.LogInformation("[Seed] Created CommissionConfig for market={Market}", market);
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Moves limits and wallets left over from CFA francs to Guinean francs,
    /// once: afterwards no row matches. Balances are already GNF, since trips
    /// are priced in it. A 10,000 cap is about one US dollar in GNF and would
    /// take drivers offline after a trip or two.
    /// </summary>
    private static async Task ApplyGuineaMoneyAsync(ApplicationDbContext db, ILogger logger)
    {
        var caps = await db.CommissionConfigs
            .Where(c => c.Market == "ci" && c.CashSettlementCap == 10_000)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.CashSettlementCap, 150_000L));
        var riders = await db.Wallets
            .Where(w => w.Currency == "XOF")
            .ExecuteUpdateAsync(u => u
                .SetProperty(w => w.Currency, "GNF")
                .SetProperty(w => w.MinTopup, w => w.MinTopup == 500 ? 5_000 : w.MinTopup)
                .SetProperty(w => w.MaxBalance, w => w.MaxBalance == 1_000_000 ? 15_000_000 : w.MaxBalance));
        var drivers = await db.DriverWallets
            .Where(w => w.Currency == "XOF")
            .ExecuteUpdateAsync(u => u
                .SetProperty(w => w.Currency, "GNF")
                .SetProperty(w => w.MinWithdrawal, w => w.MinWithdrawal == 1_000 ? 10_000 : w.MinWithdrawal));

        if (caps + riders + drivers > 0)
            logger.LogInformation("[Seed] Moved to GNF: caps={Caps} rider wallets={Riders} driver wallets={Drivers}",
                caps, riders, drivers);
    }

    // ── Feature Flags ─────────────────────────────────────────────────────────

    private static async Task SeedFeatureFlagsAsync(ApplicationDbContext db, ILogger logger)
    {
        var flags = new (string Key, string Description, bool Enabled)[]
        {
            ("co_ride_enabled",   "Enable Co-Ride (shared trips) vertical",           true),
            ("package_enabled",   "Enable Package Delivery vertical",                  true),
            ("food_enabled",      "Enable Food Delivery vertical (future)",            false),
            ("scheduled_rides",   "Allow riders to schedule trips in advance",         false),
            ("tipping",           "Allow riders to tip drivers after a trip",           false),
            ("wallet_transfer",   "Allow wallet-to-wallet transfers between riders",   true),
            ("instant_payout",    "Enable instant driver payout (higher fee)",         false),
            ("referrals",         "Enable referral programme",                         true),
            ("masked_calls",      "Mask phone numbers via proxy when calling driver",  true),
            ("biometric_login",   "Allow biometric (fingerprint/face) login",          true),
            ("surge_pricing",     "Raise ride fares (max 1.5x) when riders outnumber free drivers nearby", false)
        };

        int seeded = 0;
        foreach (var market in new[] { "ci", "ng" })
        {
            foreach (var (key, description, enabled) in flags)
            {
                if (await db.FeatureFlags.AnyAsync(f => f.Key == key && f.Market == market))
                    continue;

                db.FeatureFlags.Add(new FeatureFlag
                {
                    Key         = key,
                    Description = description,
                    Enabled     = enabled,
                    RolloutPct  = 100,
                    Scope       = "global",
                    Market      = market
                });
                seeded++;
            }
        }

        if (seeded > 0)
        {
            await db.SaveChangesAsync();
            logger.LogInformation("[Seed] Created {Count} FeatureFlags", seeded);
        }
    }

    // ── Conakry service zones (ci) ────────────────────────────────────────────

    private static async Task SeedCiZonesAsync(ApplicationDbContext db, ILogger logger)
    {
        if (await db.Zones.AnyAsync(z => z.Market == "ci"))
            return;

        var districts = new (string Name, decimal Lat, decimal Lng)[]
        {
            ("Kaloum",  9.5092m, -13.7122m),
            ("Dixinn",  9.5370m, -13.6773m),
            ("Matam",   9.5350m, -13.6530m),
            ("Ratoma",  9.5770m, -13.6550m),
            ("Matoto",  9.6180m, -13.6020m),
        };

        foreach (var (name, lat, lng) in districts)
        {
            var d = 0.015m;
            var ci  = CultureInfo.InvariantCulture;
            var polygon = string.Format(ci,
                "{{\"type\":\"Polygon\",\"coordinates\":[[[{0},{1}],[{2},{3}],[{4},{5}],[{6},{7}],[{0},{1}]]]}}",
                lng - d, lat - d, lng + d, lat - d, lng + d, lat + d, lng - d, lat + d);

            db.Zones.Add(new Zone
            {
                Name             = name,
                Market           = "ci",
                Status           = "live",
                CenterLat        = lat,
                CenterLng        = lng,
                PolygonGeoJson   = polygon,
                VerticalsEnabled = [Vertical.Ride, Vertical.CoRide, Vertical.Package]
            });
        }

        await db.SaveChangesAsync();
        logger.LogInformation("[Seed] Created {Count} zones for market=ci", districts.Length);
    }

    // ── Sample CMS pages (ci) ─────────────────────────────────────────────────

    /// <summary>
    /// The articles the website started with, so the team can change them in the dashboard.
    /// Published posts are never deleted, so this runs once.
    /// </summary>
    public static async Task SeedBlogAsync(ApplicationDbContext db, ILogger logger)
    {
        if (await db.BlogPosts.AnyAsync()) return;
        var files = typeof(DbSeeder).Assembly;
        foreach (var name in files.GetManifestResourceNames().Where(n => n.StartsWith("blog/") && n.EndsWith(".en.md")))
        {
            var (en, bodyEn) = Read(name);
            var (fr, bodyFr) = Read(name.Replace(".en.md", ".fr.md"));
            db.BlogPosts.Add(new BlogPost
            {
                Slug = name["blog/".Length..^".en.md".Length], Category = en["category"], Order = int.Parse(en["order"]),
                TitleEn = en["title"], IntroEn = en["intro"], BodyEn = bodyEn,
                TitleFr = fr["title"], IntroFr = fr["intro"], BodyFr = bodyFr,
                IsPublished = true, UpdatedByName = "ZenRide",
                PublishedAt = DateTime.SpecifyKind(DateTime.ParseExact(en["date"], "yyyy-MM-dd", null), DateTimeKind.Utc),
            });
        }
        logger.LogInformation("[Seed] Added {Count} rows for the blog.", await db.SaveChangesAsync());

        (Dictionary<string, string> Meta, string Body) Read(string name)
        {
            using var reader = new StreamReader(files.GetManifestResourceStream(name)!);
            var parts = reader.ReadToEnd().Replace("\r", "").Split("---\n", 3);
            return (parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(": ", 2)).ToDictionary(l => l[0], l => l[1].Trim()), parts[2].Trim());
        }
    }

    private static async Task SeedCiContentAsync(ApplicationDbContext db, ILogger logger)
    {
        var pages = new (string Slug, string Body)[]
        {
            ("terms", "En utilisant ZenRide, vous acceptez nos conditions de service pour les courses, livraisons et paiements."),
            ("privacy", "Nous collectons uniquement les données nécessaires au service, à la sécurité et au support client."),
            ("about", "ZenRide connecte passagers, chauffeurs et coursiers à Conakry et au-delà."),
            ("driver-terms", "Les chauffeurs partenaires respectent les règles KYC, de sécurité et de règlement des espèces."),
        };

        var seeded = 0;
        foreach (var (slug, body) in pages)
        {
            if (await db.AppPages.AnyAsync(p => p.Market == "ci" && p.Slug == slug && p.Language == "fr"))
                continue;

            db.AppPages.Add(new AppPage
            {
                Slug          = slug,
                Market        = "ci",
                Language      = "fr",
                ContentFormat = "markdown",
                Content       = body,
                UpdatedAt     = DateTime.UtcNow
            });
            seeded++;
        }

        if (seeded > 0)
        {
            await db.SaveChangesAsync();
            logger.LogInformation("[Seed] Created {Count} AppPages for market=ci", seeded);
        }
    }
}
