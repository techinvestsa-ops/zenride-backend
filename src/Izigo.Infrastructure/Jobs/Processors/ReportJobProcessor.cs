using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Izigo.Infrastructure.Jobs.Processors;

/// <summary>
/// Executes report BackgroundJob records that were queued by POST /admin/reports/{key}/run.
/// Hangfire invokes this via the IBackgroundJobClient; it is NOT called on the HTTP request thread.
/// </summary>
public class ReportJobProcessor(
    ApplicationDbContext db,
    IFileStorageService storage,
    ILogger<ReportJobProcessor> logger)
{
    public async Task ProcessAsync(string jobId, CancellationToken ct)
    {
        var job = await db.BackgroundJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.Status != "queued") return;

        job.Status   = "running";
        job.Progress = 0;
        await db.SaveChangesAsync(ct);

        try
        {
            // Derive report key from job type (e.g. "report_daily_trips" → "daily_trips")
            var key = job.Type.Replace("report_", "");

            var csv = await BuildReportCsvAsync(key, db, ct);

            await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv));
            var fileName  = $"reports/{key}/{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv";
            var resultUrl = await storage.UploadAsync(stream, fileName, "text/csv", ct);

            job.Status      = "completed";
            job.Progress    = 100;
            job.ResultUrl   = resultUrl;
            job.CompletedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Report] Job {JobId} failed", jobId);
            job.Status = "failed";
            job.Error  = ex.Message;
        }

        await db.SaveChangesAsync(ct);
    }

    public static async Task<string> BuildReportCsvAsync(string key, ApplicationDbContext db,
        CancellationToken ct)
    {
        return key switch
        {
            "daily_trips" => await BuildDailyTripsAsync(db, ct),
            "weekly_revenue" => await BuildWeeklyRevenueAsync(db, ct),
            "payout_summary" => await BuildPayoutSummaryAsync(db, ct),
            "driver_performance" => await BuildDriverPerformanceAsync(db, ct),
            "kyc_queue" => await BuildApplicationsAsync(db, ct),
            "coupon_performance" => await BuildCouponsAsync(db, ct),
            "support_desk" => await BuildSupportAsync(db, ct),
            "reconciliation" => await BuildReconciliationAsync(db, ct),
            _ => throw new InvalidOperationException($"Unknown report \"{key}\".")
        };
    }

    private static async Task<string> BuildDailyTripsAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.Date;
        var rows   = await db.Trips
            .Where(t => t.CreatedAt >= cutoff)
            .Select(t => new { t.Id, t.Market, t.Vertical, t.JobState, t.FareGross, t.Currency, t.CreatedAt })
            .ToListAsync(ct);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("trip_id,market,vertical,state,fare,currency,created_at");
        foreach (var r in rows)
            sb.AppendLine($"{r.Id},{r.Market},{r.Vertical},{r.JobState},{r.FareGross},{r.Currency},{r.CreatedAt:O}");
        return sb.ToString();
    }

    private static async Task<string> BuildWeeklyRevenueAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var rows = await db.Trips
            .Where(t => t.CreatedAt >= cutoff && t.FareIsFinal)
            .GroupBy(t => new { t.Market, t.Currency })
            .Select(g => new
            {
                g.Key.Market, g.Key.Currency,
                TripCount         = g.Count(),
                GrossRevenue      = g.Sum(t => (long)t.FareGross),
                TotalCommission   = g.Sum(t => (long)t.CommissionAmount),
                DriverEarnings    = g.Sum(t => (long)t.DriverEarnings),
                Promos            = g.Sum(t => (long)t.FareDiscount)
            })
            .ToListAsync(ct);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("market,currency,trip_count,gross_revenue,commission,driver_earnings,promo_discounts");
        foreach (var r in rows)
            sb.AppendLine($"{r.Market},{r.Currency},{r.TripCount},{r.GrossRevenue},{r.TotalCommission},{r.DriverEarnings},{r.Promos}");
        return sb.ToString();
    }

    private static async Task<string> BuildPayoutSummaryAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var rows = await db.Payouts
            .Where(p => p.CreatedAt >= cutoff)
            .Select(p => new { p.Id, p.DriverId, Amount = p.NetAmount, p.Status, p.CreatedAt })
            .ToListAsync(ct);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("payout_id,driver_id,net_amount,status,created_at");
        foreach (var r in rows)
            sb.AppendLine($"{r.Id},{r.DriverId},{r.Amount},{r.Status},{r.CreatedAt:O}");
        return sb.ToString();
    }

    private static string Table(string[] headings, IEnumerable<object?[]> rows) =>
        System.Text.Encoding.UTF8.GetString(Csv.Write(headings, rows)).TrimStart('\uFEFF');

    private static async Task<string> BuildDriverPerformanceAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var rows = await db.DriverProfiles
            .Where(d => d.KycStatus == KycStatus.Approved)
            .OrderByDescending(d => d.TotalTripsCompleted)
            .Select(d => new { d.Id, d.User.FirstName, d.User.LastName, d.TotalTripsCompleted, d.User.Rating, d.AcceptanceRate, d.CompletionRate, d.CancellationRate })
            .ToListAsync(ct);
        return Table(["driver_id", "name", "trips", "rating", "acceptance_rate", "completion_rate", "cancellation_rate"],
            rows.Select(r => new object?[] { r.Id, $"{r.FirstName} {r.LastName}".Trim(), r.TotalTripsCompleted, r.Rating, r.AcceptanceRate, r.CompletionRate, r.CancellationRate }));
    }

    private static async Task<string> BuildApplicationsAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = await db.DriverOnboardings
            .Where(o => o.SubmittedAt != null && o.ReviewedAt == null)
            .OrderBy(o => o.SubmittedAt)
            .Select(o => new { o.DriverId, o.Driver.User.FirstName, o.Driver.User.LastName, o.SubmittedAt, Claimed = o.AssignedReviewerStaffId != null })
            .ToListAsync(ct);
        return Table(["driver_id", "name", "sent_at", "hours_waiting", "being_reviewed"],
            rows.Select(r => new object?[] { r.DriverId, $"{r.FirstName} {r.LastName}".Trim(), r.SubmittedAt, Math.Round((now - r.SubmittedAt!.Value).TotalHours, 1), r.Claimed ? "yes" : "no" }));
    }

    private static async Task<string> BuildCouponsAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var used = (await (from t in db.Trips
                           join q in db.Quotes on t.QuoteId equals q.Id
                           where t.JobState == JobState.Completed && q.PromoCode != null && t.FareDiscount > 0
                           select new { t.Market, q.PromoCode, t.RiderId, t.FareDiscount }).ToListAsync(ct))
            .GroupBy(t => (t.Market, Code: t.PromoCode!.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => (Trips: g.Count(), Riders: g.Select(t => t.RiderId).Distinct().Count(), Cost: g.Sum(t => (long)t.FareDiscount)));
        var coupons = await db.Coupons.OrderBy(c => c.Code).Select(c => new { c.Code, c.Market, c.IsActive, c.ExpiresAt }).ToListAsync(ct);
        return Table(["code", "market", "switched_on", "expires_at", "completed_trips", "riders", "discount_paid_by_zenride"],
            coupons.Select(c =>
            {
                var u = used.GetValueOrDefault((c.Market, c.Code.ToUpperInvariant()));
                return new object?[] { c.Code, c.Market, c.IsActive ? "yes" : "no", c.ExpiresAt, u.Trips, u.Riders, u.Cost };
            }));
    }

    private static async Task<string> BuildSupportAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var rows = await db.SupportTickets
            .Where(t => t.CreatedAt >= cutoff)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new
            {
                t.Reference, t.Market, t.Category, t.UserRole, t.Priority, t.Status, t.CreatedAt, t.SlaDeadline,
                FirstReply = db.SupportTicketMessages.Where(m => m.TicketId == t.Id && m.SenderType == "staff" && !m.IsInternalNote).Min(m => (DateTime?)m.CreatedAt)
            })
            .ToListAsync(ct);
        return Table(["reference", "market", "category", "from", "priority", "status", "opened_at", "minutes_to_first_reply", "answer_due_at"],
            rows.Select(r => new object?[] { r.Reference, r.Market, r.Category, r.UserRole, r.Priority, r.Status, r.CreatedAt,
                r.FirstReply is { } at ? Math.Round((at - r.CreatedAt).TotalMinutes) : null, r.SlaDeadline }));
    }

    private static async Task<string> BuildReconciliationAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.Date.AddDays(-30);
        var rows = await db.Payments
            .Where(p => p.Gateway != null && p.CreatedAt >= cutoff)
            .GroupBy(p => new { p.Market, p.Gateway, Day = p.CreatedAt.Date, p.Currency })
            .Select(g => new
            {
                g.Key.Market, g.Key.Gateway, g.Key.Day, g.Key.Currency, Payments = g.Count(),
                Failed = g.Count(p => p.Status == PaymentStatus.Failed),
                Collected = g.Where(p => p.Status == PaymentStatus.Succeeded).Sum(p => (long)p.Amount),
                Checked = g.Count(p => p.IsReconciled)
            })
            .ToListAsync(ct);
        return Table(["day", "market", "provider", "payments", "failed", "collected", "currency", "matched"],
            rows.OrderByDescending(r => r.Day).ThenBy(r => r.Gateway)
                .Select(r => new object?[] { r.Day.ToString("yyyy-MM-dd"), r.Market, r.Gateway, r.Payments, r.Failed, r.Collected, r.Currency, r.Checked }));
    }
}
