using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Infrastructure.Persistence;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : DbContext(options), IApplicationDbContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<DriverProfile> DriverProfiles => Set<DriverProfile>();
    public DbSet<UserDevice> UserDevices => Set<UserDevice>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<SavedPlace> SavedPlaces => Set<SavedPlace>();
    public DbSet<EmergencyContact> EmergencyContacts => Set<EmergencyContact>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<BiometricToken> BiometricTokens => Set<BiometricToken>();
    public DbSet<OtpRecord> OtpRecords => Set<OtpRecord>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<Vehicle> Vehicles => Set<Vehicle>();
    public DbSet<DriverDocument> DriverDocuments => Set<DriverDocument>();
    public DbSet<DriverOnboarding> DriverOnboardings => Set<DriverOnboarding>();
    public DbSet<DriverLocationPoint> DriverLocationPoints => Set<DriverLocationPoint>();
    public DbSet<PayoutMethod> PayoutMethods => Set<PayoutMethod>();
    public DbSet<Trip> Trips => Set<Trip>();
    public DbSet<TripStateHistory> TripStateHistories => Set<TripStateHistory>();
    public DbSet<Quote> Quotes => Set<Quote>();
    public DbSet<CoRideListing> CoRideListings => Set<CoRideListing>();
    public DbSet<CoRideBooking> CoRideBookings => Set<CoRideBooking>();
    public DbSet<Package> Packages => Set<Package>();
    public DbSet<TripShare> TripShares => Set<TripShare>();
    public DbSet<TextMessage> TextMessages => Set<TextMessage>();
    public DbSet<TripSafetyCheck> TripSafetyChecks => Set<TripSafetyCheck>();
    public DbSet<Wallet> Wallets => Set<Wallet>();
    public DbSet<WalletTransaction> WalletTransactions => Set<WalletTransaction>();
    public DbSet<DriverWallet> DriverWallets => Set<DriverWallet>();
    public DbSet<DriverWalletTransaction> DriverWalletTransactions => Set<DriverWalletTransaction>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();
    public DbSet<Payout> Payouts => Set<Payout>();
    public DbSet<PayoutAttempt> PayoutAttempts => Set<PayoutAttempt>();
    public DbSet<UserPaymentMethod> UserPaymentMethods => Set<UserPaymentMethod>();
    public DbSet<FareRule> FareRules => Set<FareRule>();
    public DbSet<CommissionConfig> CommissionConfigs => Set<CommissionConfig>();
    public DbSet<SurgeZone> SurgeZones => Set<SurgeZone>();
    public DbSet<Zone> Zones => Set<Zone>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
    public DbSet<SupportTicketMessage> SupportTicketMessages => Set<SupportTicketMessage>();
    public DbSet<AccountReport> AccountReports => Set<AccountReport>();
    public DbSet<SosIncident> SosIncidents => Set<SosIncident>();
    public DbSet<SosNote> SosNotes => Set<SosNote>();
    public DbSet<Coupon> Coupons => Set<Coupon>();
    public DbSet<Broadcast> Broadcasts => Set<Broadcast>();
    public DbSet<Incentive> Incentives => Set<Incentive>();
    public DbSet<BackgroundJob> BackgroundJobs => Set<BackgroundJob>();
    public DbSet<CancellationReason> CancellationReasons => Set<CancellationReason>();
    public DbSet<CoRideRequest> CoRideRequests => Set<CoRideRequest>();
    public DbSet<DeviceDiagnostic> DeviceDiagnostics => Set<DeviceDiagnostic>();
    public DbSet<PlatformConfig> PlatformConfigs => Set<PlatformConfig>();
    public DbSet<AppPage> AppPages => Set<AppPage>();
    public DbSet<BlogPost> BlogPosts => Set<BlogPost>();
    public DbSet<OnboardingSlide> OnboardingSlides => Set<OnboardingSlide>();
    public DbSet<Banner> Banners => Set<Banner>();
    public DbSet<Staff> Staff => Set<Staff>();
    public DbSet<StaffRefreshToken> StaffRefreshTokens => Set<StaffRefreshToken>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<TwoFaChallenge> TwoFaChallenges => Set<TwoFaChallenge>();
    public DbSet<TwoFaRecoveryCode> TwoFaRecoveryCodes => Set<TwoFaRecoveryCode>();
    public DbSet<StaffInvite> StaffInvites => Set<StaffInvite>();
    public DbSet<StaffPasswordReset> StaffPasswordResets => Set<StaffPasswordReset>();
    public DbSet<DispatchConfig> DispatchConfigs => Set<DispatchConfig>();
    public DbSet<FeatureFlag> FeatureFlags => Set<FeatureFlag>();
    public DbSet<Integration> Integrations => Set<Integration>();
    public DbSet<StaffRoleCustomization> StaffRoleCustomizations => Set<StaffRoleCustomization>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

        // ── Hot-path indexes ────────────────────────────────────────────────
        // Nearby drivers (every rider on the home map, every few seconds) and
        // dispatch filter online drivers by location freshness and position.
        modelBuilder.Entity<DriverProfile>()
            .HasIndex(d => new { d.IsOnline, d.LastLocationAt })
            .IncludeProperties(d => new { d.LastLat, d.LastLng });

        // Every online driver adds a point every few seconds.
        modelBuilder.Entity<DriverLocationPoint>().HasIndex(p => new { p.DriverId, p.RecordedAt });
        modelBuilder.Entity<Conversation>().HasIndex(c => c.CoRideBookingId).IsUnique();
        modelBuilder.Entity<DriverLocationPoint>().HasIndex(p => p.JobId);
        modelBuilder.Entity<DriverLocationPoint>().HasIndex(p => p.RecordedAt);

        // Offer polls (driver + state), rider history, and dispatch rounds.
        modelBuilder.Entity<Trip>().HasIndex(t => new { t.DriverId, t.JobState });
        modelBuilder.Entity<Trip>().HasIndex(t => new { t.RiderId, t.CreatedAt });
        modelBuilder.Entity<Trip>().HasIndex(t => new { t.Market, t.JobState, t.CreatedAt });

        // Every open tracking page asks by token every few seconds.
        modelBuilder.Entity<SosNote>().HasIndex(n => n.IncidentId);
        modelBuilder.Entity<AppPage>().Property(p => p.IsPublished).HasDefaultValue(true);
        modelBuilder.Entity<BlogPost>().Property(p => p.Slug).HasMaxLength(80);
        modelBuilder.Entity<BlogPost>().HasIndex(p => p.Slug).IsUnique();
        modelBuilder.Entity<TripShare>().Property(s => s.Token).HasMaxLength(64);
        modelBuilder.Entity<TripShare>().HasIndex(s => s.Token).IsUnique();
        modelBuilder.Entity<TripShare>().HasIndex(s => s.SubjectId);
        modelBuilder.Entity<TripSafetyCheck>().HasIndex(c => new { c.OwnerId, c.CreatedAt });
        modelBuilder.Entity<TripSafetyCheck>().HasIndex(c => c.SubjectId);
        modelBuilder.Entity<TripSafetyCheck>().HasIndex(c => c.CreatedAt);

        // ── Lost-update protection ──────────────────────────────────────────
        // An UPDATE only applies if these still hold what was read. Otherwise two
        // drivers could win one trip, or two requests spend one balance.
        modelBuilder.Entity<Trip>().Property(t => t.JobState).IsConcurrencyToken();
        modelBuilder.Entity<Trip>().Property(t => t.DriverId).IsConcurrencyToken();
        modelBuilder.Entity<Quote>().Property(q => q.IsUsed).IsConcurrencyToken();
        modelBuilder.Entity<Wallet>().Property(w => w.Balance).IsConcurrencyToken();
        modelBuilder.Entity<DriverWallet>().Property(w => w.AvailableBalance).IsConcurrencyToken();
        modelBuilder.Entity<DriverWallet>().Property(w => w.PendingCashSettlement).IsConcurrencyToken();
        modelBuilder.Entity<Payment>().Property(p => p.Status).IsConcurrencyToken();
        modelBuilder.Entity<Payout>().Property(p => p.Status).IsConcurrencyToken();
        modelBuilder.Entity<CoRideListing>().Property(l => l.SeatsTaken).IsConcurrencyToken();
        modelBuilder.Entity<Coupon>().Property(c => c.UpdatedAt).IsConcurrencyToken();
        modelBuilder.Entity<Incentive>().Property(i => i.BudgetUsed).IsConcurrencyToken();

        // The decimal(18,2) default rounds coordinates to ~1.1 km.
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            if (property.ClrType != typeof(decimal) && property.ClrType != typeof(decimal?)) continue;
            var name = property.Name;
            if (name.EndsWith("Lat") || name.EndsWith("Lng") ||
                name.EndsWith("Latitude") || name.EndsWith("Longitude"))
            {
                property.SetPrecision(9);
                property.SetScale(6);
            }
        }

        base.OnModelCreating(modelBuilder);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<Domain.Common.BaseEntity>())
        {
            if (entry.State == EntityState.Modified)
                entry.Entity.UpdatedAt = DateTime.UtcNow;
        }
        await LinkVehiclesToProfilesAsync(cancellationToken);
        return await base.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Vehicles are stored under the driver's user id, while
    /// <see cref="DriverProfile.Vehicles"/> follows its own key. Without this
    /// link the rider never sees the car or its plate.
    /// </summary>
    private async Task LinkVehiclesToProfilesAsync(CancellationToken ct)
    {
        var unlinked = ChangeTracker.Entries<Vehicle>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified &&
                        e.Property<string?>("DriverProfileId").CurrentValue is null)
            .ToList();
        foreach (var entry in unlinked)
        {
            var owner = entry.Entity.DriverId;
            var profileId = await DriverProfiles
                .Where(d => d.UserId == owner || d.Id == owner)
                .Select(d => d.Id)
                .FirstOrDefaultAsync(ct);
            if (profileId is not null)
                entry.Property<string?>("DriverProfileId").CurrentValue = profileId;
        }
    }
}
