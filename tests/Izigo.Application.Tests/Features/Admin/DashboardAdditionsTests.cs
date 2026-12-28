using System.Text;
using System.Text.Json;
using FluentAssertions;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Security;
using Izigo.Application.Features.Admin.AuditLog.Queries;
using Izigo.Application.Features.Admin.Auth;
using Izigo.Application.Features.Admin.Auth.Commands;
using Izigo.Application.Features.Admin.Auth.Queries;
using Izigo.Application.Features.Admin.Drivers.Commands;
using Izigo.Application.Features.Admin.Drivers.Queries;
using Izigo.Application.Features.Admin.Finance.Commands;
using Izigo.Application.Features.Admin.Finance.Queries;
using Izigo.Application.Features.Admin.Growth.Commands;
using Izigo.Application.Features.Admin.Growth.Queries;
using Izigo.Application.Features.Admin.Kyc.Commands;
using Izigo.Application.Features.Admin.Kyc.Queries;
using Izigo.Application.Features.Admin.Metrics.Queries;
using Izigo.Application.Features.Admin.Moderation.Queries;
using Izigo.Application.Features.Admin.Ops.Commands;
using Izigo.Application.Features.Admin.Ops.Queries;
using Izigo.Application.Features.Admin.Riders.Commands;
using Izigo.Application.Features.Admin.Riders.Queries;
using Izigo.Application.Features.Admin.StaffManagement.Commands;
using Izigo.Application.Features.Admin.StaffManagement.Queries;
using Izigo.Application.Features.Admin.Trips.Commands;
using Izigo.Application.Features.Admin.Trips.Queries;
using Izigo.Application.Features.Quotes.Helpers;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Jobs.Processors;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin;

/// What the dashboard gained in part 4: bonuses, friend rewards, papers, roles, two-step sign-in, files.
public class DashboardAdditionsTests
{
    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o, o.GetType(),
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

    private static User Person(string first, string last, string phone, UserRole role = UserRole.Rider) =>
        new() { FirstName = first, LastName = last, Phone = phone, Role = role, PhoneVerified = true };

    private static async Task<(User User, DriverProfile Profile)> DriverAsync(ApplicationDbContext db, KycStatus kyc = KycStatus.Approved)
    {
        var user = Person("Mamadou", "Camara", "+224620000001", UserRole.Driver);
        var profile = new DriverProfile { UserId = user.Id, User = user, KycStatus = kyc, IsOnline = true, LastLat = 9.51m, LastLng = -13.71m };
        db.AddRange(user, profile);
        await db.SaveChangesAsync();
        return (user, profile);
    }

    private static Zone Kaloum(ApplicationDbContext db)
    {
        var z = new Zone { Name = "Kaloum", Market = "ci", CenterLat = 9.51m, CenterLng = -13.71m, Status = "live" };
        db.Zones.Add(z);
        return z;
    }

    // ── Bonuses and friend rewards ───────────────────────────────────────────

    [Fact]
    public async Task Bonus_says_what_it_asks_and_how_many_were_paid_and_can_be_stopped()
    {
        using var db = DbContextFactory.Create();
        (await new CreateIncentiveHandler(db, FakeServices.Audit()).Handle(new("Weekend", "driver", new { trips = 20 }, 50_000, "GNF",
            500_000, null, DateTime.UtcNow.AddDays(3), "ci", "s", "S"), default)).Success.Should().BeTrue();
        var bonus = db.Incentives.Single();
        bonus.BudgetUsed = 100_000;
        await db.SaveChangesAsync();

        async Task<JsonElement> Row() => Json(await new GetAdminIncentivesHandler(db).Handle(new("ci", null, 1, 25), default)).GetProperty("data")[0];
        var row = await Row();
        row.GetProperty("trips").GetInt32().Should().Be(20);
        row.GetProperty("drivers_paid").GetInt32().Should().Be(2);
        row.GetProperty("status").GetString().Should().Be("active");

        var stop = new StopIncentiveHandler(db, FakeServices.Audit());
        (await stop.Handle(new(bonus.Id, "ng", "s", "S"), default)).ErrorCode.Should().Be("INCENTIVE_NOT_FOUND");
        (await stop.Handle(new(bonus.Id, "ci", "s", "S"), default)).Success.Should().BeTrue();
        (await stop.Handle(new(bonus.Id, "ci", "s", "S"), default)).ErrorCode.Should().Be("ALREADY_STOPPED");
        (await Row()).GetProperty("status").GetString().Should().Be("stopped");
    }

    [Theory]
    [InlineData(-1, null, "END_IN_PAST")]
    [InlineData(5, 10_000L, "BUDGET_BELOW_REWARD")]
    public async Task Bonus_nobody_could_earn_is_refused(int endsInDays, long? budget, string code)
    {
        using var db = DbContextFactory.Create();
        (await new CreateIncentiveHandler(db, FakeServices.Audit()).Handle(new("X", "driver", new { trips = 5 }, 50_000, "GNF",
            budget, null, DateTime.UtcNow.AddDays(endsInDays), "ci", "s", "S"), default)).ErrorCode.Should().Be(code);
    }

    [Fact]
    public async Task Friend_rewards_show_the_rules_of_this_market_and_who_invited()
    {
        using var db = DbContextFactory.Create();
        var inviter = Person("Aissatou", "Bah", "+224620000002");
        var friend = Person("Ibrahima", "Sow", "+224620000003");
        friend.ReferredByUserId = inviter.Id;
        db.AddRange(inviter, friend,
            new PlatformConfig { Market = "ng", ReferralEnabled = true, ReferralConfigJson = """{"reward_referrer":1}""" },
            new PlatformConfig { Market = "ci", ReferralEnabled = true });
        await db.SaveChangesAsync();
        var save = new UpdateReferralConfigHandler(db, FakeServices.Audit());
        (await save.Handle(new(-5, 0, 1, null, "ci", "s", "S"), default)).ErrorCode.Should().Be("INVALID_REWARD");
        (await save.Handle(new(5, 0, 0, null, "ci", "s", "S"), default)).ErrorCode.Should().Be("INVALID_TRIPS");
        (await save.Handle(new(2_000, 5_000, 3, 100_000, "ci", "s", "S"), default)).Success.Should().BeTrue();

        var data = Json(await new GetAdminReferralsHandler(db, FakeServices.AppSettings()).Handle(new("ci", 1, 25), default)).GetProperty("data");
        data.GetProperty("rules").GetProperty("reward_referrer").GetInt64().Should().Be(2_000);
        data.GetProperty("rules").GetProperty("qualification_trips").GetInt32().Should().Be(3);
        // Without a limit the saved rewards still count, not the built-in ones.
        await save.Handle(new(900, 700, 2, null, "ci", "s", "S"), default);
        (await Izigo.Application.Features.Promotions.Helpers.ReferralRules.ReadAsync(db, FakeServices.AppSettings().Value, default, "ci"))
            .Should().Be(new Izigo.Application.Features.Promotions.Helpers.ReferralRules(true, 900, 700, 2, null));
        data.GetProperty("referrals")[0].GetProperty("referrer_name").GetString().Should().Be("Aissatou Bah");
    }

    // ── Trips and live operations ────────────────────────────────────────────

    [Fact]
    public async Task Only_a_finished_trip_can_be_reopened()
    {
        using var db = DbContextFactory.Create();
        var live = new Trip { Code = "ZR-1", RiderId = "u", Market = "ci", JobState = JobState.PickedUp };
        var done = new Trip { Code = "ZR-2", RiderId = "u", Market = "ci", JobState = JobState.Completed };
        db.AddRange(live, done);
        await db.SaveChangesAsync();
        var reopen = new ReopenTripHandler(db, FakeServices.Audit());
        (await reopen.Handle(new(live.Id, "s", "S", "ci"), default)).ErrorCode.Should().Be("TRIP_NOT_FINISHED");
        (await reopen.Handle(new(done.Id, "s", "S", "ci"), default)).Success.Should().BeTrue();
        db.SupportTickets.Should().ContainSingle(t => t.TripId == done.Id);
    }

    [Theory]
    [InlineData("camara")]
    [InlineData("Mamadou Camara")]
    [InlineData("620 000 001")]
    [InlineData("RC-77")]
    [InlineData("Madina")]
    [InlineData("ZR-9")]
    [InlineData("its id")]
    public async Task A_trip_is_found_by_person_phone_plate_place_or_code(string q)
    {
        using var db = DbContextFactory.Create();
        var (user, _) = await DriverAsync(db);
        user.LastName = q == "camara" ? "camara" : "Camara"; // the real database ignores case, this one does not
        db.AddRange(new Vehicle { DriverId = user.Id, Plate = "RC-77", IsActive = true },
            new Trip { Code = "ZR-9", RiderId = "u", DriverId = user.Id, Market = "ci", PickupLabel = "Madina market", DropoffLabel = "Kaloum", JobState = JobState.Completed },
            new Trip { Code = "ZR-8", RiderId = "u2", Market = "ci", PickupLabel = "A", DropoffLabel = "B", JobState = JobState.Completed });
        await db.SaveChangesAsync();
        if (q == "its id") q = db.Trips.Single(t => t.Code == "ZR-9").Id;
        var data = Json(await new GetAdminTripsHandler(db).Handle(new("ci", null, null, null, null, null, null, null, null, null, null, q, 1, 25), default)).GetProperty("data");
        data.GetArrayLength().Should().Be(1);
        data[0].GetProperty("code").GetString().Should().Be("ZR-9");
    }

    [Fact]
    public async Task Demand_counts_each_waiting_rider_in_the_nearest_zone()
    {
        using var db = DbContextFactory.Create();
        Kaloum(db);
        db.Zones.Add(new Zone { Name = "Coyah", Market = "ci", CenterLat = 9.70m, CenterLng = -13.38m });
        db.AddRange(new Trip { Code = "a", RiderId = "u", Market = "ci", JobState = JobState.Broadcasting, PickupLat = 9.512m, PickupLng = -13.70m },
            new Trip { Code = "b", RiderId = "u", Market = "ci", JobState = JobState.Broadcasting, PickupLat = 9.512m, PickupLng = -13.70m, ScheduledAt = DateTime.UtcNow.AddHours(5) });
        await db.SaveChangesAsync();
        var zones = Json(await new GetDemandHandler(db).Handle(new("ci"), default)).GetProperty("data").EnumerateArray()
            .ToDictionary(z => z.GetProperty("zone_name").GetString()!, z => z.GetProperty("unmatched_count").GetInt32());
        zones.Should().BeEquivalentTo(new Dictionary<string, int> { ["Kaloum"] = 1, ["Coyah"] = 0 });
    }

    [Fact]
    public async Task Tracking_finds_the_driver_by_user_id_and_heads_for_the_destination_once_on_board()
    {
        using var db = DbContextFactory.Create();
        var (user, _) = await DriverAsync(db);
        var trip = new Trip { Code = "a", RiderId = "u", DriverId = user.Id, Market = "ci", JobState = JobState.EnRouteToDropoff,
            PickupLat = 9.80m, PickupLng = -13.40m, DropoffLat = 9.5101m, DropoffLng = -13.7101m };
        db.Add(trip);
        await db.SaveChangesAsync();
        var data = Json((await new GetJobTrackHandler(db, FakeServices.OpsSettings()).Handle(new(trip.Id), default))!).GetProperty("data");
        data.GetProperty("driver_lat").GetDecimal().Should().Be(9.51m);
        data.GetProperty("eta_minutes").GetInt32().Should().BeLessThan(3);
    }

    [Fact]
    public async Task Zone_message_is_recorded_and_says_how_many_drivers_are_there()
    {
        using var db = DbContextFactory.Create();
        var (user, _) = await DriverAsync(db);
        var zone = Kaloum(db);
        db.UserDevices.Add(new UserDevice { UserId = user.Id, DeviceId = "d", FcmToken = "t" });
        await db.SaveChangesAsync();
        var send = new BroadcastZoneHandler(db, new Izigo.Infrastructure.Services.AuditService(db), FakeServices.Push(), FakeServices.Realtime());
        (await send.Handle(new(zone.Id, "Hi", null, "s", "S", "ng"), default)).ErrorCode.Should().Be("ZONE_NOT_FOUND");
        var result = await send.Handle(new(zone.Id, "Many riders here", null, "s", "S", "ci"), default);
        Json(result.Data!).GetProperty("reached").GetInt32().Should().Be(1);
        db.ChangeTracker.Clear();
        db.AuditLogs.Should().ContainSingle(a => a.Action == AuditAction.BroadcastSend);
    }

    [Fact]
    public async Task A_price_staff_set_for_a_zone_reaches_the_quote_until_it_runs_out()
    {
        using var db = DbContextFactory.Create();
        var zone = Kaloum(db);
        await db.SaveChangesAsync();
        async Task<decimal> Price(double lat = 9.512) => (await SurgePricing.ForPickupAsync(db, "ci", lat, -13.70, 5, default)).Multiplier;
        (await Price()).Should().Be(1.0m);
        var set = new UpdateSurgeHandler(db, FakeServices.Audit());
        (await set.Handle(new(zone.Id, 1.55m, null, "r", "s", "S", "ci"), default)).ErrorCode.Should().Be("SECOND_APPROVER_REQUIRED");
        (await set.Handle(new(zone.Id, 1.3m, DateTime.UtcNow.AddDays(9), "r", "s", "S", "ci"), default)).ErrorCode.Should().Be("INVALID_EXPIRY");
        (await set.Handle(new(zone.Id, 1.3m, null, "r", "s", "S", "ci"), default)).Success.Should().BeTrue();
        (await Price()).Should().Be(1.3m);
        (await Price(lat: 10.5)).Should().Be(1.0m, "that pickup is far from the zone");
        db.SurgeZones.Single().ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        (await Price()).Should().Be(1.0m);
    }

    // ── People ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_flag_can_be_taken_off_and_the_log_names_the_person()
    {
        using var db = DbContextFactory.Create();
        var rider = Person("Fatou", "Diallo", "+224620000009");
        db.Users.Add(rider);
        await db.SaveChangesAsync();
        var audit = new Izigo.Infrastructure.Services.AuditService(db);
        await new FlagRiderHandler(db, audit).Handle(new(rider.Id, "Fake payments", "high", "s", "Ada"), default);
        (await new UnflagRiderHandler(db, audit).Handle(new(rider.Id, "Settled", "s", "Ada"), default)).Success.Should().BeTrue();
        (await new UnflagRiderHandler(db, audit).Handle(new(rider.Id, null, "s", "Ada"), default)).ErrorCode.Should().Be("NOT_FLAGGED");
        db.Users.Single().FlagReason.Should().BeNull();
        var log = Json(await new GetModerationLogHandler(db).Handle(new(null, null, null, null, null, 1, 25), default)).GetProperty("data");
        log.GetArrayLength().Should().Be(2);
        log[0].GetProperty("target").GetProperty("name").GetString().Should().Be("Fatou Diallo");
    }

    [Fact]
    public async Task Driver_services_need_at_least_one_and_are_not_logged_as_a_suspension()
    {
        using var db = DbContextFactory.Create();
        var (_, driver) = await DriverAsync(db);
        var set = new UpdateDriverVerticalsHandler(db, new Izigo.Infrastructure.Services.AuditService(db));
        (await set.Handle(new(driver.Id, [], "s", "S"), default)).ErrorCode.Should().Be("VERTICAL_REQUIRED");
        (await set.Handle(new(driver.Id, ["7"], "s", "S"), default)).ErrorCode.Should().Be("INVALID_VERTICAL");
        (await set.Handle(new(driver.Id, ["ride", "co_ride"], "s", "S"), default)).Success.Should().BeTrue();
        db.DriverProfiles.Single().VerticalsAllowed.Should().Equal(Vertical.Ride, Vertical.CoRide);
        db.AuditLogs.Single().Action.Should().Be(AuditAction.DriverEdit);
    }

    // ── Papers ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Approving_a_step_approves_its_papers_so_they_can_be_seen_running_out()
    {
        using var db = DbContextFactory.Create();
        var (user, driver) = await DriverAsync(db, KycStatus.InReview);
        db.AddRange(new DriverOnboarding { DriverId = driver.Id, Driver = driver, SubmittedAt = DateTime.UtcNow },
            new DriverDocument { DriverId = user.Id, Type = DocumentType.Insurance, ExpiresAt = DateTime.UtcNow.AddDays(9) },
            new DriverDocument { DriverId = user.Id, Type = DocumentType.DriversLicense, ExpiresAt = DateTime.UtcNow.AddDays(9) });
        await db.SaveChangesAsync();
        await new ApproveKycStepHandler(db, FakeServices.Audit(), FakeServices.Realtime()).Handle(new(driver.Id, "insurance", "s", "S"), default);
        db.DriverDocuments.Single(d => d.Type == DocumentType.Insurance).Status.Should().Be(OnboardingStepStatus.Approved);
        db.DriverDocuments.Single(d => d.Type == DocumentType.DriversLicense).Status.Should().Be(OnboardingStepStatus.Submitted);
    }

    [Fact]
    public async Task Papers_list_shows_new_expired_and_expiring_ones_and_review_needs_a_reason_or_a_date()
    {
        using var db = DbContextFactory.Create();
        var (user, driver) = await DriverAsync(db);
        DriverDocument Doc(DocumentType type, OnboardingStepStatus status, int days) =>
            new() { DriverId = user.Id, Type = type, Status = status, ExpiresAt = DateTime.UtcNow.AddDays(days) };
        var renewal = Doc(DocumentType.Insurance, OnboardingStepStatus.Submitted, 300);
        var old = Doc(DocumentType.DriversLicense, OnboardingStepStatus.Approved, -4);
        db.AddRange(renewal, old, Doc(DocumentType.VehicleRegistration, OnboardingStepStatus.Approved, 10), Doc(DocumentType.GovernmentId, OnboardingStepStatus.Approved, 200));
        await db.SaveChangesAsync();
        var rows = Json(await new GetExpiringDocumentsHandler(db).Handle(new(30), default)).GetProperty("data").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("document_status").GetString()).Should().Equal("to_review", "expired", "expiring");
        rows[0].GetProperty("driver_id").GetString().Should().Be(driver.Id);
        rows[0].GetProperty("driver_name").GetString().Should().Be("Mamadou Camara");

        var review = new ReviewDocumentHandler(db, FakeServices.Audit(), FakeServices.Push());
        (await review.Handle(new(renewal.Id, "reject", null, null, "s", "S"), default)).ErrorCode.Should().Be("REASON_REQUIRED");
        (await review.Handle(new(old.Id, "approve", null, null, "s", "S"), default)).ErrorCode.Should().Be("EXPIRY_IN_PAST");
        (await review.Handle(new(renewal.Id, "approve", null, null, "s", "S"), default)).Success.Should().BeTrue();
        db.DriverDocuments.Single(d => d.Id == renewal.Id).Status.Should().Be(OnboardingStepStatus.Approved);
        db.Notifications.Should().ContainSingle(n => n.UserId == user.Id);
    }

    [Fact]
    public async Task Papers_of_drivers_approved_before_this_are_marked_approved_but_later_ones_are_not()
    {
        using var db = DbContextFactory.Create();
        var (user, driver) = await DriverAsync(db);
        var then = new DriverDocument { DriverId = user.Id, Type = DocumentType.Insurance };
        var later = new DriverDocument { DriverId = user.Id, Type = DocumentType.DriversLicense };
        db.AddRange(new DriverOnboarding { DriverId = driver.Id, Driver = driver, ReviewedAt = DateTime.UtcNow.AddDays(-1) }, then, later);
        await db.SaveChangesAsync();
        then.CreatedAt = DateTime.UtcNow.AddDays(-2);
        await db.SaveChangesAsync();
        await DbSeeder.MarkApprovedPapersAsync(db, NullLogger.Instance);
        db.DriverDocuments.Single(d => d.Id == then.Id).Status.Should().Be(OnboardingStepStatus.Approved);
        db.DriverDocuments.Single(d => d.Id == later.Id).Status.Should().Be(OnboardingStepStatus.Submitted);
    }

    // ── Money ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Approving_several_payouts_says_which_were_skipped()
    {
        using var db = DbContextFactory.Create();
        var a = new Payout { DriverId = "d", Market = "ci", Status = PaymentStatus.Pending };
        var b = new Payout { DriverId = "d", Market = "ci", Status = PaymentStatus.Succeeded };
        db.AddRange(a, b);
        await db.SaveChangesAsync();
        var done = await new BulkApprovePayoutsHandler(db, FakeServices.Audit()).Handle(new([a.Id, b.Id], "s", "S", "ci"), default);
        done.Approved.Should().Equal(a.Id);
        done.Skipped.Should().Equal(b.Id);
    }

    [Fact]
    public async Task A_failed_payout_is_announced_to_the_dashboard()
    {
        using var db = DbContextFactory.Create();
        var p = new Payout { DriverId = "d", Market = "ci", Status = PaymentStatus.Processing };
        db.Add(p);
        await db.SaveChangesAsync();
        var realtime = new Mock<IRealtimeService>();
        await new MarkPayoutFailedHandler(db, FakeServices.Audit(), realtime.Object).Handle(new(p.Id, "Wrong number", "s", "S", "ci"), default);
        realtime.Verify(r => r.PublishToAdminAsync("ci", "payout.failed", It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Commission_is_25_percent_until_someone_sets_it()
    {
        using var db = DbContextFactory.Create();
        (await new GetCommissionHandler(db).Handle(new("ci"), default)).CommissionRate.Should().Be(0.25m);
    }

    // ── Staff ────────────────────────────────────────────────────────────────

    private static Izigo.Domain.Entities.Staff Member(string role, string email) =>
        new() { Email = email, Name = email, RoleKey = role, Status = StaffStatus.Active };

    [Fact]
    public async Task An_edited_role_counts_at_once_and_cannot_be_used_to_gain_rights()
    {
        using var db = DbContextFactory.Create();
        var boss = Member("super_admin", "boss@x"); var admin = Member("admin", "admin@x"); var helper = Member("support", "help@x");
        db.AddRange(boss, admin, helper);
        await db.SaveChangesAsync();
        var edit = new UpdateRolePermissionsHandler(db, FakeServices.Audit());
        Task<StaffCommandResult> Set(Izigo.Domain.Entities.Staff who, string role, params string[] perms) => edit.Handle(new(role, perms, "why", who.Id, who.RoleKey, who.Name), default);

        (await Set(boss, "super_admin", "trips.view")).ErrorCode.Should().Be("ROLE_PROTECTED");
        (await Set(boss, "support", "make.coffee")).ErrorCode.Should().Be("INVALID_PERMISSION");
        (await Set(admin, "support", "trips.view", "config.write")).ErrorCode.Should().Be("CANNOT_GRANT_WHAT_YOU_LACK");
        (await Set(boss, "support", "trips.view", "trips.refund")).Success.Should().BeTrue();

        (await AdminRoles.EffectiveAsync(db, helper, default)).Should().BeEquivalentTo("trips.view", "trips.refund");
        (await new GetMeHandler(db).Handle(new(helper.Id), default))!.Permissions.Should().BeEquivalentTo("trips.view", "trips.refund");
        (await AdminRoles.EffectiveAsync(db, boss, default)).Should().BeEquivalentTo(AdminRoles.AllPermissions);
        var row = Json(await new GetRolesHandler(db).Handle(new("super_admin"), default)).GetProperty("data").EnumerateArray().Single(r => r.GetProperty("key").GetString() == "support");
        row.GetProperty("edited").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Two_step_sign_in_is_off_until_a_code_from_the_phone_works()
    {
        using var db = DbContextFactory.Create();
        var me = Member("support", "me@x");
        db.Add(me);
        await db.SaveChangesAsync();
        var confirm = new Confirm2FaHandler(db, FakeServices.Audit());
        (await confirm.Handle(new(me.Id, "123456"), default)).Should().Be("NOT_STARTED");
        (await new Enroll2FaHandler(db, FakeServices.Audit()).Handle(new(me.Id), default)).Dto.Should().NotBeNull();
        db.Staff.Single().TwoFaEnabled.Should().BeFalse();
        (await confirm.Handle(new(me.Id, "000"), default)).Should().Be("INVALID_CODE");
        var compute = typeof(Totp).GetMethod("ComputeTotp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var decode = typeof(Totp).GetMethod("FromBase32", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var code = (string)compute.Invoke(null, [decode.Invoke(null, [me.TwoFaSecret!]), DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30])!;
        (await confirm.Handle(new(me.Id, code), default)).Should().BeNull();
        db.Staff.Single().TwoFaEnabled.Should().BeTrue();
    }

    // ── Numbers and files ────────────────────────────────────────────────────

    [Fact]
    public async Task Returning_riders_are_counted_once_a_week_and_weeks_to_come_are_left_out()
    {
        using var db = DbContextFactory.Create();
        var a = Person("A", "A", "1"); var b = Person("B", "B", "2");
        db.AddRange(a, b);
        for (var i = 0; i < 3; i++)
            db.Trips.Add(new Trip { Code = $"t{i}", RiderId = a.Id, Market = "ci", JobState = JobState.Completed, CompletedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var cohort = Json(await new GetCohortsHandler(db).Handle(new("ci"), default)).GetProperty("data").GetProperty("cohorts")[0];
        cohort.GetProperty("weeks_since").GetArrayLength().Should().Be(1);
        cohort.GetProperty("weeks_since")[0].GetProperty("percent").GetDecimal().Should().Be(50);
    }

    [Fact]
    public void A_name_that_looks_like_a_formula_stays_text_in_the_file()
    {
        var csv = Encoding.UTF8.GetString(Csv.FromList(new { data = new[] { new { Name = "=HYPERLINK(\"x\")", Fare = -5, Who = new { City = "Kindia, GN" } } } },
            ("Name", "name"), ("Fare", "fare"), ("City", "who.city"), ("Gone", "who.none"))).TrimStart('\uFEFF');
        csv.Split('\n')[1].TrimEnd('\r').Should().Be("\"'=HYPERLINK(\"\"x\"\")\",-5,\"Kindia, GN\",");
    }

    [Fact]
    public async Task Every_report_has_its_own_columns()
    {
        using var db = DbContextFactory.Create();
        foreach (var key in new[] { "driver_performance", "kyc_queue", "coupon_performance", "support_desk", "reconciliation" })
            (await ReportJobProcessor.BuildReportCsvAsync(key, db, default)).Should().NotStartWith("report_key").And.Contain(",");
    }

    // ── The real database must accept every query ────────────────────────────

    [Fact]
    public async Task Queries_can_be_written_in_sql_server()
    {
        var failures = new List<string>();
        var ran = 0;
        async Task Try(string name, Func<ApplicationDbContext, Task> run)
        {
            var (db, sql) = SqlServerShape.Create();
            using (db)
            {
                try { await run(db); }
                catch (Exception e) { failures.Add($"{name}: {e.Message.Split('\n')[0]}"); }
            }
            ran += sql.Count;
            if (sql.Count == 0) failures.Add($"{name}: no query ran");
        }

        await Try("trips", db => new GetAdminTripsHandler(db).Handle(new("ci", "co_ride", "live", null, null, null, null, null, null, null, null, "Bah", 1, 25, true), default));
        await Try("trips cancelled", db => new GetAdminTripsHandler(db).Handle(new("ci", null, "cancelled", null, null, null, null, null, null, null, null, null, 1, 25), default));
        await Try("riders", db => new GetAdminRidersHandler(db).Handle(new("ci", "active", null, null, null, "Bah", 1, 25), default));
        await Try("drivers", db => new GetAdminDriversHandler(db).Handle(new("ci", "in_review", null, null, null, null, null, null, null, "RC", 1, 25), default));
        await Try("payments", db => new GetAdminPaymentsHandler(db).Handle(new("ci", "open", null, null, null, null, null, null, null, null, "Bah", 1, 25), default));
        await Try("audit", db => new GetAuditLogHandler(db).Handle(new(null, null, null, null, null, null, "x"), default));
        await Try("bonuses", db => new GetAdminIncentivesHandler(db).Handle(new("ci", "active", 1, 25), default));
        await Try("friends", db => new GetAdminReferralsHandler(db, FakeServices.AppSettings()).Handle(new("ci", 1, 25), default));
        await Try("demand", db => new GetDemandHandler(db).Handle(new("ci"), default));
        await Try("papers", db => new GetExpiringDocumentsHandler(db).Handle(new(30), default));
        await Try("moderation", db => new GetModerationLogHandler(db).Handle(new(null, null, null, null, null, 1, 25), default));
        await Try("corrections", db => new GetWalletAdjustmentsHandler(db).Handle(new(null, 1, 25), default));
        await Try("co-ride requests", db => new GetCoRideRequestsHandler(db).Handle(new(1, 25), default));
        await Try("cohorts", db => new GetCohortsHandler(db).Handle(new("ci"), default));
        await Try("roles", db => new GetRolesHandler(db).Handle(new("super_admin"), default));
        await Try("surge", db => SurgePricing.ForPickupAsync(db, "ci", 9.5, -13.7, 5, default));
        await Try("papers at start", db => DbSeeder.MarkApprovedPapersAsync(db, NullLogger.Instance));
        foreach (var key in new[] { "driver_performance", "kyc_queue", "coupon_performance", "support_desk", "reconciliation" })
            await Try(key, db => ReportJobProcessor.BuildReportCsvAsync(key, db, default));

        failures.Should().BeEmpty();
        ran.Should().BeGreaterThan(40);
    }
}
