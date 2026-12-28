namespace Izigo.Application.Features.Sharing.Dtos;

// ── What the family sees ──────────────────────────────────────────────────────
// Never add the driver's surname or phone, the rider's phone, or the fare here.

public record SharedTripDto(
    // Kept from the first version of this endpoint.
    string Code,
    string Status,
    string PickupLabel,
    string DropoffLabel,
    string? DriverFirstName,
    string? VehiclePlate,
    string? EncodedPolyline,
    DateTime? EstimatedArrival,
    // trip | co_ride | package
    string Kind,
    // looking | coming | waiting | on_board | arrived | cancelled
    string Phase,
    string TravellerName,
    // Who sent the link and gets the quick replies: not the traveller when a ride
    // is booked for someone else.
    string SharedBy,
    SharedViewerDto Viewer,
    SharedPointDto Pickup,
    SharedPointDto Dropoff,
    SharedStopDto[] Stops,
    SharedDriverDto? Driver,
    SharedVehicleDto? Vehicle,
    SharedPositionDto? Position,
    int? PickupEtaMin,
    int? ArrivalEtaMin,
    SharedTimesDto Times,
    SharedSosDto? Sos,
    string EmergencyNumber,
    // Only on the passenger's own link, once the car is there.
    string? StartPin,
    DateTime ServerTime,
    DateTime? ClosesAt
);

public record SharedViewerDto(string Kind, string? Name, string? LastReply, DateTime? LastReplyAt);
public record SharedPointDto(string Label, double Lat, double Lng);
public record SharedStopDto(string Label, double Lat, double Lng, bool Reached);
public record SharedDriverDto(string FirstName, string? PhotoUrl, double Rating);
// Type: car | bike
public record SharedVehicleDto(string Model, string? Color, string Plate, string Type);
public record SharedPositionDto(double Lat, double Lng, double? Heading, DateTime RecordedAt, int AgeSeconds);
public record SharedTimesDto(DateTime? AssignedAt, DateTime? AtPickupAt, DateTime? StartedAt, DateTime? EndedAt);
public record SharedSosDto(double Lat, double Lng, DateTime RaisedAt);

public record SharedReplyRequest(string Kind);

// ── What the rider manages ────────────────────────────────────────────────────

public record TripShareDto(
    string Id, string Kind, string? ContactId, string? Name, string? Phone,
    string ShareUrl, bool IsAutomatic, bool TextSent,
    DateTime? FirstViewedAt, DateTime? LastViewedAt,
    string? LastReply, DateTime? LastReplyAt, DateTime CreatedAt);

/// <summary>ContactIds: a private link each. Empty: one general link.</summary>
public record CreateSharesRequest(string[]? ContactIds);

public record SafetySettingsDto(string AutoShare, bool ArrivedMessage, bool TripCheck, bool TextsReady,
    int NightFrom, int NightTo, bool TripChecksOn);
public record UpdateSafetySettingsRequest(string? AutoShare, bool? ArrivedMessage, bool? TripCheck);

public record TripCheckDto(
    string Id, string SubjectType, string SubjectId, string Reason,
    string TravellerName, bool ForSomeoneElse, DateTime AskedAt, DateTime AnswerBy, bool TeamAlerted);
public record AnswerTripCheckRequest(string Answer);
public record AnswerTripCheckDto(string Answer, string? SosId, string EmergencyNumber);
