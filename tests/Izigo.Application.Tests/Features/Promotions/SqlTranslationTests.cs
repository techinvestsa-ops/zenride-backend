using System.Data;
using System.Data.Common;
using FluentAssertions;
using Izigo.Application.Features.Promotions.Helpers;
using Izigo.Application.Features.Sharing;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Domain.Entities;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Izigo.Application.Tests.Features.Promotions;

/// <summary>
/// The other tests run in memory, which accepts queries SQL Server refuses.
/// This builds the real SQL and answers "nothing found" without a database.
/// </summary>
public class SqlTranslationTests
{
    [Fact]
    public async Task Promo_and_reward_queries_can_run_on_sql_server()
    {
        var sql = new Recorder();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=none;Database=none").AddInterceptors(sql, new Offline()).Options);

        await PromoUses.CountAsync(db, "ZEN20", "usr", true, default);
        await PromoUses.UsableAsync(db, [new Coupon { Code = "ZEN20", TotalCap = 1, RedemptionCount = 1 }], "usr", true, default);
        await IncentiveProgress.TripsAsync(db, new Incentive(), "drv", default);
        await TripRewards.Paid(db, "usr").AnyAsync(t => t.ReferenceId == "x");
        await TripRewards.Paid(db, "usr").SumAsync(t => (long?)t.Amount);
        await TripRewards.PayAsync(db, null!, null!, new(), "trp", default);

        sql.Seen.Should().HaveCountGreaterThan(8);
        sql.Seen.Should().Contain(s => s.Contains("GROUP BY"));
    }

    [Fact]
    public async Task Trip_sharing_queries_can_run_on_sql_server()
    {
        var sql = new Recorder();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=none;Database=none").AddInterceptors(sql, new Offline()).Options);
        var failures = new Moq.Mock<Microsoft.Extensions.Logging.ILogger<TripWatch>>(Moq.MockBehavior.Strict);
        var sms = new Moq.Mock<Izigo.Application.Common.Interfaces.ISmsService>().Object;

        // Strict logger: a step that fails would log, and fail this test.
        await new TripWatch(db, sms, Helpers.FakeServices.Push(), Helpers.FakeServices.Realtime(), Helpers.FakeServices.AppSettings(),
            Helpers.FakeServices.Options<Izigo.Application.Common.Settings.SafetySettings>(), failures.Object).RunAsync(DateTime.UtcNow, default);
        await SafetyPrefs.ForAsync(db, ["a", "b"], default);
        foreach (var type in new[] { ShareSubject.TripType, ShareSubject.CoRideType, ShareSubject.PackageType })
            (await ShareSubject.LoadAsync(db, type, "x", default)).Should().BeNull();
        await new Izigo.Application.Features.Rides.Queries.GetActiveRideHandler(db, Helpers.FakeServices.AppSettings(), Helpers.FakeServices.QuoteSettings())
            .Handle(new("usr"), default);
        await new Izigo.Application.Features.Rides.Queries.GetRidesForOthersHandler(db, Helpers.FakeServices.AppSettings(), Helpers.FakeServices.QuoteSettings())
            .Handle(new("usr"), default);
        await new Izigo.Application.Features.Sharing.Queries.GetOpenTripCheckHandler(db).Handle(new("usr"), default);
        await new Izigo.Application.Features.Admin.Safety.Queries.GetSharingNumbersHandler(db).Handle(new("ci", 7), default);
        await SafetyRules.ForAsync(db, new(), "ci", default);
        await new Izigo.Application.Features.Admin.Config.Queries.GetTextingHandler(db, sms).Handle(new(), default);
        await new Izigo.Application.Features.Support.Queries.GetChannelsHandler(db, Helpers.FakeServices.AppSettings()).Handle(new("ci"), default);
        await Izigo.Application.Features.Admin.Safety.Queries.TripCheckNumbers.ForDriverAsync(db, ["a", "b"], default);

        sql.Seen.Should().HaveCountGreaterThan(9);
    }

    private sealed class Offline : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection c, ConnectionEventData e, InterceptionResult r, CancellationToken ct = default) => new(InterceptionResult.Suppress());
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Seen { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        {
            Seen.Add(command.CommandText);
            var table = new DataTable();
            var text = command.CommandText;
            if (text.StartsWith("SELECT COUNT")) { table.Columns.Add("v", typeof(int)); table.Rows.Add(0); }
            else if (text.StartsWith("SELECT COALESCE(SUM") || text.StartsWith("SELECT SUM")) { table.Columns.Add("v", typeof(long)); table.Rows.Add(0L); }
            else if (text.StartsWith("SELECT CASE")) { table.Columns.Add("v", typeof(bool)); table.Rows.Add(false); }
            else for (var i = 0; i < 40; i++) table.Columns.Add($"c{i}", typeof(string));
            return new(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }
}
