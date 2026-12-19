using Npgsql;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>What a view, a trigger or another routine calls is defined before it, whatever the names are.</summary>
public sealed class CalledRoutineOrderTests
{
    private const string Calls = "CREATE FUNCTION zz(i integer) RETURNS integer LANGUAGE sql AS 'SELECT i + 1'";

    [SkippableTheory]
    [InlineData("views/av", "CREATE VIEW av AS SELECT zz(id) AS x FROM a", Calls)]
    [InlineData("functions/aa", "CREATE FUNCTION aa() RETURNS integer LANGUAGE sql BEGIN ATOMIC SELECT zz(1); END", Calls)]
    [InlineData("triggers/a.t", "CREATE TRIGGER t BEFORE INSERT ON a FOR EACH ROW EXECUTE FUNCTION zz()",
        "CREATE FUNCTION zz() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN new; END'")]
    // The overload that reads the view is not the one it calls.
    [InlineData("views/av", "CREATE VIEW av AS SELECT zz(id) AS x FROM a", Calls,
        "CREATE FUNCTION zz() RETURNS bigint LANGUAGE sql BEGIN ATOMIC SELECT count(*) FROM av; END")]
    public async Task An_empty_schema_takes_the_files_in_one_apply(string file, string caller, string routine, string? overload = null)
    {
        await using var live = await PostgresTestSchema.CreateAsync("SELECT 1;");
        var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = live.Name }.ConnectionString;
        var dir = Directory.CreateTempSubdirectory("schemorph-calls-").FullName;
        try
        {
            foreach (var (path, sql) in new[] { ("tables/a", "CREATE TABLE a (id integer PRIMARY KEY)"), (file, caller), ("functions/zz", routine), ("functions/zz0", overload ?? "") })
            {
                if (sql.Length == 0) continue;
                Directory.CreateDirectory(Path.Combine(dir, Path.GetDirectoryName(path)!));
                await File.WriteAllTextAsync(Path.Combine(dir, path + ".sql"), sql + ";");
            }

            var outcome = await ApplyOperation.RunAsync(
                new PostgresProvider(), new PostgresLedgerStore(), new ApplyOperation.Request(dir, url));

            Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
            Assert.Empty((await DiffOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), dir, url, allowDestructive: true)).Plan!.Actions);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
