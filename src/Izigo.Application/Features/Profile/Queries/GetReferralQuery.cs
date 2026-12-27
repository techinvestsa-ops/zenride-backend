using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Profile.Dtos;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Izigo.Application.Features.Profile.Queries;

public record GetReferralQuery(string UserId) : IRequest<ReferralDto>;

public class GetReferralHandler(
    IApplicationDbContext db,
    IOptions<AppSettings> appOptions)
    : IRequestHandler<GetReferralQuery, ReferralDto>
{
    public async Task<ReferralDto> Handle(GetReferralQuery req, CancellationToken ct)
    {
        var cfg      = appOptions.Value;
        var termsUrl = $"{cfg.ApiBaseUrl.TrimEnd('/')}/pages/referral-terms";

        var user = await db.Users
            .Where(u => u.Id == req.UserId)
            .Select(u => new { u.ReferralCode, u.Language })
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("User not found.");

        var code = user.ReferralCode ?? "";

        var invitedCount = await db.Users
            .CountAsync(u => u.ReferredByUserId == req.UserId, ct);

        // What really reached the wallet, not what the invitations should add up to.
        var earnedTotal = await TripRewards.Paid(db, req.UserId).SumAsync(t => (long?)t.Amount, ct) ?? 0;
        var rules = await ReferralRules.ReadAsync(db, cfg, ct);

        var shareMessage = user.Language == "fr"
            ? $"Utilisez mon code {code} sur ZenRide pour obtenir une réduction sur votre premier trajet !"
            : $"Use my code {code} on ZenRide to get a discount on your first trip!";

        return new ReferralDto(
            Code:            code,
            ShareMessage:    shareMessage,
            InvitedCount:    invitedCount,
            EarnedTotal:     earnedTotal,
            RewardPerInvite: rules.Referrer,
            TermsUrl:        termsUrl
        );
    }
}
