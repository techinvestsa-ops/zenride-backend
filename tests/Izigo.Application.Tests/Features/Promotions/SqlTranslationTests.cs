using System.Data;
using System.Data.Common;
using FluentAssertions;
using Izigo.Application.Features.Promotions.Helpers;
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
