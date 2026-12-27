using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Chat.Commands;
using Izigo.Application.Features.Chat.Dtos;
using Izigo.Application.Features.Chat.Queries;
using Izigo.Application.Features.Driver.Commands;
using Izigo.Application.Features.Driver.Dtos;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Application.Features.Rides.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.CoRide;

/// <summary>Co-ride passengers see the car and can chat, and nobody else can.</summary>
public class CoRideLiveTests
{
    private static async Task<(ApplicationDbContext Db, CoRideListing Ride, CoRideBooking Seat)> RideAsync(
        CoRideBookingStatus status = CoRideBookingStatus.DriverArriving)
    {
        var db = DbContextFactory.Create();
        db.DriverProfiles.Add(new DriverProfile { UserId = "usr_drv", LastLat = 9.51m, LastLng = -13.71m });
        var ride = new CoRideListing
        {
            DriverId = "usr_drv", FromLat = 9.5085m, FromLng = -13.7122m, ToLat = 9.53m, ToLng = -13.687m,
            FromLabel = "A", ToLabel = "B", SeatsTotal = 3, SeatsTaken = 1, DepartureAt = DateTime.UtcNow,
        };
        var seat = new CoRideBooking { ListingId = ride.Id, RiderId = "usr_rdr", Seats = 1, Status = status };
        db.CoRideListings.Add(ride);
        db.CoRideBookings.Add(seat);
        await db.SaveChangesAsync();
        return (db, ride, seat);
    }

    private static Task Ping(ApplicationDbContext db, IMock<IRealtimeService> live, string driver, string job) =>
        new UpdateLocationHandler(db, live.Object).Handle(
            new UpdateLocationCommand(driver, new UpdateLocationRequest(9.51, -13.71, null, null, null, job)), default);

    private static SendMessageRequest Text(string body) => new("text", body, null, null, null);

    [Theory]
    [InlineData(CoRideBookingStatus.DriverArriving, "pickup", 1)]
    [InlineData(CoRideBookingStatus.InRide, "dropoff", 1)]
    [InlineData(CoRideBookingStatus.Upcoming, null, 0)]
    [InlineData(CoRideBookingStatus.Completed, null, 0)]
    [InlineData(CoRideBookingStatus.Cancelled, null, 0)]
    public async Task The_car_is_shared_only_while_the_seat_is_travelling(CoRideBookingStatus status, string? leg, int times)
    {
        var (db, ride, seat) = await RideAsync(status);
        using var _ = db;
        var live = new Mock<IRealtimeService>();

        await Ping(db, live, "usr_drv", ride.Id);

        live.Verify(r => r.PublishToUserAsync("usr_rdr", "driver.location",
            It.Is<DriverLocationEvent>(e => e.TripId == seat.Id && e.Leg == leg && e.EtaMin >= 1),
            It.IsAny<CancellationToken>()), Times.Exactly(times));
        live.Verify(r => r.PublishToUserAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DriverLocationEvent>(), It.IsAny<CancellationToken>()), Times.Exactly(times));
    }

    [Fact]
    public async Task Another_driver_cannot_send_a_position_for_the_ride()
    {
        var (db, ride, _) = await RideAsync();
        using var d = db;
        db.DriverProfiles.Add(new DriverProfile { UserId = "usr_other" });
        await db.SaveChangesAsync();
        var live = new Mock<IRealtimeService>();

        await Ping(db, live, "usr_other", ride.Id);

        live.Verify(r => r.PublishToUserAsync("usr_rdr", It.IsAny<string>(),
            It.IsAny<DriverLocationEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task The_position_can_be_asked_for_by_the_passenger_only()
    {
        var (db, _, seat) = await RideAsync();
        using var d = db;
        var handler = new GetDriverLocationHandler(db);

        (await handler.Handle(new GetDriverLocationQuery("usr_rdr", seat.Id), default)).Lat.Should().Be(9.51);
        var other = () => handler.Handle(new GetDriverLocationQuery("usr_other", seat.Id), default);
        await other.Should().ThrowAsync<KeyNotFoundException>();

        seat.Status = CoRideBookingStatus.Completed;
        await db.SaveChangesAsync();
        var after = () => handler.Handle(new GetDriverLocationQuery("usr_rdr", seat.Id), default);
        await after.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Passenger_and_driver_share_one_chat_and_others_are_kept_out()
    {
        var (db, _, seat) = await RideAsync();
        using var d = db;
        var open = new GetOrCreateTripConversationHandler(db);
        var conv = await open.Handle(new GetOrCreateTripConversationCommand("usr_rdr", seat.Id), default);
        var same = await open.Handle(new GetOrCreateTripConversationCommand("usr_drv", seat.Id), default);
        same.Id.Should().Be(conv.Id);
        conv.TripId.Should().Be(seat.Id);

        var live = new Mock<IRealtimeService>();
        var send = new SendMessageHandler(db, live.Object, FakeServices.Push());
        // Claiming to be the driver does not make it so.
        var sent = await send.Handle(new SendMessageCommand("usr_rdr", "driver", conv.Id, Text("Here")), default);
        sent.SenderRole.Should().Be("rider");
        live.Verify(r => r.PublishToDriverAsync("usr_drv", "chat.message",
            It.Is<ChatMessageEvent>(e => e.TripId == seat.Id), It.IsAny<CancellationToken>()), Times.Once);

        var read = new GetMessagesHandler(db);
        (await read.Handle(new GetMessagesQuery("usr_drv", conv.Id, null, 30), default)).Should().ContainSingle();

        var openOther = () => open.Handle(new GetOrCreateTripConversationCommand("usr_other", seat.Id), default);
        var readOther = () => read.Handle(new GetMessagesQuery("usr_other", conv.Id, null, 30), default);
        var sendOther = () => send.Handle(new SendMessageCommand("usr_other", "rider", conv.Id, Text("Hi")), default);
        var markOther = () => new MarkConversationReadHandler(db)
            .Handle(new MarkConversationReadCommand("usr_other", conv.Id), default);
        await openOther.Should().ThrowAsync<KeyNotFoundException>();
        await readOther.Should().ThrowAsync<KeyNotFoundException>();
        await sendOther.Should().ThrowAsync<KeyNotFoundException>();
        await markOther.Should().ThrowAsync<KeyNotFoundException>();
    }
}
