using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Safety.Dtos;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Features.Sharing.Dtos;
using Izigo.Application.Features.Sharing.Queries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Izigo.Api.Controllers.V1;

/// <summary>
/// Handles in-trip safety features: SOS alerts, trip sharing, incident
/// reporting, and safety check-ins.
/// </summary>
[Route("api/v1")]
public class SafetyController : BaseController
{
    /// <summary>Any website may call these: they need the token, send no cookies and return nothing private.</summary>
    public const string PublicCors = "public";

    // ── SOS ──────────────────────────────────────────────────────────────────

    /// <summary>Triggers an SOS alert for the current trip.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpPost("safety/sos")]
    public async Task<IActionResult> TriggerSos([FromBody] TriggerSosRequest body)
        => Ok(await Mediator.Send(new TriggerSosCommand(CurrentUserId, body)));

    /// <summary>Marks an active SOS alert as resolved.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpPost("safety/sos/{id}/resolve")]
    public async Task<IActionResult> ResolveSos(string id)
        => Ok(await Mediator.Send(new ResolveSosCommand(CurrentUserId, id)));

    // ── Trip Sharing: the rider's side ────────────────────────────────────────
    // {id} is a ride, a co-ride booking or a package.

    /// <summary>Creates or returns the general link of a trip (older app versions).</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpPost("trips/{id}/share")]
    public async Task<IActionResult> ShareTrip(string id)
    {
        var link = (await Mediator.Send(new CreateSharesCommand(CurrentUserId, id, null)))[0];
        return Ok(new ShareTokenDto(link.ShareUrl, DateTime.UtcNow.AddHours(24)));
    }

    /// <summary>Who has a link to this trip.</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpGet("trips/{id}/shares")]
    public async Task<IActionResult> GetShares(string id)
        => Ok(await Mediator.Send(new GetTripSharesQuery(CurrentUserId, id)));

    /// <summary>A private link for each contact, or one general link when none are given.</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpPost("trips/{id}/shares")]
    public async Task<IActionResult> CreateShares(string id, [FromBody] CreateSharesRequest? body)
        => Ok(await Mediator.Send(new CreateSharesCommand(CurrentUserId, id, body?.ContactIds)));

    /// <summary>Closes one link at once.</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpDelete("trips/{id}/shares/{shareId}")]
    public async Task<IActionResult> StopShare(string id, string shareId)
    {
        await Mediator.Send(new StopSharingCommand(CurrentUserId, id, shareId));
        return NoContent();
    }

    /// <summary>Closes every link of a trip at once.</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpDelete("trips/{id}/shares")]
    public async Task<IActionResult> StopAllShares(string id)
    {
        await Mediator.Send(new StopSharingCommand(CurrentUserId, id, null));
        return NoContent();
    }

    // ── Trip Sharing: the family's page (public, the token is the key) ────────

    /// <summary>The live trip behind a link.</summary>
    [AllowAnonymous]
    [EnableCors(PublicCors)]
    [HttpGet("trips/shared/{token}")]
    public async Task<IActionResult> GetSharedTrip(string token)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await Mediator.Send(new GetSharedTripQuery(token)));
    }

    /// <summary>A quick reply to the rider: seen, call_me or safe_trip.</summary>
    [AllowAnonymous]
    [EnableCors(PublicCors)]
    [EnableRateLimiting("share_reply")]
    [HttpPost("trips/shared/{token}/reply")]
    public async Task<IActionResult> ReplyToShare(string token, [FromBody] SharedReplyRequest body)
    {
        await Mediator.Send(new ReplyToShareCommand(token, body.Kind));
        return NoContent();
    }

    // ── Safety settings and "Are you OK?" ─────────────────────────────────────

    [Authorize(Policy = "RiderPolicy")]
    [HttpGet("safety/settings")]
    public async Task<IActionResult> GetSafetySettings()
        => Ok(await Mediator.Send(new GetSafetySettingsQuery(CurrentUserId)));

    [Authorize(Policy = "RiderPolicy")]
    [HttpPut("safety/settings")]
    public async Task<IActionResult> UpdateSafetySettings([FromBody] UpdateSafetySettingsRequest body)
        => Ok(await Mediator.Send(new UpdateSafetySettingsCommand(CurrentUserId, body)));

    /// <summary>The check waiting for an answer, or null.</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpGet("safety/checks/open")]
    public async Task<IActionResult> GetOpenCheck()
        => Ok(await Mediator.Send(new GetOpenTripCheckQuery(CurrentUserId)));

    /// <summary>ok, or help (raises an SOS).</summary>
    [Authorize(Policy = "RiderPolicy")]
    [HttpPost("safety/checks/{id}/answer")]
    public async Task<IActionResult> AnswerCheck(string id, [FromBody] AnswerTripCheckRequest body)
        => Ok(await Mediator.Send(new AnswerTripCheckCommand(CurrentUserId, id, body.Answer)));

    // ── Reporting & Check-in ─────────────────────────────────────────────────

    /// <summary>Submits an incident or safety report for a trip.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpPost("trips/{id}/report")]
    public async Task<IActionResult> ReportTrip(string id, [FromBody] ReportTripRequest body)
    {
        var role = HttpContext.Request.Headers["X-App"].FirstOrDefault() ?? "rider";
        await Mediator.Send(new ReportTripCommand(CurrentUserId, role, id, body));
        return NoContent();     // 204 — spec says no response body needed
    }

    /// <summary>Reports the other person on a co-ride booking.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpPost("co-ride/bookings/{id}/report")]
    public async Task<IActionResult> ReportBooking(string id, [FromBody] ReportTripRequest body)
    {
        await Mediator.Send(new ReportBookingCommand(CurrentUserId, id, body));
        return NoContent();
    }

    /// <summary>The locked-account appeal thread. Suspended users can still call this.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpGet("appeals")]
    public async Task<IActionResult> GetAppeal()
        => Ok(await Mediator.Send(new GetAppealQuery(CurrentUserId)));

    /// <summary>Sends an appeal message to support.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpPost("appeals")]
    public async Task<IActionResult> PostAppeal([FromBody] AppealRequest body)
        => Ok(await Mediator.Send(new PostAppealCommand(CurrentUserId, body.Body)));

    /// <summary>Records a safety check-in from the user during an active trip.</summary>
    [Authorize(Policy = "AppPolicy")]
    [HttpPost("safety/checkin")]
    public async Task<IActionResult> SafetyCheckin([FromBody] SafetyCheckinRequest? body)
    {
        await Mediator.Send(new SafetyCheckinCommand(CurrentUserId, body));
        return NoContent();
    }
}
