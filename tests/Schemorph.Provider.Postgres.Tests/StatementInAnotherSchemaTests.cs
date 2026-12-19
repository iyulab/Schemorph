using Npgsql;
using Schemorph.Core.Errors;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// A desired-state statement qualified to a schema other than the connection's would run there, outside the scratch
/// schema the comparison works in. Both verbs refuse it before anything runs, and the refusal names both schemas.
/// </summary>
public sealed class StatementInAnotherSchemaTests
{
    [SkippableTheory]
    [InlineData("CREATE TABLE \"{0}\".orders (id integer PRIMARY KEY);")]
    [InlineData("CREATE TABLE orders (id integer PRIMARY KEY); CREATE INDEX ix_orders ON \"{0}\".existing (id);")]
    [InlineData("CREATE TABLE orders (id integer PRIMARY KEY); ALTER TABLE \"{0}\".existing ADD CONSTRAINT ck CHECK (id > 0);")]
    public async Task Is_refused_by_diff_and_apply_and_nothing_runs_in_either_schema(string statement)
    {
        await using var target = await PostgresTestSchema.CreateAsync("SELECT 1;");
        await using var other = await PostgresTestSchema.CreateAsync("CREATE TABLE existing (id integer);");
        var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = target.Name }.ConnectionString;
        var dir = Directory.CreateTempSubdirectory("schemorph-pg-other-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "tables"));
            await File.WriteAllTextAsync(Path.Combine(dir, "tables", "orders.sql"), string.Format(statement, other.Name));
            var provider = new PostgresProvider();
            var ledger = new PostgresLedgerStore();

            foreach (var (operation, run) in new (string, Func<Task>)[]
                     {
                         ("compare_failed", () => DiffOperation.RunAsync(provider, ledger, dir, url, false)),
                         ("apply_failed", () => ApplyOperation.RunAsync(provider, ledger, new ApplyOperation.Request(dir, url))),
                     })
            {
                var refusal = await Assert.ThrowsAnyAsync<Exception>(run);
                var error = SchemorphError.ForException(operation, refusal, provider);

                Assert.Equal(operation, error.Code);
                Assert.Contains($"\"{other.Name}\"", error.Message);
                Assert.Contains($"\"{target.Name}\"", error.Message);
            }

            Assert.Equal(("existing", 0L), await StateAsync(other.Name));
            Assert.Equal((null, 0L), await StateAsync(target.Name));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The schema's tables, and how many indexes and constraints they carry.
    private static async Task<(string? Tables, long Parts)> StateAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSchema.ServerUrl);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT string_agg(tablename, ',' ORDER BY tablename) FROM pg_tables WHERE schemaname = $1),
                   (SELECT count(*) FROM pg_indexes WHERE schemaname = $1)
                   + (SELECT count(*) FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = $1 AND c.contype <> 'n')
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1));
    }
}
