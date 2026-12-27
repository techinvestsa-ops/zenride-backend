using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Common.Helpers;

/// <summary>Keeps a motorbike from being sent to a rider who booked a car, and the reverse.</summary>
public static class VehicleFit
{
    /// <summary>
    /// Of these drivers, the ones whose active vehicle cannot serve this class.
    /// A driver with no active vehicle on file is not excluded.
    /// </summary>
    public static async Task<HashSet<string>> UnfitAsync(
        IApplicationDbContext db, ServiceClass serviceClass, IReadOnlyCollection<string> driverIds, CancellationToken ct)
    {
        VehicleType[]? allowed = serviceClass switch
        {
            ServiceClass.ZenCar  => [VehicleType.Car, VehicleType.Van],
            ServiceClass.ZenBike => [VehicleType.Bike, VehicleType.Tricycle],
            _ => null,
        };
        if (allowed is null || driverIds.Count == 0) return [];

        var vehicles = await db.Vehicles
            .Where(v => driverIds.Contains(v.DriverId) && v.IsActive)
            .Select(v => new { v.DriverId, v.Type })
            .ToListAsync(ct);
        return vehicles
            .GroupBy(v => v.DriverId)
            .Where(g => g.All(v => !allowed.Contains(v.Type)))
            .Select(g => g.Key)
            .ToHashSet();
    }
}
