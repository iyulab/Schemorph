using Npgsql;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// Two applies on one schema at the same time: a run-once script runs once. The second apply starts while the
/// first is inside the script, so without a lock over the whole apply it has already read a history that does
/// not hold the script yet, and runs it again.
/// </summary>
public sealed class PostgresConcurrentApplyTests : IAsyncLifetime
{
    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    private string SchemaDir => Path.Combine(_dir, "schema");
    private string MigrationsDir => Path.Combine(_dir, "migrations");

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync("""
            CREATE TABLE "Prices" ("Id" integer NOT NULL, "Amount" integer NOT NULL, CONSTRAINT "PK_Prices" PRIMARY KEY ("Id"));
            INSERT INTO "Prices" VALUES (1, 100);
            """);
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-concurrent-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(SchemaDir);
        Directory.CreateDirectory(MigrationsDir);
        await File.WriteAllTextAsync(Path.Combine(SchemaDir, "Prices.sql"), $"""
            CREATE TABLE "{_live.Name}"."Prices" ("Id" integer NOT NULL, "Amount" integer NOT NULL, CONSTRAINT "PK_Prices" PRIMARY KEY ("Id"));
            """);
        await File.WriteAllTextAsync(Path.Combine(MigrationsDir, "V0001__double.sql"), """
            UPDATE "Prices" SET "Amount" = "Amount" * 2 WHERE "Id" = 1;
            SELECT pg_sleep(4);
            """);
    }

    public async Task DisposeAsync()
    {
        if (_live is not null) await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ApplyOperation.Request Request(TimeSpan? lockTimeout = null) =>
        new(SchemaDir, _url, MigrationsDir: MigrationsDir, LockTimeout: lockTimeout);

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private async Task UntilTheScriptRunsAsync()
    {
        for (var i = 0; i < 300; i++)
        {
            if (await ScalarAsync<long>(
                    "SELECT count(*) FROM pg_stat_activity WHERE wait_event = 'PgSleep' AND datname = current_database()") > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail("The first apply never reached its script.");
    }

    [SkippableFact]
    public async Task A_run_once_script_runs_once_when_two_applies_overlap()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var first = ApplyOperation.RunAsync(_provider, _ledger, Request());
        await UntilTheScriptRunsAsync();
        var second = await ApplyOperation.RunAsync(_provider, _ledger, Request());
        Assert.True((await first).Success);
        Assert.True(second.Success, string.Join("; ", second.Errors.Select(e => e.Text)));

        Assert.Equal(200, await ScalarAsync<int>("""SELECT "Amount" FROM "Prices" """));
        Assert.Equal(["V0001__double.sql"], (await first).Migrations!.Applied);
        Assert.Empty(second.Migrations!.Applied);
        Assert.True((await ApplyOperation.RunAsync(_provider, _ledger, Request())).Success);
    }

    [SkippableFact]
    public async Task The_lock_timeout_bounds_the_wait_for_the_other_apply()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        await using (await _provider.AcquireApplyLockAsync(_url))
        {
            var outcome = await ApplyOperation.RunAsync(_provider, _ledger, Request(TimeSpan.FromMilliseconds(300)));

            Assert.Equal(ApplyOperation.FailureStage.InProgress, outcome.Stage);
            Assert.Equal(100, await ScalarAsync<int>("""SELECT "Amount" FROM "Prices" """));
        }
        Assert.True((await ApplyOperation.RunAsync(_provider, _ledger, Request(TimeSpan.FromMilliseconds(300)))).Success);
    }

    [SkippableFact]
    public async Task Another_schema_of_the_same_database_is_not_held_up()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var elsewhere = new NpgsqlConnectionStringBuilder(_url) { SearchPath = _live.Name + "_other" }.ConnectionString;
        await using var held = await _provider.AcquireApplyLockAsync(_url);
        await using var other = await _provider.AcquireApplyLockAsync(elsewhere, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>A snapshot kept by the idle connection would hold up every concurrent index build in the database.</summary>
    [SkippableFact]
    public async Task The_connection_that_holds_the_lock_keeps_no_snapshot()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var named = new NpgsqlConnectionStringBuilder(_url) { ApplicationName = _live.Name }.ConnectionString;
        await using var held = await _provider.AcquireApplyLockAsync(named);

        Assert.Equal("idle in transaction, snapshot: none", await ScalarAsync<string>(
            $"SELECT state || ', snapshot: ' || coalesce(backend_xmin::text, 'none') FROM pg_stat_activity WHERE application_name = '{_live.Name}'"));
    }

    /// <summary>
    /// The online stage builds its index concurrently, and that build waits for every snapshot older than itself: an
    /// apply that waited for the lock inside the server would be one, and the two would wait for each other.
    /// </summary>
    [SkippableFact]
    public async Task An_apply_that_waits_does_not_hold_up_the_online_stage_of_the_one_it_waits_for()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        await File.AppendAllTextAsync(Path.Combine(SchemaDir, "Prices.sql"),
            $"""{Environment.NewLine}CREATE INDEX "IX_Prices_Amount" ON "{_live.Name}"."Prices" ("Amount");""");
        var waited = false;

        var first = ApplyOperation.RunAsync(_provider, _ledger, Request() with { Online = true });
        await UntilTheScriptRunsAsync();
        var second = ApplyOperation.RunAsync(_provider, _ledger, Request() with { Online = true }, onWaiting: () => waited = true);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(waited);
        Assert.True((await first).Success, string.Join("; ", (await first).Errors.Select(e => e.Text)));
        Assert.Single((await first).Online!.Completed);
        Assert.True((await second).Success, string.Join("; ", (await second).Errors.Select(e => e.Text)));
        Assert.Null((await second).Online);
    }
}
