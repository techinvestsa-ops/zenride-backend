using System.Data;
using System.Data.Common;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Izigo.Application.Tests.Helpers;

/// <summary>
/// A context that turns every query into SQL Server's language but never connects: each query
/// answers "nothing found". The in-memory database runs queries the real one refuses, so this
/// is what catches them before staging does.
/// </summary>
public static class SqlServerShape
{
    public static (ApplicationDbContext Db, List<string> Sql) Create()
    {
        var log = new Fake();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=nowhere;Database=none;Encrypt=false")
            .AddInterceptors(log, new NoConnection())
            .Options;
        return (new ApplicationDbContext(options), log.Sql);
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection c, ConnectionEventData e, InterceptionResult r, CancellationToken ct = default) =>
            new(InterceptionResult.Suppress());
        public override ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection c, ConnectionEventData e, InterceptionResult r) =>
            new(InterceptionResult.Suppress());
        public override InterceptionResult ConnectionClosing(DbConnection c, ConnectionEventData e, InterceptionResult r) => InterceptionResult.Suppress();
    }

    private sealed class Fake : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand cmd, CommandEventData e,
            InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        {
            Sql.Add(cmd.CommandText);
            var sql = cmd.CommandText.TrimStart();
            var t = new DataTable();
            if (sql.StartsWith("SELECT COUNT(*)")) { t.Columns.Add("c", typeof(int)); t.Rows.Add(0); }
            else if (System.Text.RegularExpressions.Regex.IsMatch(sql, @"^SELECT CASE\s+WHEN (NOT \()?EXISTS")) { t.Columns.Add("c", typeof(bool)); t.Rows.Add(false); }
            else if (sql.StartsWith("SELECT COALESCE(SUM") || sql.StartsWith("SELECT SUM")) { t.Columns.Add("c", typeof(long)); t.Rows.Add(0L); }
            return new(InterceptionResult<DbDataReader>.SuppressWithResult(t.CreateDataReader()));
        }
    }
}
