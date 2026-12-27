using Izigo.Application.Features.Quotes.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Features.Rides.Dtos;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Rides.Helpers;

/// <summary>Builds the canonical GET /rides/{id} response shape from a Trip entity.</summary>
public static class RideDetailMapper
{
    public static async Task<RideDetailDto> BuildAsync(
        Trip trip, IApplicationDbContext db, CancellationToken ct,
        string shareBaseUrl = "https://zenride.app/t/#",
        long cancellationFee = 2_000)
    {
        RideDriverDto? driverDto = null;

        if (trip.DriverId != null)
        {
            var dp = await db.DriverProfiles
                .Include(d => d.User)
                .Include(d => d.Vehicles.Where(v => v.IsActive))
                .FirstOrDefaultAsync(d => d.UserId == trip.DriverId, ct);

            if (dp != null)
            {
                var v = dp.Vehicles.FirstOrDefault();
                driverDto = new RideDriverDto(
                    Id: dp.UserId,
                    Name: string.IsNullOrWhiteSpace(dp.User.LastName)
                        ? dp.User.FirstName
                        : $"{dp.User.FirstName} {dp.User.LastName[..1]}.",
                    Rating: (double)dp.User.Rating,
                    PhotoUrl: dp.User.PhotoUrl,
                    PhoneMasked: PhoneMasker.Mask(dp.User.Phone),
                    TripsCompleted: dp.TotalTripsCompleted,
                    Vehicle: v == null ? null : new RideVehicleDto(
                        $"{v.Make} {v.Model}".Trim(), v.Plate, v.Color));
            }
        }

        var isFinal = RideProjector.IsTerminal(trip.JobState);
        var status   = RideProjector.ToRiderStatus(trip.JobState);
        // Booked for later and not yet dispatching: not a live search.
        if (trip.JobState == JobState.Broadcasting && trip.ScheduledAt is { } at &&
            at > ScheduledRides.DueCutoff(DateTime.UtcNow))
            status = "scheduled";
        var fareRule = await db.FareRules
            .Where(r => r.IsActive && r.ServiceClass == trip.ServiceClass && r.Market == trip.Market)
            .OrderByDescending(r => r.Version)
            .FirstOrDefaultAsync(ct);
        var waiting = new RideWaitingDto(fareRule?.WaitGraceMin ?? 10, fareRule?.WaitingPerMin ?? 0,
            WaitingFare.StartsAt(trip.ArrivedAt, trip.ScheduledAt));

        var shareToken = await db.TripShares
            .Where(s => s.SubjectId == trip.Id && s.Kind == "link" && s.RevokedAt == null)
            .Select(s => s.Token).FirstOrDefaultAsync(ct);

        var actions = new RideActionsDto(
            CanCancel: !isFinal &&
                       trip.JobState != JobState.PickedUp &&
                       trip.JobState != JobState.EnRouteToDropoff &&
                       trip.JobState != JobState.ArrivedAtDropoff,
            CancellationFee: fareRule?.CancellationFee ?? cancellationFee,
            CanChangeDestination: trip.JobState is
                JobState.PickedUp or JobState.EnRouteToDropoff,
            CanChat: !isFinal && trip.DriverId != null,
            // No call provider is connected yet (see InitiateMaskedCallHandler).
            CanCall: false);

        return new RideDetailDto(
            TripId: trip.Id,
            Code: trip.Code,
            Vertical: trip.Vertical.ToString().ToLower(),
            Status: status,
            ClassCode: trip.ServiceClass.ToString().ToLower(),
            Pickup:  new RideLocationDto(trip.PickupLabel,  (double)trip.PickupLat,  (double)trip.PickupLng),
            Dropoff: new RideLocationDto(trip.DropoffLabel, (double)trip.DropoffLat, (double)trip.DropoffLng),
            StartOtp: trip.JobState == JobState.ArrivedAtPickup ? trip.StartOtp : null,
            Eta: new RideEtaDto(0, 0, null),
            EncodedPolyline: trip.EncodedPolyline,
            Progress: 0.0,
            Driver: driverDto,
            Fare: new RideFareDto(
                trip.FareGross + trip.FareWaiting + trip.FareServiceFee - trip.FareDiscount,
                trip.FareBase, trip.FareDistance, trip.FareTime,
                trip.FareServiceFee, trip.FareDiscount,
                trip.FareTip, trip.Currency, isFinal, trip.FareWaiting),
            Payment: new RidePaymentDto(
                trip.PaymentMethod.ToString().ToLower(), "authorized"),
            Timestamps: new RideTimestampsDto(
                trip.CreatedAt, trip.AssignedAt, trip.ArrivedAt,
                trip.StartedAt, trip.CompletedAt),
            Actions: actions,
            ShareUrl: shareToken is null ? null : ShareLinks.Url(shareBaseUrl, shareToken),
            Waiting: waiting,
            Stops: TripStops.Read(trip.StopsJson)
                .Select(st => new RideStopDto(st.Label, st.Lat, st.Lng, st.ArrivedAt is not null)).ToArray(),
            ForSomeoneElse: trip.ForSomeoneElseName is null ? null
                : new ForSomeoneElseDto(trip.ForSomeoneElseName, trip.ForSomeoneElsePhone ?? ""));
    }
}
