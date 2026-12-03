using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// A function whose file changes its return type, or a parameter's name, on the same argument types: the engine refuses the
/// <c>CREATE OR REPLACE</c>, and Schemorph does not turn that into a drop and a create. The apply stops with the engine's own
/// error, everything this apply already did goes back with it (a table change in the same apply included), and dropping the
/// function by hand is the way through - the next apply creates it fresh. A different argument list is a new overload, not
/// this case.
/// </summary>
public sealed class RoutineShapeChangeTests : IAsyncLifetime
{
    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    private const string Table = "CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL);";
    private const string Function = """
        CREATE FUNCTION order_qty(order_id int) RETURNS int LANGUAGE sql STABLE
        AS $$ SELECT qty FROM orders WHERE id = order_id $$;
        """;

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync("");
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-shape-" + Guid.NewGuid().ToString("n")[..8]);
        foreach (var kind in new[] { "tables", "functions" }) Directory.CreateDirectory(Path.Combine(_dir, kind));
        await WriteAsync(Table, Function);
        var first = await ApplyAsync();
        Assert.True(first.Success, Describe(first));
    }

    public async Task DisposeAsync()
    {
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task WriteAsync(string table, string function)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "tables", "orders.sql"), table);
        await File.WriteAllTextAsync(Path.Combine(_dir, "functions", "order_qty.sql"), function);
    }

    private Task<ApplyOperation.Outcome> ApplyAsync()
        => ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(_dir, _url));

    private static string Describe(ApplyOperation.Outcome outcome)
        => string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}"));

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        return (T?)await new NpgsqlCommand(sql, connection).ExecuteScalarAsync();
    }

    private Task<string?> ResultTypeAsync()
        => ScalarAsync<string>($"""
            SELECT pg_get_function_result(p.oid) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = '{_live.Name}' AND p.proname = 'order_qty'
            """);

    private async Task<bool> ColumnExistsAsync(string column)
        => await ScalarAsync<long>($"""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = '{_live.Name}' AND table_name = 'orders' AND column_name = '{column}'
            """) == 1;

    public static TheoryData<string, string> ShapeChanges => new()
    {
        {
            "return type",
            """
            CREATE FUNCTION order_qty(order_id int) RETURNS bigint LANGUAGE sql STABLE
            AS $$ SELECT qty::bigint FROM orders WHERE id = order_id $$;
            """
        },
        {
            "parameter name",
            """
            CREATE FUNCTION order_qty(id_of_order int) RETURNS int LANGUAGE sql STABLE
            AS $$ SELECT qty FROM orders WHERE id = id_of_order $$;
            """
        },
    };

    [SkippableTheory]
    [MemberData(nameof(ShapeChanges))]
    public async Task A_shape_change_stops_the_apply_with_the_engines_error_and_takes_the_whole_apply_back(
        string change, string changedFunction)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        _ = change;

        // The same apply also adds a column, so "the whole apply goes back" is visible.
        await WriteAsync("CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL, note text);", changedFunction);

        var failed = await ApplyAsync();

        Assert.False(failed.Success);
        Assert.Equal(ApplyOperation.FailureStage.Redefine, failed.Stage);
        Assert.Equal(ApplyOperation.Durability.RolledBack, failed.Durability);
        // The engine's own refusal, passed on as it is: its SQLSTATE (42P13 invalid_function_definition) and its message.
        Assert.Equal(new EngineErrorInfo("42P13", Translated: false), failed.Engine);
        var error = Assert.Single(failed.Errors);
        Assert.Equal("redefine_execution_failed", error.Code);
        Assert.Contains("cannot change", error.Text);
        Assert.False(await ColumnExistsAsync("note"));         // the table change went back with it
        Assert.Equal("integer", await ResultTypeAsync());      // and the function is the old one

        // The documented way through: drop it by hand, apply again - the file lands as a fresh create.
        await PostgresTestSchema.ExecuteAsync($"""DROP FUNCTION "{_live.Name}".order_qty(int);""");
        var retried = await ApplyAsync();
        Assert.True(retried.Success, Describe(retried));
        Assert.True(await ColumnExistsAsync("note"));
    }
}
