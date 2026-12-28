using System.Text.Json;
using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Config.Commands;
using Izigo.Application.Features.Admin.Config.Queries;
using Izigo.Application.Features.Admin.Growth.Commands;
using Izigo.Application.Features.Admin.Zones.Commands;
using Izigo.Application.Features.Config.Queries;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Application.Features.Support.Queries;
using Izigo.Application.Tests.Features.Sharing;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Izigo.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin.Config;

/// <summary>What the team can change without a developer, and that the apps really follow it.</summary>
public class TeamSettingsTests
{
    private static ApplicationDbContext Db()
    {
        var db = DbContextFactory.Create();
        db.PlatformConfigs.Add(new PlatformConfig { Market = "ci" });
        db.SaveChanges();
        return db;
    }

    // ── Contact numbers ───────────────────────────────────────────────────────

    [Fact]
    public async Task Saved_numbers_reach_both_apps()
    {
        using var db = Db();
        await new UpdateContactNumbersHandler(db, FakeServices.Audit())
            .Handle(new("+224 620 00 00 01", "622-00-00-02", "ci", "stf", "Ada"), default);

        var config = await new GetConfigHandler(db).Handle(new("ci", "rider"), default);
        (config.SosPhone, config.SupportPhone).Should().Be(("+224620000001", "+224622000002"));
        var channels = await new GetChannelsHandler(db, FakeServices.AppSettings()).Handle(new("ci"), default);
        (channels.SosNumber, channels.CallNumber).Should().Be(("+224620000001", "+224622000002"));
    }

    [Fact]
    public async Task Without_an_SOS_number_the_police_line_is_used()
    {
        using var db = Db();
        (await new GetChannelsHandler(db, FakeServices.AppSettings()).Handle(new("ci"), default)).SosNumber.Should().Be("117");
        (await new GetChannelsHandler(db, FakeServices.AppSettings()).Handle(new("ng"), default)).SosNumber.Should().Be("112");
    }

    [Theory]
    [InlineData("117", "117")]
    [InlineData("00224620000001", "+224620000001")]
    [InlineData("  ", "")]
    public void Numbers_are_tidied(string typed, string kept) =>
        UpdateContactNumbersHandler.Clean(typed, "ci", "SOS").Should().Be(kept);

    [Theory]
    [InlineData("12")]
    [InlineData("call us")]
    [InlineData("+22462")]
    [InlineData("tel:117")]
    public void A_number_nobody_can_call_is_refused(string typed) =>
        ((Action)(() => UpdateContactNumbersHandler.Clean(typed, "ci", "SOS"))).Should().Throw<ArgumentException>();

    // ── Limits ────────────────────────────────────────────────────────────────

    private static async Task Save(SharingWorld w, Action<SafetySettings> change)
    {
        if (!w.Db.PlatformConfigs.Any()) { w.Db.PlatformConfigs.Add(new PlatformConfig { Market = "ci" }); w.Db.SaveChanges(); }
        var rules = new SafetySettings();
        change(rules);
        await new UpdateSafetyRulesHandler(w.Db, FakeServices.Audit(), w.Safety).Handle(new(rules, "ci", "stf", "Ada"), default);
    }

    /// <summary>Six minutes in the same place, far from the start and the end.</summary>
    private static void Stand(SharingWorld w) =>
        w.Drive((10, 9.58, -13.66), (8, 9.58, -13.66), (6, 9.58, -13.66), (4, 9.58, -13.66), (2, 9.58, -13.66), (0.2, 9.58, -13.66));

    [Fact]
    public async Task A_saved_limit_changes_when_a_car_counts_as_stopped()
    {
        using var w = new SharingWorld();
        await Save(w, r => r.StoppedMinutes = 12);
        Stand(w);
        await w.Watch();
        w.Db.TripSafetyChecks.Should().BeEmpty();

        await Save(w, r => { r.StoppedMinutes = 5; r.AnswerWithinMinutes = 7; });
        var now = DateTime.UtcNow;
        await w.Watch(now);
        w.Db.TripSafetyChecks.Should().ContainSingle().Which.AnswerBy.Should().Be(now.AddMinutes(7));
    }

    [Fact]
    public async Task Turned_off_nobody_is_asked_but_open_questions_still_reach_the_team()
    {
        using var w = new SharingWorld();
        await Save(w, r => r.TripChecksOn = false);
        Stand(w);
        await w.Watch();
        w.Db.TripSafetyChecks.Should().BeEmpty();

        w.Db.TripSafetyChecks.Add(new TripSafetyCheck
        {
            OwnerId = w.Rider.Id, SubjectType = ShareSubject.TripType, SubjectId = w.Trip.Id,
            Reason = "stopped", AnswerBy = DateTime.UtcNow.AddMinutes(-1),
        });
        w.Db.SaveChanges();
        await w.Watch();
        w.Db.SosIncidents.Should().ContainSingle();
    }

    [Fact]
    public async Task Links_close_when_the_saved_limit_says_so()
    {
        using var w = new SharingWorld();
        var link = (await w.Share(w.Sister.Id)).First(s => s.Kind == "contact");
        w.Trip.JobState = JobState.Completed;
        w.Trip.CompletedAt = DateTime.UtcNow.AddMinutes(-20);
        w.Db.SaveChanges();
        (await w.View(link)).ClosesAt.Should().Be(w.Trip.CompletedAt.Value.AddMinutes(30));

        await Save(w, r => r.ShareClosesAfterMinutes = 10);
        await w.Invoking(x => x.View(link)).Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task The_rider_app_is_told_the_real_night_hours()
    {
        using var w = new SharingWorld();
        await Save(w, r => { r.NightStartsAtHour = 21; r.NightEndsAtHour = 5; });
        var s = await w.Settings();
        (s.NightFrom, s.NightTo, s.TripChecksOn).Should().Be((21, 5, true));
    }

    [Fact]
    public async Task Senseless_limits_are_refused_and_a_broken_row_is_ignored()
    {
        using var w = new SharingWorld();
        await w.Invoking(x => Save(x, r => r.AnswerWithinMinutes = 0)).Should().ThrowAsync<ArgumentException>();
        await w.Invoking(x => Save(x, r => r.NightEndsAtHour = 22)).Should().ThrowAsync<ArgumentException>();
        SafetyRules.Problem(new SafetySettings()).Should().BeNull();

        var own = new SafetySettings { StoppedMinutes = 9 };
        SafetyRules.Read("{ not json", own).Should().BeSameAs(own);
        SafetyRules.Read("""{"AnswerWithinMinutes":0}""", own).Should().BeSameAs(own);
    }

    // ── Versions ──────────────────────────────────────────────────────────────

    private static Task<ZoneCommandResult> Versions(ApplicationDbContext db, string app, string min, string latest, string? store = "https://play.google.com/x") =>
        new UpdateVersionConfigHandler(db, FakeServices.Audit())
            .Handle(new("android", latest, min, "none", store, "ci", "stf", "Ada", app), default);

    [Fact]
    public async Task Forcing_a_driver_update_leaves_riders_alone()
    {
        using var db = Db();
        (await Versions(db, "driver", "1.2.0", "1.2.0")).Success.Should().BeTrue();
        var check = new GetVersionCheckHandler(db);

        var driver = await check.Handle(new("android", "1.0.0", "ci", "driver"), default);
        (driver.Action, driver.StoreUrl).Should().Be(("force_update", "https://play.google.com/x"));
        (await check.Handle(new("android", "1.0.0", "ci", "rider"), default)).Action.Should().Be("none");
        (await check.Handle(new("ios", "1.0.0", "ci", "driver"), default)).Action.Should().Be("none");
    }

    [Theory]
    [InlineData("1.3.0", "1.2.0", "https://x.app", "MINIMUM_ABOVE_LATEST")]
    [InlineData("1.2.0", "1.2.0", "", "STORE_LINK_REQUIRED")]
    [InlineData("1.2.0", "1.2.0", "http://x.app", "INVALID_STORE_LINK")]
    [InlineData("new", "1.2.0", "https://x.app", "INVALID_VERSION")]
    public async Task Versions_that_would_lock_people_out_are_refused(string min, string latest, string store, string code)
    {
        using var db = Db();
        (await Versions(db, "rider", min, latest, store)).ErrorCode.Should().Be(code);
        db.PlatformConfigs.Single().MinAppVersionAndroid.Should().Be("1.0.0");
    }

    // ── Closing an app ────────────────────────────────────────────────────────

    [Fact]
    public async Task Opening_one_app_keeps_the_message_of_the_one_still_closed()
    {
        using var db = Db();
        var set = new UpdateMaintenanceHandler(db, FakeServices.Audit());
        var read = new GetConfigHandler(db);
        await set.Handle(new("maintenance", "Back at 6", "all", "Work", "ci", "stf", "Ada"), default);
        await set.Handle(new("live", null, "rider", "Done", "ci", "stf", "Ada"), default);

        (await read.Handle(new("ci", "rider"), default)).MaintenanceMode.Should().BeFalse();
        var driver = await read.Handle(new("ci", "driver"), default);
        (driver.MaintenanceMode, driver.MaintenanceMessage).Should().Be((true, "Back at 6"));

        await set.Handle(new("live", null, "driver", "Done", "ci", "stf", "Ada"), default);
        db.PlatformConfigs.Single().MaintenanceMessage.Should().BeNull();
    }

    [Fact]
    public async Task Settings_page_gets_everything_in_one_answer()
    {
        using var db = Db();
        var answer = await new GetAdminConfigHandler(db, FakeServices.DispatchSettings(), FakeServices.Options<SafetySettings>()).Handle(new("ci"), default);
        var json = JsonSerializer.Serialize(answer);
        json.Should().Contain("\"police\":\"117\"").And.Contain("driver_versions").And.Contain("\"TripChecksOn\":true").And.Contain("maintenance");
    }

    [Fact]
    public async Task Another_countrys_switches_are_not_listed()
    {
        using var db = Db();
        db.FeatureFlags.AddRange(
            new FeatureFlag { Key = "tipping", Market = "ci", Enabled = true, Scope = "global", Description = "Tips here" },
            new FeatureFlag { Key = "tipping", Market = "ng", Enabled = false, Scope = "global", Description = "Tips there" });
        db.SaveChanges();
        var answer = await new GetAdminConfigHandler(db, FakeServices.DispatchSettings(), FakeServices.Options<SafetySettings>()).Handle(new("ci"), default);
        JsonSerializer.Serialize(answer).Should().Contain("Tips here").And.NotContain("Tips there");
    }

    // ── Texting ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Texts_are_counted_without_keeping_who_or_what()
    {
        var name = Guid.NewGuid().ToString();
        using var db = DbContextFactory.Create(name);
        using var services = new ServiceCollection().AddScoped(_ => DbContextFactory.Create(name)).BuildServiceProvider();
        var ready = true;
        var provider = new Mock<ISmsService>();
        provider.SetupGet(s => s.NotSetUp).Returns(() => !ready);
        provider.SetupGet(s => s.Provider).Returns("MTN ProSMS");
        provider.Setup(s => s.SendAsync("bad", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("No credit for +224620000001 {\"sms\":\"Code 123456\"}"));
        var sms = new CountedSmsService(provider.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CountedSmsService>.Instance);

        await sms.SendAsync("ok", "Hello");
        await sms.Invoking(s => s.SendAsync("bad", "Hello")).Should().ThrowAsync<HttpRequestException>();
        var dto = await new GetTextingHandler(db, sms).Handle(new(), default);
        (dto.Ready, dto.Provider, dto.Sent, dto.Failed, dto.LastError).Should().Be((true, "MTN ProSMS", 1, 1, "No credit for …"));

        ready = false;
        await sms.SendAsync("ok", "Dropped");
        dto = await new GetTextingHandler(db, sms).Handle(new(), default);
        (dto.Ready, dto.Provider, dto.Sent).Should().Be((false, null, 1));
    }

    // ── Messages to everyone ──────────────────────────────────────────────────

    [Fact]
    public async Task A_message_inside_the_app_arrives_and_a_text_to_everyone_is_refused()
    {
        using var db = Db();
        db.Users.Add(new User { FirstName = "A", Phone = "+224620000001", Role = UserRole.Rider });
        db.SaveChanges();
        var send = new CreateBroadcastHandler(db, FakeServices.Audit(), FakeServices.Push(), new Mock<IJobDispatcher>().Object);
        CreateBroadcastCommand Message(string channel) => new("all_riders", channel, "Hi", "Text", null, null, "ci", "stf", "Ada");

        (await send.Handle(Message("push_sms"), default)).ErrorCode.Should().Be("SMS_NOT_AVAILABLE");
        db.Notifications.Should().BeEmpty();
        (await send.Handle(Message("in_app"), default)).Success.Should().BeTrue();
        db.Notifications.Should().ContainSingle();
        db.Broadcasts.Single().SentAt.Should().NotBeNull();
    }
}
