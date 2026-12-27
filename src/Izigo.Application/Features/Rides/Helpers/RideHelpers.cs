using Izigo.Domain.Enums;

namespace Izigo.Application.Features.Rides.Helpers;

/// <summary>
/// Projects the driver's canonical job state to the rider-facing status.
/// Contract §SHARED: "Compute the rider status from the trip state on the way out; never store both."
/// </summary>
public static class RideProjector
{
    public static string ToRiderStatus(JobState state) => state switch
    {
        JobState.Broadcasting or
        JobState.Offered or
        JobState.RejectedByDriver   => "searching",

        JobState.Expired            => "no_drivers_found",

        JobState.Accepted           => "driver_assigned",
        JobState.EnRouteToPickup    => "driver_arriving",
        JobState.ArrivedAtPickup    => "driver_arrived",

        JobState.PickedUp or
        JobState.EnRouteToDropoff   => "in_progress",
        JobState.ArrivedAtDropoff   => "arrived_at_dropoff",

        JobState.Completed          => "completed",
        JobState.Returned           => "completed",   // + returned flag surfaced separately
        JobState.Disputed           => "completed",   // + disputed flag

        JobState.CancelledByRider or
        JobState.CancelledByDriver or
        JobState.CancelledByAdmin   => "cancelled",

        _                           => "searching"
    };

    /// Use with <c>!TerminalStates.Contains(t.JobState)</c> inside EF queries; <see cref="IsTerminal"/> can't be translated to SQL.
    public static readonly JobState[] TerminalStates =
    [
        JobState.Completed, JobState.CancelledByRider, JobState.CancelledByDriver,
        JobState.CancelledByAdmin, JobState.Expired, JobState.RejectedByDriver,
        JobState.Returned, JobState.Disputed
    ];

    public static bool IsTerminal(JobState state) => TerminalStates.Contains(state);

    public static bool IsActive(JobState state) => !IsTerminal(state);
}

/// <summary>Generates the human-readable ride codes shown on receipts and in support.</summary>
public static class TripCode
{
    // No 0/O, 1/I/L: these are read out loud to support. Random rather than a
    // counter, which restarted at 1 with the server and reused old codes.
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    public static string GenerateRide() => $"ZR-{Random6()}";

    public static string GenerateDelivery() => $"ZD-{Random6()}";

    private static string Random6() =>
        System.Security.Cryptography.RandomNumberGenerator.GetString(Alphabet, 6);
}

/// <summary>Masks phone numbers for display: "+2250700000042" → "+225 07 •• •• 42"</summary>
public static class PhoneMasker
{
    public static string Mask(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone) || phone.Length < 8)
            return phone;

        // Keep country code (up to +3 digits), show first 2 and last 2 digits of subscriber
        var digits = phone.TrimStart('+');
        if (digits.Length <= 6) return phone;

        // Simple approach: keep leading 6 chars, mask middle, keep last 2
        var prefix = phone[..Math.Min(6, phone.Length)];
        var suffix = phone[^2..];
        return $"{prefix} •• •• {suffix}";
    }
}
