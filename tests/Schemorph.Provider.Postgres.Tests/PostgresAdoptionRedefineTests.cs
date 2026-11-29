using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Planning;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// Adopting a database whose view and function already match their files: PostgreSQL keeps no verbatim
/// text to compare against, so the first apply re-runs each <c>CREATE OR REPLACE</c> once (changing
/// nothing), and every plan after that is empty.
/// </summary>
public sealed class PostgresAdoptionRedefineTests : IAsyncLifetime
{
    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    private const string Table = "CREATE TABLE t (id integer NOT NULL, CONSTRAINT pk_t PRIMARY KEY (id));";
    private const string View = "CREATE VIEW v AS SELECT id FROM t;";
    private const string Function = "CREATE FUNCTION f(x integer) RETURNS integer LANGUAGE sql AS $$ SELECT x + 1 $$;";

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync("SELECT 1;");
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = _live.Name }
            .ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-adopt-" + Guid.NewGuid().ToString("n")[..8]);
        foreach (var kind in new[] { "tables", "views", "functions" })
            Directory.CreateDirectory(Path.Combine(_dir, kind));
    }

    public async Task DisposeAsync()
    {
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<Plan> DiffAsync()
    {
        var diff = await DiffOperation.RunAsync(_provider, _ledger, _dir, _url, allowDestructive: false);
        Assert.True(diff.Success, string.Join("; ", diff.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return diff.Plan!;
    }

    [SkippableFact]
    public async Task A_matching_view_and_function_are_redefined_once_on_adoption_and_never_again()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        // The database was built by hand, with the very statements the files hold.
        await PostgresTestSchema.ExecuteAsync($"SET search_path TO \"{_live.Name}\"; {Table} {View} {Function}");
        await File.WriteAllTextAsync(Path.Combine(_dir, "tables", "t.sql"), Table);
        await File.WriteAllTextAsync(Path.Combine(_dir, "views", "v.sql"), View);
        await File.WriteAllTextAsync(Path.Combine(_dir, "functions", "f.sql"), Function);

        var first = await DiffAsync();
        Assert.Equal(["f", "v"], first.Actions.Select(a => a.ObjectName).Order().ToArray());
        Assert.All(first.Actions, a => Assert.Equal(PlanOperation.Redefine, a.Operation));

        var outcome = await ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(_dir, _url));
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));

        Assert.Empty((await DiffAsync()).Actions);
    }
}
