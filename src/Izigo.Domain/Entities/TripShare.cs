using Izigo.Domain.Common;

namespace Izigo.Domain.Entities;

/// <summary>
/// One live-trip link. Each trusted contact gets their own, so the rider can see
/// who opened it and close one without touching the others.
/// </summary>
public class TripShare : BaseEntity
{
    public TripShare() => Id = EntityId.ForTripShare();

    /// <summary>Random, never derived from the id: whoever holds it can follow the trip.</summary>
    public string Token { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>trip | co_ride | package</summary>
    public string SubjectType { get; set; } = "trip";
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>link (anyone the rider sends it to) | contact | passenger (the person the ride was booked for)</summary>
    public string Kind { get; set; } = "link";
    public string? ContactId { get; set; }
    public string? Name { get; set; }
    public string? Phone { get; set; }

    /// <summary>Sent by the rider's automatic sharing setting, not by hand.</summary>
    public bool IsAutomatic { get; set; }

    /// <summary>Road route, for shared rides, which do not store one.</summary>
    public string? RoutePolyline { get; set; }

    public DateTime? LinkTextedAt { get; set; }
    public DateTime? ArrivalTextedAt { get; set; }
    public int TextAttempts { get; set; }

    public DateTime? RevokedAt { get; set; }
    /// <summary>Set when our team closed the link. Empty when the rider did.</summary>
    public string? RevokedByStaffId { get; set; }
    public DateTime? FirstViewedAt { get; set; }
    public DateTime? LastViewedAt { get; set; }

    /// <summary>seen | call_me | safe_trip</summary>
    public string? LastReply { get; set; }
    public DateTime? LastReplyAt { get; set; }
}

/// <summary>"Are you OK?", asked when a car stops for long or leaves its route.</summary>
public class TripSafetyCheck : BaseEntity
{
    public TripSafetyCheck() => Id = EntityId.ForTripSafetyCheck();

    public string OwnerId { get; set; } = string.Empty;
    public string SubjectType { get; set; } = "trip";
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>stopped | off_route</summary>
    public string Reason { get; set; } = "stopped";
    public decimal Lat { get; set; }
    public decimal Lng { get; set; }

    public DateTime AnswerBy { get; set; }
    /// <summary>ok | help | trip_ended</summary>
    public string? Answer { get; set; }
    public DateTime? AnsweredAt { get; set; }
    /// <summary>The alert our team got when nobody answered, or the rider asked for help.</summary>
    public string? SosIncidentId { get; set; }
}
