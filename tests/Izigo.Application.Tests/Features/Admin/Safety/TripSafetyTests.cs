using FluentAssertions;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Drivers.Queries;
using Izigo.Application.Features.Admin.Riders.Queries;
using Izigo.Application.Features.Admin.Safety.Commands;
using Izigo.Application.Features.Admin.Safety.Queries;
using Izigo.Application.Features.Admin.Trips.Queries;
using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Safety.Dtos;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Tests.Features.Sharing;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin.Safety;

/// What staff see about a followed trip, and what must never reach them.
public class TripSafetyTests
{
    private static Task<TripSafetyDto?> Look(SharingWorld w, string? id = null) =>
        new GetTripSafetyHandler(w.Db, w.Safety).Handle(new(id ?? w.Trip.Id), default);

    private static Task<SafetyCommandResult> Stop(SharingWorld w, string? shareId = null) =>
        new StopTripSharingHandler(w.Db, FakeServices.Audit(), FakeServices.Push())
            .Handle(new(w.Trip.Id, shareId, "Rider asked by phone", "stf_1", "Ada"), default);

    private static Task<SosIncidentDetailDto?> Alert(SharingWorld w, string id) =>
        new GetSosIncidentDetailHandler(w.Db, FakeServices.Options<OpsSettings>(), w.Safety).Handle(new(id), default);

    private static Task<SosDto> Sos(SharingWorld w, string? tripId) =>
        new TriggerSosHandler(w.Db, w.Realtime.Object, w.Sms(), NullLogger<TriggerSosHandler>.Instance)
            .Handle(new(w.Rider.Id, new("other", "rider", 9.5, -13.7, tripId, null)), default);

    private static async Task<CoRideBooking> Seat(SharingWorld w)
    {
        var listing = new CoRideListing { DriverId = w.Driver.Id, FromLabel = "Kaloum", ToLabel = "Kindia", DepartureAt = DateTime.UtcNow.AddMinutes(-10), SeatsTotal = 3 };
        var seat = new CoRideBooking { ListingId = listing.Id, Listing = listing, RiderId = w.Rider.Id, Status = CoRideBookingStatus.InRide, BoardedAt = DateTime.UtcNow.AddMinutes(-5) };
        w.Db.AddRange(listing, seat);
        await w.Db.SaveChangesAsync();
        return seat;
    }

    [Fact]
    public async Task Followers_ShowWhoOpened_ButNeverTheLinkOrAFullNumber()
    {
        using var w = new SharingWorld();
        var shares = await w.Share(w.Sister.Id, w.Mother.Id);
        await w.View(shares[0]);

        var dto = (await Look(w))!;

        (dto.CanFollow, dto.Opened).Should().Be((2, 1));
        var fatou = dto.Followers.Single(f => f.FirstName == "Fatou");
        fatou.Texted.Should().BeTrue();
        fatou.FirstOpenedAt.Should().NotBeNull();
        var json = System.Text.Json.JsonSerializer.Serialize(dto);
        foreach (var secret in w.Db.TripShares.Select(s => s.Token).ToList().Append(w.Sister.Phone).Append("Bah"))
            json.Should().NotContain(secret);
    }

    [Fact]
    public async Task Stopping_ClosesTheFamilyPage_SaysWho_AndTellsTheRider()
    {
        using var w = new SharingWorld();
        var shares = await w.Share(w.Sister.Id, w.Mother.Id);

        (await Stop(w, shares[0].Id)).Success.Should().BeTrue();
        await w.Invoking(x => x.View(shares[0])).Should().ThrowAsync<KeyNotFoundException>();
        await w.View(shares[1]);

        (await Stop(w)).Success.Should().BeTrue();
        (await Stop(w)).ErrorCode.Should().Be("NOTHING_SHARED");
        (await Look(w))!.Followers.Should().OnlyContain(f => f.Status == "stopped_by_team");
        w.Db.Notifications.Should().Contain(n => n.UserId == w.Rider.Id && n.Type == "share.stopped");
    }

    [Fact]
    public async Task Status_TellsTheRidersOwnStopFromAFinishedTrip()
    {
        using var w = new SharingWorld();
        var shares = await w.Share(w.Sister.Id, w.Mother.Id);
        await new StopSharingHandler(w.Db).Handle(new(w.Rider.Id, w.Trip.Id, shares[0].Id), default);
        w.Trip.JobState = JobState.Completed;
        w.Trip.CompletedAt = DateTime.UtcNow.AddHours(-2);
        await w.Db.SaveChangesAsync();

        (await Look(w))!.Followers.Select(f => f.Status).Should().BeEquivalentTo("stopped_by_rider", "closed");

        // An SOS keeps the family's page up after the trip, and staff must see that.
        await Sos(w, w.Trip.Id);
        (await Look(w))!.CanFollow.Should().Be(1);
    }

    [Fact]
    public async Task AnAlertFromASharedRide_KnowsItsSeatDriverAndPath()
    {
        using var w = new SharingWorld();
        var seat = await Seat(w);
        w.Drive((1, 9.6, -13.6));
        var sos = await Sos(w, null);

        var saved = w.Db.SosIncidents.Single();
        (saved.SubjectType, saved.SubjectId).Should().Be(("co_ride", seat.Id));
        var dto = (await Alert(w, sos.SosId))!;
        dto.Driver!.Phone.Should().Be(w.Driver.Phone);
        dto.LocationTrail.Should().ContainSingle();
        (dto.OpenType, dto.OpenId).Should().Be(("co_ride", seat.ListingId));
        (await Look(w, seat.Id))!.SubjectType.Should().Be("co_ride");
    }

    [Fact]
    public async Task AnAlert_PutsThePassengerFirst_AndKeepsWhoBooked()
    {
        using var w = new SharingWorld();
        (w.Trip.ForSomeoneElseName, w.Trip.ForSomeoneElsePhone) = ("Mariama Bah", "+224625555555");
        await w.Db.SaveChangesAsync();
        await w.Share(w.Sister.Id);
        var sos = await Sos(w, w.Trip.Id);

        var dto = (await Alert(w, sos.SosId))!;
        dto.Rider!.Phone.Should().Be("+224625555555");
        dto.BookedBy!.Phone.Should().Be(w.Rider.Phone);
        dto.Following.Should().Be(1);

        var trip = (await new GetAdminTripDetailHandler(w.Db).Handle(new(w.Trip.Id), default))!;
        trip.BookedFor!.Name.Should().Be("Mariama Bah");
        trip.BookedFor.PhoneMasked.Should().NotContain("625555555");
    }

    [Fact]
    public async Task UnansweredChecks_ReachTheAlert_TheDriverPage_AndTheNumbers()
    {
        using var w = new SharingWorld();
        w.Drive((9.5, 9.60, -13.65), (4, 9.6, -13.65), (0.2, 9.60, -13.65));
        await w.Watch();
        (await Look(w))!.Checks.Single().Answer.Should().Be("waiting");
        await w.Watch(DateTime.UtcNow.AddMinutes(4));
        (await Look(w))!.Checks.Single().Answer.Should().Be("none");

        var dto = (await Alert(w, w.Db.SosIncidents.Single().Id))!;
        dto.Check!.Reason.Should().Be("stopped");
        dto.Incident.SubjectType.Should().Be("trip");

        var driver = (await new GetAdminDriverDetailHandler(w.Db).Handle(new(w.Profile.Id), default))!;
        driver.TripChecks.Should().Be(new DriverChecksDto(90, 1, 1, 0, 1));

        await w.Share(w.Sister.Id, w.Mother.Id);
        var n = await new GetSharingNumbersHandler(w.Db).Handle(new("ci", 7), default);
        (n.TripsShared, n.Links, n.LinksOpened, n.ChecksAsked, n.SentToTeam).Should().Be((1, 2, 0, 1, 1));
        (await new GetSharingNumbersHandler(w.Db).Handle(new("ng", 7), default)).Links.Should().Be(0);
    }

    [Fact]
    public async Task ARidersPage_ShowsTheirChoices_WithoutTheirContacts()
    {
        using var w = new SharingWorld();
        await w.Settings(auto: "night", check: false);
        var dto = (await new GetAdminRiderDetailHandler(w.Db).Handle(new(w.Rider.Id), default))!;
        dto.Safety.Should().Be(new RiderSafetyDto(2, "night", true, false));
    }
}
