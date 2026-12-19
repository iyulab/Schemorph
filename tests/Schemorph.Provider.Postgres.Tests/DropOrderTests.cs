using Npgsql;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>Tables dropped together are dropped in an order their foreign keys allow.</summary>
public sealed class DropOrderTests
{
    [SkippableTheory]
    [InlineData("CREATE TABLE a (id integer PRIMARY KEY); CREATE TABLE b (id integer PRIMARY KEY REFERENCES a); CREATE TABLE c (id integer REFERENCES b);")]
    [InlineData("CREATE TABLE a (id integer PRIMARY KEY, b integer); CREATE TABLE b (id integer PRIMARY KEY REFERENCES a, c integer REFERENCES b);" +
                "ALTER TABLE a ADD FOREIGN KEY (b) REFERENCES b;")]
    public async Task Tables_that_reference_each_other_are_dropped_together(string tables)
    {
        await using var live = await PostgresTestSchema.CreateAsync(tables);
        var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = live.Name }.ConnectionString;
        var dir = Directory.CreateTempSubdirectory("schemorph-drop-").FullName;
        try
        {
            var request = new ApplyOperation.Request(dir, url, AllowDestructive: true);

            var outcome = await ApplyOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), request);

            Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
            Assert.Empty(await CatalogReader.ReadTablesAsync(url, live.Name));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
