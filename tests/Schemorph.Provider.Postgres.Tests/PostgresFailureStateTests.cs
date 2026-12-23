using Npgsql;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// What a failed apply leaves in a PostgreSQL database - the claims of <c>docs/failure-semantics.md</c> for
/// <c>atomicity: "transactional"</c> and for the online stage that runs after the commit. Read from the catalog
/// and the history, not from the outcome's own account.
/// </summary>
public sealed class PostgresFailureStateTests : IAsyncLifetime
{
    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    private const string Items = "CREATE TABLE items (id int PRIMARY KEY, code int NOT NULL);";

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync("");
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl ?? "Host=unset") { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-fail-" + Guid.NewGuid().ToString("n")[..8]);
        foreach (var kind in new[] { "tables", "views", "migrations", "pre" }) Directory.CreateDirectory(Path.Combine(_dir, kind));
    }

    public async Task DisposeAsync()
    {
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Write(string relative, string sql) => File.WriteAllText(Path.Combine(_dir, relative), sql);

    private Task<ApplyOperation.Outcome> ApplyAsync(bool online = false, string? expected = null, TimeSpan? lockTimeout = null,
        CancellationToken cancellationToken = default) =>
        ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(_dir, _url, MigrationsDir: Path.Combine(_dir, "migrations"),
            PreDir: Path.Combine(_dir, "pre"), ExpectedPlanHash: expected, LockTimeout: lockTimeout, Online: online), cancellationToken: cancellationToken);

    private async Task ApplyCleanlyAsync(bool online = false)
    {
        var outcome = await ApplyAsync(online);
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ListAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql.Replace("@s", $"'{_live.Name}'"), connection);
        return await command.ExecuteScalarAsync() as string ?? "";
    }

    /// <summary>Every table, view, column and row there is to see, the history table apart.</summary>
    private async Task<string> ShapeAsync() => await ListAsync("""
        SELECT string_agg(table_name || '.' || column_name, ' ' ORDER BY table_name, ordinal_position)
        FROM information_schema.columns WHERE table_schema = @s AND table_name NOT ILIKE '%schemorph%'
        """);

    private Task<string> IndexesAsync() => ListAsync("""
        SELECT string_agg(c.relname || CASE WHEN i.indisvalid THEN '' ELSE ' invalid' END, ', ' ORDER BY c.relname)
        FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = @s AND c.relname LIKE 'ix_%'
        """);

    private async Task<string[]> RowsAsync()
    {
        var rows = new List<string>();
        foreach (var kind in new[] { "pre", "declarative", "redefine", "migration" })
            rows.AddRange((await _ledger.ReadAsync(_url, kind)).Select(e => $"{kind} {(e.Succeeded ? "ok" : "failed")}"));
        return rows.ToArray();
    }

    [SkippableTheory]
    [InlineData("pre")]
    [InlineData("publish")]
    [InlineData("redefine")]
    [InlineData("migration")]
    public async Task Whichever_stage_fails_the_database_is_as_it_was_and_only_the_failure_is_recorded(string stage)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        await ExecuteAsync(Items + "INSERT INTO items VALUES (1, 0), (2, 0);");
        var before = await ShapeAsync();

        // Work in every stage, with one statement refused in the stage under test.
        void Files(string? broken)
        {
            Write("pre/V1__rename.sql", "ALTER TABLE items RENAME COLUMN code TO number;");
            Write("pre/V2__more.sql", broken == "pre" ? "SELECT 1 / 0;" : "SELECT 1;");
            Write("tables/items.sql", "CREATE TABLE early (id int PRIMARY KEY); CREATE TABLE items (id int PRIMARY KEY, number int NOT NULL, note text"
                + (broken == "publish" ? ", CONSTRAINT uq_items_number UNIQUE (number));" : ");"));
            Write("views/a_first.sql", "CREATE VIEW a_first AS SELECT id, note FROM items;");
            Write("views/b_second.sql", $"CREATE VIEW b_second AS SELECT 1 / {(broken == "redefine" ? "number" : "id")} AS share FROM items;");
            Write("migrations/V1__one.sql", "INSERT INTO items (id, number) VALUES (3, 3);");
            Write("migrations/V2__two.sql", broken == "migration" ? "INSERT INTO items (id, number) VALUES (3, 3);" : "SELECT 1;");
        }
        Files(stage);
        var failed = await ApplyAsync();

        Assert.False(failed.Success);
        Assert.Equal(stage switch
        {
            "pre" => ApplyOperation.FailureStage.PreStage, "publish" => ApplyOperation.FailureStage.Publish,
            "redefine" => ApplyOperation.FailureStage.Redefine, _ => ApplyOperation.FailureStage.Migration,
        }, failed.Stage);
        Assert.Equal(before, await ShapeAsync());
        Assert.Equal("2", await ListAsync("SELECT count(*)::text FROM items"));
        Assert.Equal(new[] { (stage == "publish" ? "declarative" : stage) + " failed" }, await RowsAsync());

        Files(null);
        await ApplyCleanlyAsync();
        Assert.Equal("a_first.id a_first.note b_second.share early.id items.id items.number items.note", await ShapeAsync());
        Assert.Equal("3", await ListAsync("SELECT count(*)::text FROM items"));
    }

    [SkippableTheory]
    [InlineData("unparseable")]
    [InlineData("cycle")]
    [InlineData("mismatch")]
    public async Task A_failure_before_anything_runs_leaves_no_trace_not_even_the_history_table(string cause)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        Write("tables/items.sql", cause == "unparseable" ? "CREATE TABLE items (id int,,);" : Items);
        if (cause == "cycle")
        {
            Write("views/one.sql", "CREATE VIEW one AS SELECT id FROM two;");
            Write("views/two.sql", "CREATE VIEW two AS SELECT id FROM one;");
        }

        var failed = false;
        try { failed = !(await ApplyAsync(expected: cause == "mismatch" ? new string('0', 64) : null)).Success; }
        catch (Core.Redefine.RedefineException) { failed = true; }

        Assert.True(failed);
        Assert.Equal("", await ListAsync("SELECT string_agg(tablename, ' ') FROM pg_tables WHERE schemaname = @s"));
    }

    [SkippableFact]
    public async Task A_refused_plan_for_a_schema_that_does_not_exist_leaves_that_schema_empty()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        await ExecuteAsync($"DROP SCHEMA \"{_live.Name}\" CASCADE;");
        Write("tables/items.sql", Items);

        Assert.Equal(ApplyOperation.FailureStage.PlanMismatch, (await ApplyAsync(expected: new string('0', 64))).Stage);

        Assert.Equal(_live.Name, await ListAsync("SELECT nspname::text FROM pg_namespace WHERE nspname = @s"));
        Assert.Equal("", await ListAsync("SELECT string_agg(tablename, ' ') FROM pg_tables WHERE schemaname = @s"));
    }

    [SkippableFact]
    public async Task A_concurrent_build_that_times_out_behind_an_open_write_leaves_an_invalid_index_the_next_apply_rebuilds()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        await ExecuteAsync(Items + "INSERT INTO items VALUES (1, 1);");
        Write("tables/items.sql", Items + " CREATE INDEX ix_items_code ON items (code);");

        // An uncommitted write does not refuse the build its table lock; the build makes the index, then waits for the writer.
        await using var writer = new NpgsqlConnection(_url);
        await writer.OpenAsync();
        await using var open = await writer.BeginTransactionAsync();
        await using (var write = new NpgsqlCommand("UPDATE items SET code = 2", writer, open)) await write.ExecuteNonQueryAsync();

        var failed = await ApplyAsync(online: true, lockTimeout: TimeSpan.FromMilliseconds(600));
        Assert.Equal((ApplyOperation.FailureStage.Online, "55P03"), (failed.Stage, failed.Engine?.Code));
        Assert.Equal("ix_items_code invalid", await IndexesAsync());

        await open.RollbackAsync();
        await ApplyCleanlyAsync(online: true);
        Assert.Equal("ix_items_code", await IndexesAsync());
    }

    [SkippableFact]
    public async Task A_run_cancelled_in_the_online_stage_keeps_what_was_built_unrecorded_and_the_next_apply_does_the_rest()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        const string other = "CREATE TABLE other (id int PRIMARY KEY, code int NOT NULL);";
        await ExecuteAsync(Items + other);
        Write("tables/items.sql", Items + " CREATE INDEX ix_items_code ON items (code);");
        Write("tables/other.sql", other + " CREATE INDEX ix_other_code ON other (code);");

        // The second build waits behind a table lock; by then the first has committed.
        await using var holder = new NpgsqlConnection(_url);
        await holder.OpenAsync();
        await using var held = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("LOCK TABLE other IN SHARE ROW EXCLUSIVE MODE", holder, held)) await hold.ExecuteNonQueryAsync();

        using var cancel = new CancellationTokenSource();
        var run = ApplyAsync(online: true, cancellationToken: cancel.Token);
        for (var i = 0; i < 300 && !run.IsCompleted && await IndexesAsync() != "ix_items_code"; i++) await Task.Delay(100);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal("ix_items_code", await IndexesAsync());
        Assert.DoesNotContain(await _ledger.ReadAsync(_url, "declarative"), e => e.Operation == "Online");

        await held.RollbackAsync();
        await ApplyCleanlyAsync(online: true);
        Assert.Equal("ix_items_code, ix_other_code", await IndexesAsync());
        Assert.Single(await _ledger.ReadAsync(_url, "declarative"), e => e.Operation == "Online");
    }
}
