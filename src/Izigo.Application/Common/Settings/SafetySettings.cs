namespace Izigo.Application.Common.Settings;

/// <summary>The server's own values. The dashboard can change them per market: read them through SafetyRules.</summary>
public class SafetySettings
{
    /// <summary>Off: nobody is asked "Are you OK?", whatever the rider chose.</summary>
    public bool TripChecksOn { get; set; } = true;

    /// <summary>How long a shared link keeps working after the trip ends.</summary>
    public int ShareClosesAfterMinutes { get; set; } = 30;

    /// <summary>A car that moved less than this (metres) for StoppedMinutes counts as stopped.</summary>
    public int StoppedRadiusM { get; set; } = 80;
    public int StoppedMinutes { get; set; } = 8;

    /// <summary>Off route: this far (metres) from it, for this long, and not getting closer.</summary>
    public int OffRouteM { get; set; } = 700;
    public int OffRouteMinutes { get; set; } = 3;

    /// <summary>How long the rider has to answer "Are you OK?" before our team is alerted.</summary>
    public int AnswerWithinMinutes { get; set; } = 3;
    /// <summary>Quiet time after a check, so a traffic jam does not ask twice.</summary>
    public int AskAgainAfterMinutes { get; set; } = 20;

    /// <summary>"Only at night" sharing, local hours.</summary>
    public int NightStartsAtHour { get; set; } = 20;
    public int NightEndsAtHour { get; set; } = 6;
}
