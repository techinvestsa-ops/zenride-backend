using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.CoRide.Dtos;
using Izigo.Application.Features.CoRide.Queries;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;

namespace Izigo.Application.Features.CoRide.Helpers;

internal static class CoRideNotify
{
    public static async Task PublishBookingUpdatedAsync(
        IRealtimeService realtime,
        IPushService push,
        IApplicationDbContext db,
        CoRideBooking booking,
        CoRideListing listing,
        CancellationToken ct)
    {
        var payload = new CoRideBookingUpdatedEvent(
            booking.Id,
            booking.Status.ToString().ToLower(),
            listing.DepartureAt);

        await realtime.PublishToUserAsync(booking.RiderId, "coride.booking_updated", payload, ct);

        var (title, body) = booking.Status switch
        {
            CoRideBookingStatus.Upcoming        => ("Co-ride booked", $"Leaving at {listing.DepartureAt:HH:mm}"),
            CoRideBookingStatus.DriverArriving => ("Driver is on the way", "Your co-ride is departing soon"),
            CoRideBookingStatus.InRide          => ("Co-ride started", "You are now on your shared ride"),
            CoRideBookingStatus.Completed       => ("Co-ride completed", "Thanks for riding with ZenRide"),
            CoRideBookingStatus.Cancelled       => ("Co-ride cancelled", booking.CancellationReason ?? "This trip was cancelled"),
            _                                   => ("Co-ride update", $"Status: {booking.Status.ToString().ToLower()}"),
        };

        await Notices.SendAsync(db, push, booking.RiderId, title, body, "coride.booking_updated", booking.Id,
            $"izigo://co-ride/booking/{booking.Id}", NotificationGroup.Trip, ct);
    }

    public static async Task NotifyDriverOfBookingAsync(
        IRealtimeService realtime,
        IPushService push,
        IApplicationDbContext db,
        CoRideBooking booking,
        CoRideListing listing,
        CancellationToken ct)
    {
        var cancelled = booking.Status == CoRideBookingStatus.Cancelled;
        await realtime.PublishToDriverAsync(listing.DriverId, "coride.booking_received", new
        {
            booking_id   = booking.Id,
            listing_id   = listing.Id,
            status       = booking.Status.ToString().ToLower(),
            seats        = booking.Seats,
            seats_left   = listing.SeatsLeft,
            departure_at = listing.DepartureAt,
        }, ct);

        await Notices.SendAsync(db, push, listing.DriverId,
            cancelled ? "Co-ride booking cancelled" : "New co-ride booking",
            $"{booking.Seats} seat(s) {(cancelled ? "released" : "booked")} · " +
            $"{listing.FromLabel} → {listing.ToLabel} at {listing.DepartureAt:HH:mm}",
            "coride.booking_received", listing.Id,
            $"izigo://co-ride/listing/{listing.Id}", NotificationGroup.Trip, ct);
    }

    public static async Task PublishRequestMatchedAsync(
        IRealtimeService realtime,
        IPushService push,
        IApplicationDbContext db,
        CoRideRequest request,
        CoRideListingDto listing,
        CancellationToken ct)
    {
        await realtime.PublishToUserAsync(request.RiderId, "coride.request_matched",
            new CoRideRequestMatchedEvent(request.Id, listing), ct);

        await Notices.SendAsync(db, push, request.RiderId,
            "Co-ride match found", $"{listing.Driver.Name} is heading to {listing.To.Label}",
            "coride.request_matched", request.Id,
            $"izigo://co-ride/listing/{listing.Id}", NotificationGroup.Trip, ct);
    }

    public static async Task NotifyListingBookingsAsync(
        IRealtimeService realtime,
        IPushService push,
        IApplicationDbContext db,
        CoRideListing listing,
        CoRideBookingStatus? onlyStatus,
        CancellationToken ct)
    {
        var bookings = listing.Bookings
            .Where(b => b.Status != CoRideBookingStatus.Cancelled &&
                        (onlyStatus == null || b.Status == onlyStatus))
            .ToList();

        foreach (var booking in bookings)
            await PublishBookingUpdatedAsync(realtime, push, db, booking, listing, ct);
    }
}
