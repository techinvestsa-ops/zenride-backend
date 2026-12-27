using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Quotes.Dtos;
using Izigo.Application.Features.Quotes.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Quotes.Commands;

public record CreateQuoteCommand(string UserId, CreateQuoteRequest Request) : IRequest<QuoteDto>;

public class CreateQuoteHandler(
    IApplicationDbContext db,
    IGeoService geo,
    IOptions<QuoteSettings> quoteOptions)
    : IRequestHandler<CreateQuoteCommand, QuoteDto>
{
    private static readonly string[] DefaultPaymentMethods =
        ["cash", "wallet", "orange_money", "moov_money", "wave"];

    public async Task<QuoteDto> Handle(CreateQuoteCommand req, CancellationToken ct)
    {
        var cfg = quoteOptions.Value;
        if (!Enum.TryParse<Vertical>(req.Request.Vertical, true, out var vertical))
            throw new ArgumentException("VALIDATION_ERROR: Invalid vertical.");

        var pickup = req.Request.Pickup;
        var dropoff = req.Request.Dropoff;

        // Stops between pickup and drop-off (rides only), priced through the
        // whole route: distance and time include every leg.
        var stops = (req.Request.Stops ?? [])
            .Where(s => s is not null)
            .Select(s => new TripStop(s.Label, s.Lat, s.Lng, s.PlaceId))
            .ToList();
        if (stops.Count > TripStops.Max)
            throw new ArgumentException($"VALIDATION_ERROR: A ride can have at most {TripStops.Max} stops.");
        if (stops.Count > 0 && !req.Request.Vertical.Equals("ride", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("VALIDATION_ERROR: Stops are only available on rides.");
        if (stops.Any(s => s.Lat is < -90 or > 90 || s.Lng is < -180 or > 180))
            throw new ArgumentException("VALIDATION_ERROR: Each stop needs a place on the map.");

        // Get route from geo service (distance, duration, polyline)
        var route = await geo.GetRouteAsync(
            new GeoPoint(pickup.Lat, pickup.Lng),
            new GeoPoint(dropoff.Lat, dropoff.Lng),
            stops.Count == 0 ? null : stops.Select(s => new GeoPoint(s.Lat, s.Lng)).ToArray(),
            "driving", ct);

        // Fall back to straight-line if geo stub returns null.
        // DurationS on the route is the free-flow drive. DurationInTrafficS is set
        // only when live traffic makes it longer.
        var distanceM = route?.DistanceM ?? EstimateThroughStops(pickup.Lat, pickup.Lng, stops, dropoff.Lat, dropoff.Lng);
        var freeFlowS = route?.DurationS ?? (int)(distanceM / cfg.FallbackSpeedMs);
        var trafficS  = route?.DurationInTrafficS ?? freeFlowS;
        var durationS = Math.Max(freeFlowS, trafficS);
        var polyline  = route?.EncodedPolyline;

        var config = await db.PlatformConfigs.FirstOrDefaultAsync(ct);
        var market = string.IsNullOrWhiteSpace(config?.Market) ? "ci" : config!.Market;
        var currency = string.IsNullOrWhiteSpace(config?.Currency) ? MarketMoney.DefaultCurrency : config!.Currency;
        var paymentMethods = DefaultPaymentMethods;

        var fareRules = await db.FareRules
            .Where(r => r.IsActive && (r.Market == market || r.Market == ""))
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var coupons = await db.Coupons
            .Where(c => c.IsActive && (c.Market == market || c.Market == ""))
            .ToListAsync(ct);
        coupons = await PromoUses.UsableAsync(db, coupons, req.UserId, replacesSearch: vertical == Vertical.Ride, ct);
        var riderHasCompletedTrip = await db.Trips.AnyAsync(
            t => t.RiderId == req.UserId && t.JobState == JobState.Completed, ct);

        // Surge applies to rides only, and only where the market switched it on.
        var (surgeMultiplier, surgeReason) = vertical == Vertical.Ride
            ? await SurgePricing.ForPickupAsync(db, market, pickup.Lat, pickup.Lng, freshnessMinutes: 5, ct)
            : (1.0m, (string?)null);

        // Determine which service classes to quote
        ServiceClass[] classes = vertical switch
        {
            Vertical.Ride    => [ServiceClass.ZenCar, ServiceClass.ZenBike],
            Vertical.CoRide  => [ServiceClass.ZenCoRide],
            Vertical.Package => [ServiceClass.PackageSmall, ServiceClass.PackageLarge],
            _                => [ServiceClass.ZenCar]
        };

        // Build options — one per service class
        string? appliedCode = null;
        var options = classes.Select(sc =>
        {
            var rule = fareRules
                           .Where(r => r.ServiceClass == sc)
                           .OrderByDescending(r => r.Version)
                           .FirstOrDefault()
                       ?? FareCalculator.DefaultRule(sc);
            var preview = FareCalculator.Calculate(rule, distanceM, freeFlowS, trafficS, surgeMultiplier);
            var promo = PromoPricing.Best(
                preview.ListTotal, coupons, riderHasCompletedTrip,
                req.Request.PromoCode, req.Request.Vertical.ToLowerInvariant(), now);
            var fare = promo.Discount == 0
                ? preview
                : FareCalculator.Calculate(rule, distanceM, freeFlowS, trafficS, surgeMultiplier, promo.Discount);
            if (promo.Code is not null) appliedCode = promo.Code;
            var etaMin = EstimatePickupEta(sc);
            var durationMin = (int)Math.Ceiling(durationS / 60.0);

            return new QuoteOptionDto(
                ClassCode: ToClassCode(sc),
                Name: ToClassName(sc),
                Icon: ToIcon(sc),
                Seats: ToSeatCount(sc),
                EtaPickupMin: etaMin,
                DurationMin: durationMin,
                Available: true,
                Fare: new QuoteFareDto(
                    fare.Total, fare.Base, fare.Distance, fare.Time, fare.ServiceFee, fare.Discount,
                    fare.ListTotal, fare.Traffic, promo.Title, promo.Code));
        }).ToArray();

        // Persist the quote so trips can be created from quote_id
        var optionsJson = System.Text.Json.JsonSerializer.Serialize(options);
        var quote = new Quote
        {
            RiderId = req.UserId,
            Vertical = vertical,
            PickupLat = (decimal)pickup.Lat,
            PickupLng = (decimal)pickup.Lng,
            PickupLabel = pickup.Label,
            DropoffLat = (decimal)dropoff.Lat,
            DropoffLng = (decimal)dropoff.Lng,
            DropoffLabel = dropoff.Label,
            DistanceM = distanceM,
            DurationS = durationS,
            EncodedPolyline = polyline,
            OptionsJson = optionsJson,
            StopsJson   = TripStops.Write(stops),
            SurgeActive = surgeMultiplier > 1.0m,
            SurgeMultiplier = surgeMultiplier,
            SurgeReason = surgeReason,
            PromoCode = appliedCode,
            Currency = currency,
            ExpiresAt = DateTime.UtcNow.AddMinutes(cfg.ExpiryMinutes)
        };
        db.Quotes.Add(quote);
        await db.SaveChangesAsync(ct);

        return new QuoteDto(
            QuoteId: quote.Id,
            ExpiresAt: quote.ExpiresAt,
            Currency: quote.Currency,
            Pickup: new QuoteLocationDto(pickup.Label, pickup.Lat, pickup.Lng, pickup.PlaceId),
            Dropoff: new QuoteLocationDto(dropoff.Label, dropoff.Lat, dropoff.Lng, dropoff.PlaceId),
            DistanceM: distanceM,
            DurationS: durationS,
            EncodedPolyline: polyline,
            Surge: new SurgeDto(quote.SurgeActive, (double)surgeMultiplier, surgeReason),
            Options: options,
            PaymentMethods: paymentMethods,
            Stops: stops.Select(s => new QuoteLocationDto(s.Label, s.Lat, s.Lng, s.PlaceId)).ToArray());
    }

    private static int EstimateThroughStops(double lat, double lng, List<TripStop> stops, double toLat, double toLng)
    {
        var total = 0;
        foreach (var s in stops)
        {
            total += EstimateStraightLine(lat, lng, s.Lat, s.Lng);
            (lat, lng) = (s.Lat, s.Lng);
        }
        return total + EstimateStraightLine(lat, lng, toLat, toLng);
    }

    // Rough straight-line estimate as fallback when geo service is not yet wired
    private static int EstimateStraightLine(double lat1, double lng1, double lat2, double lng2)
    {
        const double R = 6371000; // Earth radius in metres
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
              + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180)
              * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return (int)(R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a)));
    }

    // Simplified ETA estimate until real dispatch is implemented
    private static int EstimatePickupEta(ServiceClass sc) => sc switch
    {
        ServiceClass.ZenBike    => 3,
        ServiceClass.ZenCoRide  => 7,
        ServiceClass.PackageSmall or ServiceClass.PackageLarge => 8,
        _                       => 5
    };

    private static string ToClassCode(ServiceClass sc) => sc switch
    {
        ServiceClass.ZenCar     => "zen_car",
        ServiceClass.ZenBike    => "zen_bike",
        ServiceClass.ZenCoRide  => "zen_coride",
        ServiceClass.PackageSmall => "package_small",
        ServiceClass.PackageLarge => "package_large",
        _ => sc.ToString().ToLower()
    };

    private static string ToClassName(ServiceClass sc) => sc switch
    {
        ServiceClass.ZenCar     => "Zen Car",
        ServiceClass.ZenBike    => "Zen Bike",
        ServiceClass.ZenCoRide  => "Zen Co-Ride",
        ServiceClass.PackageSmall => "Small Package",
        ServiceClass.PackageLarge => "Large Package",
        _ => sc.ToString()
    };

    private static string ToIcon(ServiceClass sc) => sc switch
    {
        ServiceClass.ZenCar     => "car",
        ServiceClass.ZenBike    => "bike",
        ServiceClass.ZenCoRide  => "group",
        ServiceClass.PackageSmall => "package",
        ServiceClass.PackageLarge => "box",
        _ => "car"
    };

    private static int ToSeatCount(ServiceClass sc) => sc switch
    {
        ServiceClass.ZenCar     => 4,
        ServiceClass.ZenBike    => 1,
        ServiceClass.ZenCoRide  => 6,
        _ => 0
    };
}
