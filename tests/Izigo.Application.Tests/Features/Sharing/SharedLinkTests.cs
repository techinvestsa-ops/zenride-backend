using System.Text.Json;
using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.CoRide.Commands;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Features.Sharing.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Sharing;

public class SharedLinkTests
{
    [Fact]
    public async Task The_family_sees_the_car_and_nothing_private()
    {
        using var w = new SharingWorld();
        var view = await w.View((await w.Share())[0]);

        view.Phase.Should().Be("on_board");
        view.TravellerName.Should().Be("Aïssata");
        view.Driver!.FirstName.Should().Be("Mamadou");
        view.Vehicle!.Plate.Should().Be("RC-1234");
        view.Position!.Lat.Should().Be(9.60);
        view.ArrivalEtaMin.Should().BeGreaterThan(0);
        view.StartPin.Should().BeNull();

        var sent = JsonSerializer.Serialize(view);
        foreach (var secret in new[] { "Secretsurname", "629999999", "620000001", "77123", "4821", w.Rider.Id, w.Driver.Id, w.Trip.Id })
            sent.Should().NotContain(secret);
    }

    [Fact]
    public async Task Links_cannot_be_guessed_and_sharing_twice_gives_the_same_one()
    {
        using var w = new SharingWorld();
        var first = (await w.Share())[0];
        (await w.Share())[0].ShareUrl.Should().Be(first.ShareUrl);
        var forSister = (await w.Share(w.Sister.Id))[0];

        SharingWorld.Token(first).Should().HaveLength(22).And.NotBe(SharingWorld.Token(forSister));
        SharingWorld.Token(first)[..6].Should().NotBe(SharingWorld.Token(forSister)[..6]);
        await w.Invoking(x => x.View("nope")).Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Stopping_one_link_closes_it_at_once_and_leaves_the_other()
    {
        using var w = new SharingWorld();
        var shares = await w.Share(w.Sister.Id, w.Mother.Id);
        await new StopSharingHandler(w.Db).Handle(new StopSharingCommand(w.Rider.Id, w.Trip.Id, shares[0].Id), default);

        await w.Invoking(x => x.View(shares[0])).Should().ThrowAsync<KeyNotFoundException>();
        (await w.View(shares[1])).Viewer.Name.Should().Be("Maman");

        await new StopSharingHandler(w.Db).Handle(new StopSharingCommand(w.Rider.Id, w.Trip.Id, null), default);
        await w.Invoking(x => x.View(shares[1])).Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Another_rider_cannot_share_see_or_stop_it()
    {
        using var w = new SharingWorld();
        await w.Share();
        var create = new CreateSharesHandler(w.Db, w.Sms(), FakeServices.Geo(), FakeServices.AppSettings(), w.Safety);
        await create.Invoking(h => h.Handle(new CreateSharesCommand("usr_other", w.Trip.Id, null), default)).Should().ThrowAsync<KeyNotFoundException>();
        await new StopSharingHandler(w.Db).Invoking(h => h.Handle(new StopSharingCommand("usr_other", w.Trip.Id, null), default)).Should().ThrowAsync<KeyNotFoundException>();
        await new GetTripSharesHandler(w.Db, FakeServices.AppSettings())
            .Invoking(h => h.Handle(new GetTripSharesQuery("usr_other", w.Trip.Id), default)).Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task After_arrival_the_car_disappears_and_then_the_link_closes()
    {
        using var w = new SharingWorld();
        var share = (await w.Share())[0];
        w.Drive((10, 9.6401, -13.5801));
        w.Trip.JobState = JobState.Completed;
        w.Trip.CompletedAt = DateTime.UtcNow.AddMinutes(-9);
        await w.Db.SaveChangesAsync();

        var view = await w.View(share);
        view.Phase.Should().Be("arrived");
        view.Position.Should().BeNull("the driver's next trips are not the family's business");
        view.ClosesAt.Should().NotBeNull();

        w.Trip.CompletedAt = DateTime.UtcNow.AddMinutes(-31);
        await w.Db.SaveChangesAsync();
        await w.Invoking(x => x.View(share)).Should().ThrowAsync<KeyNotFoundException>();
        await w.Invoking(x => x.Share()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_trip_ended_far_from_the_destination_is_not_called_arrived()
    {
        using var w = new SharingWorld();
        var share = (await w.Share())[0];
        w.Drive((3, 9.55, -13.68));
        w.Trip.JobState = JobState.Completed;
        w.Trip.CompletedAt = DateTime.UtcNow;
        await w.Db.SaveChangesAsync();
        (await w.View(share)).Phase.Should().Be("ended");
    }

    [Fact]
    public async Task An_sos_turns_the_page_red_and_keeps_it_open_even_if_the_trip_is_ended()
    {
        using var w = new SharingWorld();
        var share = (await w.Share())[0];
        w.Db.SosIncidents.Add(new SosIncident { UserId = w.Rider.Id, TripId = w.Trip.Id, Source = "rider", Lat = 9.6m, Lng = -13.6m });
        w.Trip.JobState = JobState.Completed;
        w.Trip.CompletedAt = DateTime.UtcNow.AddHours(-2);
        await w.Db.SaveChangesAsync();

        var view = await w.View(share);
        view.Sos!.Lat.Should().Be(9.6);
        view.EmergencyNumber.Should().Be("117");
        view.Position.Should().NotBeNull();

        w.Db.SosIncidents.Single().Status = SosStatus.Resolved;
        await w.Db.SaveChangesAsync();
        await w.Invoking(x => x.View(share)).Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Weak_signal_says_how_old_the_position_is_and_gives_no_arrival_time()
    {
        using var w = new SharingWorld();
        w.Profile.LastLocationAt = DateTime.UtcNow.AddMinutes(-7);
        await w.Db.SaveChangesAsync();
        var view = await w.View((await w.Share())[0]);
        view.Position!.AgeSeconds.Should().BeInRange(415, 430);
        view.ArrivalEtaMin.Should().BeNull();
    }

    [Fact]
    public async Task Replies_reach_the_rider_are_fixed_and_cannot_be_spammed()
    {
        using var w = new SharingWorld();
        var token = SharingWorld.Token((await w.Share(w.Sister.Id))[0]);
        var reply = new ReplyToShareHandler(w.Db, w.Realtime.Object, FakeServices.Push(), w.Safety);
        await reply.Handle(new ReplyToShareCommand(token, "call_me"), default);

        w.Realtime.Verify(r => r.PublishToUserAsync(w.Rider.Id, "share.reply", It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
        w.Db.Notifications.Single().Title.Should().Be("Fatou");
        await reply.Invoking(h => h.Handle(new ReplyToShareCommand(token, "seen"), default)).Should().ThrowAsync<InvalidOperationException>();
        await reply.Invoking(h => h.Handle(new ReplyToShareCommand(token, "<b>hi</b>"), default)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Contacts_are_texted_once_and_nothing_is_called_sent_without_an_sms_account()
    {
        using var w = new SharingWorld { SmsReady = false };
        (await w.Share(w.Sister.Id))[0].TextSent.Should().BeFalse();
        w.SmsReady = true;
        var share = (await w.Share(w.Sister.Id))[0];
        share.TextSent.Should().BeTrue();
        await w.Share(w.Sister.Id);
        w.Texts.Should().ContainSingle().Which.Text.Should().Contain(share.ShareUrl).And.Contain("Aïssata");
    }

    [Fact]
    public async Task A_shared_ride_that_leaves_early_shows_the_car_and_the_sos_at_once()
    {
        using var w = new SharingWorld();
        var planned = DateTime.UtcNow.AddMinutes(25);
        var listing = new CoRideListing { DriverId = w.Driver.Id, FromLabel = "Kaloum", ToLabel = "Kipé", FromLat = 9.51m, FromLng = -13.71m, ToLat = 9.62m, ToLng = -13.62m, DepartureAt = planned };
        var seat = new CoRideBooking { ListingId = listing.Id, Listing = listing, RiderId = w.Rider.Id };
        w.Db.AddRange(listing, seat);
        await w.Db.SaveChangesAsync();
        var share = (await w.ShareId(seat.Id))[0];
        (await w.View(share)).Position.Should().BeNull("the driver has not set off");

        await new StartCoRideDepartureHandler(w.Db, new Mock<IRealtimeService>().Object, new Mock<IPushService>().Object)
            .Handle(new StartCoRideDepartureCommand(w.Driver.Id, listing.Id), default);
        w.Db.SosIncidents.Add(new SosIncident { UserId = w.Rider.Id, Lat = 9.6m, Lng = -13.6m, CreatedAt = DateTime.UtcNow });
        await w.Db.SaveChangesAsync();

        var view = await w.View(share);
        view.Phase.Should().Be("coming");
        view.Position.Should().NotBeNull();
        view.Times.AssignedAt.Should().BeBefore(planned.AddMinutes(-20));
        view.Sos.Should().NotBeNull();
    }

    [Fact]
    public async Task Shared_rides_and_packages_use_the_same_page()
    {
        using var w = new SharingWorld();
        var listing = new CoRideListing { DriverId = w.Driver.Id, FromLabel = "Kaloum", ToLabel = "Kipé", FromLat = 9.51m, FromLng = -13.71m, ToLat = 9.62m, ToLng = -13.62m, DepartureAt = DateTime.UtcNow.AddMinutes(-5) };
        var seat = new CoRideBooking { ListingId = listing.Id, Listing = listing, RiderId = w.Rider.Id, Status = CoRideBookingStatus.InRide, BoardedAt = DateTime.UtcNow };
        var job = new Trip { RiderId = w.Rider.Id, DriverId = w.Driver.Id, QuoteId = "qt_p", Vertical = Vertical.Package, JobState = JobState.PickedUp, AssignedAt = DateTime.UtcNow.AddMinutes(-9), EncodedPolyline = "abc" };
        var package = new Package { TrackingId = "ZP-1", SenderId = w.Rider.Id, CourierId = w.Driver.Id, QuoteId = "qt_p", RecipientName = "Ousmane Privé", RecipientPhone = "+224625555555", DeliveryCode = "9876", Status = PackageStatus.InTransit, PickupLabel = "Madina", DropoffLabel = "Cosa" };
        w.Db.AddRange(listing, seat, job, package);
        await w.Db.SaveChangesAsync();

        var ride = await w.View((await w.ShareId(seat.Id))[0]);
        ride.Kind.Should().Be("co_ride");
        ride.EncodedPolyline.Should().Be("encoded_polyline");
        ride.Position.Should().NotBeNull();

        // The app may hold either the package or the delivery's trip.
        var byTrip = (await w.ShareId(job.Id))[0];
        (await w.ShareId(package.Id))[0].ShareUrl.Should().Be(byTrip.ShareUrl);
        var parcel = await w.View(byTrip);
        parcel.Kind.Should().Be("package");
        JsonSerializer.Serialize(parcel).Should().NotContain("9876").And.NotContain("Privé").And.NotContain("625555555");
    }

    [Fact]
    public async Task Only_the_passenger_sees_the_start_code_and_only_when_the_car_is_there()
    {
        using var w = new SharingWorld(JobState.Accepted);
        w.Trip.ForSomeoneElseName = "Kadiatou Diallo";
        w.Db.TripShares.Add(new TripShare { Token = "passenger-token", OwnerId = w.Rider.Id, SubjectId = w.Trip.Id, Kind = "passenger", Name = "Kadiatou Diallo", Phone = "+224623333333" });
        await w.Db.SaveChangesAsync();
        (await w.View("passenger-token")).StartPin.Should().BeNull();

        w.Trip.JobState = JobState.ArrivedAtPickup;
        await w.Db.SaveChangesAsync();
        (await w.View("passenger-token")).StartPin.Should().Be("4821");
        var family = await w.View((await w.Share())[0]);
        family.StartPin.Should().BeNull();
        family.TravellerName.Should().Be("Kadiatou");
        family.SharedBy.Should().Be("Aïssata");

        await w.Watch();
        w.Texts.Should().ContainSingle(t => t.To == "+224623333333").Which.Text.Should().Contain("4821").And.Contain("RC-1234");
    }
}
