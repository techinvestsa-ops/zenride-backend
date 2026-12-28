using System.Text.RegularExpressions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Admin.Config.Commands;

// ── PUT /admin/config/contact ─────────────────────────────────────────────────

/// <summary>An empty SOS number means the local police line.</summary>
public record UpdateContactNumbersCommand(string? SosPhone, string? SupportPhone,
    string Market, string StaffId, string StaffName) : IRequest<ContactNumbersDto>;

public record ContactNumbersDto(string SosPhone, string SupportPhone);

public partial class UpdateContactNumbersHandler(IApplicationDbContext db, IAuditService audit)
    : IRequestHandler<UpdateContactNumbersCommand, ContactNumbersDto>
{
    // 117 is a real number to call, so short ones are fine.
    [GeneratedRegex(@"^(\d{3,6}|\+\d{8,15}|\d{8,11})$")]
    private static partial Regex Callable();

    public async Task<ContactNumbersDto> Handle(UpdateContactNumbersCommand cmd, CancellationToken ct)
    {
        var after = new ContactNumbersDto(Clean(cmd.SosPhone, cmd.Market, "SOS"), Clean(cmd.SupportPhone, cmd.Market, "support"));
        var config = await ConfigRow.ForAsync(db, cmd.Market, ct);
        var before = new ContactNumbersDto(config.SosPhone, config.SupportPhone);
        (config.SosPhone, config.SupportPhone) = (after.SosPhone, after.SupportPhone);
        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.ConfigChange, "PlatformConfig", cmd.Market,
            "Contact numbers", before, after, market: cmd.Market, ct: ct);
        await db.SaveChangesAsync(ct);
        return after;
    }

    public static string Clean(string? typed, string market, string which)
    {
        var number = Regex.Replace(typed ?? "", @"[\s().\-\u00a0\u202f]", "");
        if (number == "") return "";
        if (number.StartsWith("00")) number = "+" + number[2..];
        // A Guinean mobile typed the way people say it. With the country code it also works on a foreign SIM.
        if (market == "ci" && number.Length == 9 && number[0] == '6') number = "+224" + number;
        return Callable().IsMatch(number) ? number
            : throw new ArgumentException($"VALIDATION_ERROR: The {which} number cannot be called. Check the digits.");
    }
}

// ── PUT /admin/config/safety ──────────────────────────────────────────────────

public record UpdateSafetyRulesCommand(SafetySettings Rules, string Market, string StaffId, string StaffName)
    : IRequest<SafetySettings>;

public class UpdateSafetyRulesHandler(IApplicationDbContext db, IAuditService audit, IOptions<SafetySettings> defaults)
    : IRequestHandler<UpdateSafetyRulesCommand, SafetySettings>
{
    public async Task<SafetySettings> Handle(UpdateSafetyRulesCommand cmd, CancellationToken ct)
    {
        if (SafetyRules.Problem(cmd.Rules) is { } problem) throw new ArgumentException($"VALIDATION_ERROR: {problem}");
        var config = await ConfigRow.ForAsync(db, cmd.Market, ct);
        var before = SafetyRules.Read(config.SafetyRulesJson, defaults.Value);
        config.SafetyRulesJson = SafetyRules.Write(cmd.Rules);
        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.ConfigChange, "PlatformConfig", cmd.Market,
            before.TripChecksOn == cmd.Rules.TripChecksOn ? "Trip sharing and check limits"
                : cmd.Rules.TripChecksOn ? "Trip checks turned on" : "Trip checks turned off",
            before, cmd.Rules, market: cmd.Market, ct: ct);
        await db.SaveChangesAsync(ct);
        return cmd.Rules;
    }
}

internal static class ConfigRow
{
    public static async Task<PlatformConfig> ForAsync(IApplicationDbContext db, string market, CancellationToken ct) =>
        await db.PlatformConfigs.FirstOrDefaultAsync(c => c.Market == market, ct)
        ?? throw new KeyNotFoundException("This market has no settings yet.");
}
