using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Planning;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// Three documented behaviours of one apply, held against a live database:
/// <list type="bullet">
/// <item>the stages run in a fixed order - the declarative publish, then re-definitions, then versioned migrations - so a migration
/// can read a column the same apply added and a view the same apply defined over it;</item>
/// <item>rolling back is putting the old files back: the reverse plan is gated, it restores the shape and not the rows, and a migration
/// that already ran stays run;</item>
/// <item>a view no file declares that reads a declared view which must be re-created is dropped by the plan, and the apply converges.</item>
/// </list>
/// </summary>
public sealed class StageOrderAndRollbackTests : IAsyncLifetime
{
    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private string _migrations = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync("");
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-order-" + Guid.NewGuid().ToString("n")[..8]);
        _migrations = Path.Combine(_dir, "migrations");
        foreach (var kind in new[] { "tables", "views", "migrations" }) Directory.CreateDirectory(Path.Combine(_dir, kind));
    }

    public async Task DisposeAsync()
    {
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private Task TableAsync(string sql) => File.WriteAllTextAsync(Path.Combine(_dir, "tables", "orders.sql"), sql);

    private Task ViewAsync(string name, string? sql)
    {
        var path = Path.Combine(_dir, "views", name + ".sql");
        if (sql is null) { File.Delete(path); return Task.CompletedTask; }
        return File.WriteAllTextAsync(path, sql);
    }

    private Task MigrationAsync(string name, string sql) => File.WriteAllTextAsync(Path.Combine(_migrations, name), sql);

    private async Task<Plan> DiffAsync(bool allowDestructive = false)
    {
        var diff = await DiffOperation.RunAsync(_provider, _ledger, _dir, _url, allowDestructive, migrationsDir: _migrations);
        Assert.True(diff.Success, string.Join("; ", diff.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return diff.Plan!;
    }

    private async Task ApplyAsync(bool allowDestructive = false)
    {
        var outcome = await ApplyOperation.RunAsync(_provider, _ledger,
            new ApplyOperation.Request(_dir, _url, MigrationsDir: _migrations, AllowDestructive: allowDestructive));
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
    }

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        var value = await new NpgsqlCommand(sql, connection).ExecuteScalarAsync();
        return value is DBNull ? default : (T?)value;
    }

    private async Task<long> ColumnCountAsync(string table, string column)
        => (await ScalarAsync<long>($"""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = '{_live.Name}' AND table_name = '{table}' AND column_name = '{column}'
            """));

    private async Task<long> ViewCountAsync(string view)
        => (await ScalarAsync<long>($"""
            SELECT count(*) FROM information_schema.views WHERE table_schema = '{_live.Name}' AND table_name = '{view}'
            """));

    [SkippableFact]
    public async Task A_migration_reads_the_column_and_the_view_the_same_apply_made()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        await TableAsync("""
            CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL, priority int);
            CREATE TABLE order_audit (urgent bigint NOT NULL);
            """);
        await ViewAsync("urgent_orders", "CREATE VIEW urgent_orders AS SELECT id FROM orders WHERE priority > 5;");
        // Runs only if the declarative stage (orders.priority, order_audit) and the re-definition (urgent_orders) ran first.
        await MigrationAsync("V1__seed.sql", """
            INSERT INTO orders (id, qty, priority) VALUES (1, 1, 9), (2, 1, 1);
            INSERT INTO order_audit (urgent) SELECT count(*) FROM urgent_orders;
            """);

        await ApplyAsync();

        Assert.Equal(1L, await ScalarAsync<long>("SELECT urgent FROM order_audit"));
        Assert.Empty((await DiffAsync()).Actions);
    }

    [SkippableFact]
    public async Task Putting_the_old_files_back_restores_the_shape_not_the_rows_and_leaves_a_migration_run()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        const string v1 = "CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL);";
        await TableAsync(v1);
        await ApplyAsync();

        // v2: a column, and a migration that fills it.
        await TableAsync("CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL, note text);");
        await MigrationAsync("V1__notes.sql", "INSERT INTO orders (id, qty, note) VALUES (1, 1, 'keep me');");
        await ApplyAsync();

        // The rollback: v1 again. The migration file stays - it is an event in the ledger, not part of the shape.
        await TableAsync(v1);

        var gated = await DiffAsync();
        Assert.False(gated.HasDestructiveChanges);   // the reverse plan comes back gated: the drop is withheld...
        Assert.Contains(gated.Excluded, e => e.ObjectName.Contains("orders"));
        Assert.Empty(gated.Actions);
        await ApplyAsync();
        Assert.Equal(1L, await ColumnCountAsync("orders", "note"));   // ...and an apply without the flag keeps the column

        var allowed = await DiffAsync(allowDestructive: true);
        Assert.True(allowed.HasDestructiveChanges);
        await ApplyAsync(allowDestructive: true);

        Assert.Equal(0L, await ColumnCountAsync("orders", "note"));   // the shape is back
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM orders"));   // the migration's row was not un-run
        var migrations = await _ledger.ReadAsync(_url, "migration");
        Assert.Contains(migrations, e => e.ObjectName.Contains("V1") && e.Succeeded);   // and the ledger still says it ran

        // Putting v2 back brings the column back empty: the rollback did not keep the value anywhere, and the migration does not run again.
        await TableAsync("CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL, note text);");
        await ApplyAsync();
        Assert.Equal(1L, await ColumnCountAsync("orders", "note"));
        Assert.Null(await ScalarAsync<string>("SELECT note FROM orders WHERE id = 1"));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM orders"));
    }

    [SkippableFact]
    public async Task A_view_no_file_declares_that_reads_a_re_created_view_is_dropped_and_the_apply_converges()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        await TableAsync("CREATE TABLE orders (id int PRIMARY KEY, qty int NOT NULL, priority int);");
        await ViewAsync("order_view", "CREATE VIEW order_view AS SELECT id, qty FROM orders;");
        await ApplyAsync();
        // Made by hand, not declared, reading the declared view.
        await PostgresTestSchema.ExecuteAsync($"""CREATE VIEW "{_live.Name}".hand_made AS SELECT id FROM "{_live.Name}".order_view;""");

        // A column inserted in the middle: CREATE OR REPLACE VIEW cannot express it, so the view is dropped and re-created.
        await ViewAsync("order_view", "CREATE VIEW order_view AS SELECT id, priority, qty FROM orders;");
        await ApplyAsync(allowDestructive: true);

        Assert.Equal(1L, await ViewCountAsync("order_view"));
        Assert.Equal(0L, await ViewCountAsync("hand_made"));
        Assert.Equal(1L, await ColumnCountAsync("order_view", "priority"));
        Assert.Empty((await DiffAsync(allowDestructive: true)).Actions);
    }
}
