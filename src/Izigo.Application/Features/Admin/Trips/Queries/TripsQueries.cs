using Izigo.Application.Features.Rides.Helpers;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Models;
using Izigo.Application.Features.Admin.Ops.Queries;
using Izigo.Application.Features.Admin.Trips;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Admin.Trips.Queries;

// ── DTOs ─────────────────────────────────────────────────────────────────────

public record TripListRiderDto(string Id, string Name);
public record TripListDriverDto(string Id, string Name, string? Plate = null, string? DriverId = null);
public record TripListRowDto(string Id, string Code, string Vertical, TripListRiderDto Rider,
    TripListDriverDto? Driver, string Route, decimal? DistanceKm, long FareGross, string Currency,
    string PaymentMethod, string Status, DateTime CreatedAt,
    long Commission = 0, decimal CommissionRate = 0, string? PaymentStatus = null, int? DurationMin = null,
    string? BookedFor = null);

public record TripDetailRiderDto(string Id, string Name, string PhoneMasked);
public record TripDetailDriverDto(string Id, string Name, string? Plate, decimal? Rating);
public record TripDetailLocationDto(string Label, decimal Lat, decimal Lng);
public record TripDetailFareDto(long Gross, long Base, long Distance, long Time, long Waiting,
    long ServiceFee, long Discount, long Tip);
public record TripDetailSettlementDto(decimal CommissionRate, long Commission, long DriverEarnings,
    long CashCollected, long CashToRemit, long WalletCredit);
public record TripDetailPaymentDto(string? Id, string Method, string? Status, string? Gateway);
public record TripDetailRatingsDto(int? ByRider, int? ByDriver);
public record TripStateHistoryDto(string State, DateTime At, string Actor);
public record TripDetailDto(
    string TripId, string Code, string Vertical, string Status, string Market, string Currency,
    TripDetailRiderDto Rider, TripDetailDriverDto? Driver,
    TripDetailLocationDto Pickup, TripDetailLocationDto Dropoff,
    decimal? DistanceKm, int? DurationMin,
    TripDetailFareDto Fare, TripDetailSettlementDto Settlement,
    TripDetailPaymentDto Payment, TripDetailRatingsDto Ratings,
    IEnumerable<TripStateHistoryDto> StateHistory, IEnumerable<string> ActionsAllowed,
    TripPassengerDto? BookedFor = null, string? ServiceClass = null,
    IEnumerable<TripDetailStopDto>? Stops = null);

public record TripDetailStopDto(string Label, decimal Lat, decimal Lng, DateTime? ArrivedAt);

/// <summary>The person in the car, when the rider booked for someone else.</summary>
public record TripPassengerDto(string Name, string PhoneMasked);

public record TripRouteDto(string TripId, string? EncodedPolyline, LocationPoint[] GpsPoints);
public record LocationPoint(decimal Lat, decimal Lng, DateTime RecordedAt);

// ── GET /admin/trips ──────────────────────────────────────────────────────────
// Filters: vertical, status, payment_method, pay_status, zone, driver_id, rider_id, from/to, min_fare

public record GetAdminTripsQuery(
    string Market,
    string? Vertical, string? Status, string? PaymentMethod, string? PayStatus,
    string? Zone, string? DriverId, string? RiderId,
    DateTime? From, DateTime? To, long? MinFare,
    string? Q, int Page, int PerPage, bool? BookedForOther = null, int MaxPerPage = 100) : IRequest<object>;

public class GetAdminTripsHandler(IApplicationDbContext db) : IRequestHandler<GetAdminTripsQuery, object>
{
    public async Task<object> Handle(GetAdminTripsQuery req, CancellationToken ct)
    {
        var query = db.Trips.Where(t => t.Market == req.Market).AsQueryable();

        if (!string.IsNullOrWhiteSpace(req.Vertical) &&
            Enum.TryParse<Vertical>(req.Vertical.Replace("_", ""), true, out var vertical))
            query = query.Where(t => t.Vertical == vertical);

        query = req.Status?.ToLowerInvariant() switch
        {
            null or ""  => query,
            "live"      => query.Where(t => !RideProjector.TerminalStates.Contains(t.JobState)),
            "cancelled" => query.Where(t => t.JobState == JobState.CancelledByRider || t.JobState == JobState.CancelledByDriver ||
                                            t.JobState == JobState.CancelledByAdmin),
            var s when Enum.TryParse<JobState>(s.Replace("_", ""), true, out var state) => query.Where(t => t.JobState == state),
            _           => query
        };

        if (req.BookedForOther == true) query = query.Where(t => t.ForSomeoneElseName != null && t.ForSomeoneElseName != "");

        if (!string.IsNullOrWhiteSpace(req.PaymentMethod) &&
            Enum.TryParse<PaymentMethod>(req.PaymentMethod, true, out var pm))
            query = query.Where(t => t.PaymentMethod == pm);

        if (!string.IsNullOrWhiteSpace(req.DriverId))
        {
            var ids = await DriverKeys.BothAsync(db, req.DriverId, ct);
            query = query.Where(t => ids.Contains(t.DriverId!));
        }

        if (!string.IsNullOrWhiteSpace(req.RiderId))
            query = query.Where(t => t.RiderId == req.RiderId);

        if (req.From.HasValue) query = query.Where(t => t.CreatedAt >= req.From.Value);
        if (req.To.HasValue)   query = query.Where(t => t.CreatedAt <= req.To.Value);
        if (req.MinFare.HasValue) query = query.Where(t => t.FareGross >= req.MinFare.Value);

        if (!string.IsNullOrWhiteSpace(req.Q))
        {
            // A trip is found by its code, either address, the rider, the driver or the plate.
            var q     = req.Q.Trim();
            var phone = q.Replace(" ", "");
            var people = db.Users.Where(u => (u.FirstName + " " + u.LastName).Contains(q) || u.Phone.Contains(phone)).Select(u => u.Id);
            var plates = db.Vehicles.Where(v => v.Plate.Contains(q)).Select(v => v.DriverId);
            query = query.Where(t => t.Id == q || t.Code.Contains(q) || t.PickupLabel.Contains(q) || t.DropoffLabel.Contains(q) ||
                                     people.Contains(t.RiderId) || (t.DriverId != null && (people.Contains(t.DriverId) || plates.Contains(t.DriverId))));
        }

        // Facets by status
        var allForFacets = await query.GroupBy(t => t.JobState)
            .Select(g => new { State = g.Key.ToString(), Count = g.Count() })
            .ToListAsync(ct);
        var facets = new Dictionary<string, Dictionary<string, int>>
        {
            ["status"] = allForFacets.ToDictionary(g => g.State.ToLower(), g => g.Count)
        };

        var perPage  = Math.Clamp(req.PerPage, 1, req.MaxPerPage);
        var total    = await query.CountAsync(ct);
        var lastPage = (int)Math.Ceiling((double)total / perPage);

        var trips = await query
            .OrderByDescending(t => t.CreatedAt)
            .Skip((req.Page - 1) * perPage)
            .Take(perPage)
            .Select(t => new
            {
                t.Id, t.Code, t.Vertical, t.JobState,
                t.RiderId, t.DriverId,
                t.PickupLabel, t.DropoffLabel,
                t.DistanceM, t.FareGross, t.Currency,
                t.PaymentMethod, t.CreatedAt,
                t.CommissionAmount, t.CommissionRate, t.DurationS, t.PaymentId,
                t.ForSomeoneElseName
            })
            .ToListAsync(ct);

        var riderIds  = trips.Select(t => t.RiderId).Distinct().ToList();
        var lastOffered = await AdminTripDrivers.LastOfferedDriverAsync(
            db, trips.Select(t => t.Id), ct);
        var driverIds = trips
            .Select(t => t.DriverId ?? lastOffered.GetValueOrDefault(t.Id))
            .Where(id => id != null)
            .ToList();

        var riders = await db.Users
            .Where(u => riderIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName })
            .ToListAsync(ct);
        var driverNames = await AdminTripDrivers.LoadNamesAsync(db, driverIds, ct);

        var riderMap  = riders.ToDictionary(u => u.Id);
        var paymentIds = trips.Where(t => t.PaymentId != null).Select(t => t.PaymentId!).ToList();
        var payments   = await db.Payments.Where(p => paymentIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Status }).ToDictionaryAsync(p => p.Id, p => p.Status.ToString().ToLower(), ct);
        var cars       = await AdminTripDrivers.LoadCarsAsync(db, driverIds, ct);

        var rows = trips.Select(t =>
        {
            riderMap.TryGetValue(t.RiderId, out var rider);
            var driverUserId = t.DriverId ?? lastOffered.GetValueOrDefault(t.Id);
            TripListDriverDto? driver = null;
            if (driverUserId is not null && driverNames.TryGetValue(driverUserId, out var driverName))
                driver = new TripListDriverDto(driverUserId, driverName,
                    cars.GetValueOrDefault(driverUserId).Plate, cars.GetValueOrDefault(driverUserId).ProfileId);

            return new TripListRowDto(
                t.Id, t.Code,
                t.Vertical.ToString().ToLower(),
                new TripListRiderDto(t.RiderId, rider is not null ? $"{rider.FirstName} {rider.LastName}".Trim() : "—"),
                driver,
                $"{t.PickupLabel} → {t.DropoffLabel}",
                t.DistanceM.HasValue ? Math.Round(t.DistanceM.Value / 1000m, 1) : null,
                t.FareGross, t.Currency,
                t.PaymentMethod.ToString().ToLower(),
                AdminTripDrivers.DisplayState(t.JobState, lastOffered.ContainsKey(t.Id)),
                t.CreatedAt, t.CommissionAmount, t.CommissionRate,
                payments.GetValueOrDefault(t.PaymentId ?? ""),
                t.DurationS.HasValue ? (int)Math.Round(t.DurationS.Value / 60m) : null,
                t.ForSomeoneElseName);
        }).ToArray();

        var meta = new AdminPagedMeta(req.Page, perPage, total, lastPage, facets);
        return AdminApiResponse.Ok(rows, meta);
    }
}

// ── GET /admin/trips/{id} ─────────────────────────────────────────────────────

public record GetAdminTripDetailQuery(string TripId) : IRequest<TripDetailDto?>;

public class GetAdminTripDetailHandler(IApplicationDbContext db)
    : IRequestHandler<GetAdminTripDetailQuery, TripDetailDto?>
{
    public async Task<TripDetailDto?> Handle(GetAdminTripDetailQuery req, CancellationToken ct)
    {
        var trip = await db.Trips
            .Include(t => t.StateHistory)
            .FirstOrDefaultAsync(t => t.Id == req.TripId, ct);

        if (trip is null) return null;

        var rider = await db.Users
            .Where(u => u.Id == trip.RiderId)
            .Select(u => new { u.Id, u.FirstName, u.LastName, u.Phone, u.Rating })
            .FirstOrDefaultAsync(ct);

        var lastOffered = await AdminTripDrivers.LastOfferedDriverAsync(db, [trip.Id], ct);
        var driverUserId = trip.DriverId ?? lastOffered.GetValueOrDefault(trip.Id);
        TripDetailDriverDto? driver = null;
        if (driverUserId is not null)
        {
            var dp = await db.DriverProfiles
                .Where(d => d.UserId == driverUserId || d.Id == driverUserId)
                .Select(d => new { d.Id, d.UserId, d.User.FirstName, d.User.LastName, d.User.Rating })
                .FirstOrDefaultAsync(ct);

            var plateDriverId = dp?.Id ?? driverUserId;
            var plate = await db.Vehicles
                .Where(v => (v.DriverId == plateDriverId || v.DriverId == driverUserId) && v.IsActive)
                .Select(v => v.Plate)
                .FirstOrDefaultAsync(ct);

            if (dp is not null)
                driver = new TripDetailDriverDto(dp.UserId, $"{dp.FirstName} {dp.LastName}".Trim(),
                    plate, dp.Rating);
            else
            {
                var names = await AdminTripDrivers.LoadNamesAsync(db, [driverUserId], ct);
                if (names.TryGetValue(driverUserId, out var driverName))
                    driver = new TripDetailDriverDto(driverUserId, driverName, plate, null);
            }
        }

        Payment? payment = null;
        if (trip.PaymentId is not null)
            payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == trip.PaymentId, ct);

        var stateHistory = trip.StateHistory
            .OrderBy(h => h.OccurredAt)
            .Select(h => new TripStateHistoryDto(
                GetLiveOpsHandler.ToDisplayState(h.State),
                h.OccurredAt,
                h.Actor))
            .ToArray();

        var actionsAllowed = BuildActionsAllowed(trip);

        return new TripDetailDto(
            trip.Id, trip.Code,
            trip.Vertical.ToString().ToLower(),
            AdminTripDrivers.DisplayState(trip.JobState, lastOffered.ContainsKey(trip.Id)),
            trip.Market, trip.Currency,
            rider is not null
                ? new TripDetailRiderDto(rider.Id, $"{rider.FirstName} {rider.LastName}".Trim(),
                    GetLiveOpsHandler.MaskPhone(rider.Phone))
                : new TripDetailRiderDto(trip.RiderId, "—", "—"),
            driver,
            new TripDetailLocationDto(trip.PickupLabel, trip.PickupLat, trip.PickupLng),
            new TripDetailLocationDto(trip.DropoffLabel, trip.DropoffLat, trip.DropoffLng),
            trip.DistanceM.HasValue ? Math.Round(trip.DistanceM.Value / 1000m, 1) : null,
            trip.DurationS.HasValue ? (int)Math.Round(trip.DurationS.Value / 60m) : null,
            new TripDetailFareDto(
                trip.FareGross, trip.FareBase, trip.FareDistance, trip.FareTime,
                trip.FareWaiting, trip.FareServiceFee, trip.FareDiscount, trip.FareTip),
            new TripDetailSettlementDto(
                trip.CommissionRate, trip.CommissionAmount, trip.DriverEarnings,
                trip.CashCollected, trip.CashToRemit, trip.WalletCredit),
            new TripDetailPaymentDto(
                payment?.Id ?? trip.PaymentId,
                trip.PaymentMethod.ToString().ToLower(),
                payment?.Status.ToString().ToLower(),
                payment?.Gateway),
            new TripDetailRatingsDto(trip.RatingByRider, trip.RatingByDriver),
            stateHistory,
            actionsAllowed,
            string.IsNullOrWhiteSpace(trip.ForSomeoneElseName) ? null : new TripPassengerDto(
                trip.ForSomeoneElseName, GetLiveOpsHandler.MaskPhone(trip.ForSomeoneElsePhone ?? "")),
            trip.ServiceClass.ToString(),
            TripStops.Read(trip.StopsJson)
                .Select(s => new TripDetailStopDto(s.Label, (decimal)s.Lat, (decimal)s.Lng, s.ArrivedAt)).ToArray());
    }

    private static string[] BuildActionsAllowed(Domain.Entities.Trip trip)
    {
        var actions = new List<string>();
        if (trip.JobState == JobState.Completed)
        {
            actions.Add("refund");
            actions.Add("adjust_fare");
        }
        if (trip.JobState != JobState.Disputed && RideProjector.TerminalStates.Contains(trip.JobState))
            actions.Add("reopen");
        return [.. actions];
    }
}

// ── GET /admin/trips/{id}/route ───────────────────────────────────────────────

public record GetTripRouteQuery(string TripId) : IRequest<TripRouteDto?>;

public class GetTripRouteHandler(IApplicationDbContext db) : IRequestHandler<GetTripRouteQuery, TripRouteDto?>
{
    public async Task<TripRouteDto?> Handle(GetTripRouteQuery req, CancellationToken ct)
    {
        var trip = await db.Trips
            .Where(t => t.Id == req.TripId)
            .Select(t => new { t.Id, t.EncodedPolyline, t.DriverId })
            .FirstOrDefaultAsync(ct);

        if (trip is null) return null;

        // GPS trail from DriverLocationPoints recorded during this trip
        var points = await db.DriverLocationPoints
            .Where(p => p.JobId == req.TripId)
            .OrderBy(p => p.RecordedAt)
            .Select(p => new LocationPoint(p.Lat, p.Lng, p.RecordedAt))
            .ToArrayAsync(ct);

        return new TripRouteDto(trip.Id, trip.EncodedPolyline, points);
    }
}

// ── GET /admin/trips/export ───────────────────────────────────────────────────
// The list with its filters, as a CSV file.

public record ExportTripsQuery(GetAdminTripsQuery Filter) : IRequest<byte[]>;

public class ExportTripsHandler(IMediator mediator) : IRequestHandler<ExportTripsQuery, byte[]>
{
    public async Task<byte[]> Handle(ExportTripsQuery req, CancellationToken ct) =>
        Csv.FromList(await mediator.Send(req.Filter with { Page = 1, PerPage = Csv.MaxRows, MaxPerPage = Csv.MaxRows }, ct),
            ("Trip", "code"), ("Date (UTC)", "created_at"), ("Service", "vertical"), ("Rider", "rider.name"),
            ("Booked for", "booked_for"), ("Driver", "driver.name"), ("Plate", "driver.plate"), ("Route", "route"),
            ("Distance km", "distance_km"), ("Minutes", "duration_min"), ("Fare", "fare_gross"), ("Commission", "commission"),
            ("Currency", "currency"), ("Paid with", "payment_method"), ("Payment", "payment_status"), ("Status", "status"));
}
