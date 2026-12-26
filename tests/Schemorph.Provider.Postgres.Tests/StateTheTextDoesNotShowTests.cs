using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// What a table is beyond its columns, constraints and indexes: a column's collation, whether the table is logged,
/// whether its triggers fire and its foreign keys are kept. Each was read by nothing, so a file could declare it and the
/// apply reported success without it, and a database that had lost it was reported to match.
/// </summary>
public sealed class StateTheTextDoesNotShowTests : IAsyncLifetime
{
    private const string Function =
        "CREATE FUNCTION stamp() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN NEW.note := 'stamped'; RETURN NEW; END $$;";

    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    public async Task InitializeAsync()
    {
        if (PostgresTestSchema.ServerUrl is null) return;
        _live = await PostgresTestSchema.CreateAsync("SELECT 1");
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl) { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-state-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public async Task DisposeAsync()
    {
        if (_live is null) return;
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Declare(string file, string sql)
    {
        SkipWithoutServer();
        File.WriteAllText(Path.Combine(_dir, file), sql);
    }

    private Task RunAsync(string sql)
    {
        SkipWithoutServer();
        return PostgresTestSchema.ExecuteAsync($"SET search_path TO \"{_live.Name}\"; {sql}");
    }

    /// <summary>For what only a superuser may do to a table: switch off the triggers that keep a foreign key.</summary>
    private Task RunAsSuperuserAsync(string sql)
        => PostgresTestSchema.ExecuteAsSuperuserAsync($"SET search_path TO \"{_live.Name}\"; {sql}");

    // Not in InitializeAsync: a skip raised there fails the test.
    private static void SkipWithoutServer()
        => Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

    private async Task<string> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }

    private async Task<ApplyOperation.Outcome> ApplyAsync(bool online = false)
    {
        var outcome = await ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(_dir, _url, Online: online));
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return outcome;
    }

    private async Task<IReadOnlyList<string>> RedefinedAsync() => (await ApplyAsync()).Redefines?.Redefined ?? [];

    private async Task<CompareResult> CompareAsync()
        => await _provider.CompareAsync(new CompareRequest(await _provider.LoadDesiredStateAsync(_dir), _url));

    private async Task AssertInSyncAsync()
    {
        Assert.Empty((await CompareAsync()).Changes);
        Assert.Empty((await ApplyAsync()).Applied);
    }

    private Task<string> CollationAsync(string column) => ScalarAsync(
        $"SELECT attcollation::regcollation::text FROM pg_attribute WHERE attrelid = 'a'::regclass AND attname = '{column}'");

    private Task<string> PersistenceAsync(string table)
        => ScalarAsync($"SELECT relpersistence::text FROM pg_class WHERE oid = '{table}'::regclass");

    private Task<string> InspectedAsync(string path) => Task.Run(async () =>
        (await _provider.InspectAsync(new InspectRequest(_url))).Files.Single(f => f.RelativePath.EndsWith(path, StringComparison.Ordinal)).Content);

    [SkippableFact]
    public async Task A_declared_collation_is_applied_changed_and_taken_off_again()
    {
        Declare("a.sql", "CREATE TABLE a (id int PRIMARY KEY, code text COLLATE \"C\", name text); CREATE UNIQUE INDEX ix ON a (code);");
        await ApplyAsync();
        Assert.Equal("\"C\"", await CollationAsync("code"));
        Assert.Contains("\"code\" text COLLATE \"C\"", await InspectedAsync(".a.sql"));
        await AssertInSyncAsync();

        await RunAsync("INSERT INTO a VALUES (1, 'b', 'n')");
        Declare("a.sql", "CREATE TABLE a (id int PRIMARY KEY, code text, name text COLLATE \"POSIX\", added varchar(9) COLLATE \"C\" NOT NULL DEFAULT 'x'); CREATE UNIQUE INDEX ix ON a (code);");
        await ApplyAsync();
        Assert.Equal("\"default\"", await CollationAsync("code"));
        Assert.Equal("\"POSIX\"", await CollationAsync("name"));
        Assert.Equal("\"C\"", await CollationAsync("added"));
        Assert.Equal("b", await ScalarAsync("SELECT code FROM a"));
        await AssertInSyncAsync();
    }

    [SkippableFact]
    public async Task A_collation_of_the_target_schema_reads_the_same_on_both_sides()
    {
        await RunAsync("CREATE COLLATION folded (provider = icu, locale = 'und-u-ks-level2', deterministic = false)");
        Declare("a.sql", $"CREATE TABLE a (id int PRIMARY KEY, code text COLLATE \"{_live.Name}\".folded UNIQUE, other text COLLATE folded);");
        await ApplyAsync();
        await AssertInSyncAsync();
        await RunAsync("INSERT INTO a VALUES (1, 'X')");
        await Assert.ThrowsAsync<PostgresException>(() => RunAsync("INSERT INTO a VALUES (2, 'x')"));
    }

    [SkippableFact]
    public async Task A_view_that_reads_a_column_whose_collation_changes_is_made_again()
    {
        Declare("a.sql", "CREATE TABLE a (id int PRIMARY KEY, code text);");
        Declare("v.sql", "CREATE VIEW v AS SELECT code FROM a;");
        await ApplyAsync();
        Declare("a.sql", "CREATE TABLE a (id int PRIMARY KEY, code text COLLATE \"C\");");
        await ApplyAsync();
        Assert.Equal("\"C\"", await ScalarAsync("SELECT attcollation::regcollation::text FROM pg_attribute WHERE attrelid = 'v'::regclass"));
        await AssertInSyncAsync();
    }

    [SkippableFact]
    public async Task Tables_become_unlogged_and_logged_in_the_order_their_keys_allow()
    {
        string Tables(string kind) =>
            $"CREATE {kind} TABLE a (id int PRIMARY KEY); CREATE {kind} TABLE b (id int PRIMARY KEY REFERENCES a, up int REFERENCES b); " +
            $"CREATE {kind} TABLE c (id int PRIMARY KEY REFERENCES b);";

        Declare("t.sql", Tables("UNLOGGED"));
        await ApplyAsync();
        Assert.Equal("u", await PersistenceAsync("b"));
        Assert.StartsWith("CREATE UNLOGGED TABLE", await InspectedAsync(".b.sql"));
        await AssertInSyncAsync();
        await RunAsync("INSERT INTO a VALUES (1); INSERT INTO b VALUES (1, 1); INSERT INTO c VALUES (1)");

        Declare("t.sql", Tables(""));
        Assert.Equal(3, (await CompareAsync()).Messages.Count(m => m.Code == "SCHEMORPH110"));   // the table is rewritten
        await ApplyAsync();
        foreach (var table in (string[])["a", "b", "c"]) Assert.Equal("p", await PersistenceAsync(table));
        await AssertInSyncAsync();

        Declare("t.sql", Tables("UNLOGGED"));
        await ApplyAsync();
        foreach (var table in (string[])["a", "b", "c"]) Assert.Equal("u", await PersistenceAsync(table));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM c"));
        await AssertInSyncAsync();
    }

    [SkippableFact]
    public async Task A_partition_is_logged_or_not_on_its_own()
    {
        Declare("t.sql", "CREATE TABLE p (id int) PARTITION BY RANGE (id); CREATE UNLOGGED TABLE p1 PARTITION OF p FOR VALUES FROM (0) TO (9);");
        await ApplyAsync();
        Assert.Equal("u", await PersistenceAsync("p1"));
        await AssertInSyncAsync();
        await RunAsync("ALTER TABLE p1 SET LOGGED");
        Assert.Equal("p1", Assert.Single((await CompareAsync()).Changes).ObjectName);
        await ApplyAsync();
        Assert.Equal("u", await PersistenceAsync("p1"));
    }

    [SkippableTheory]
    [InlineData("ALTER TABLE a DISABLE TRIGGER tr", "a")]
    [InlineData("ALTER TABLE p DISABLE TRIGGER tr", "p")]
    [InlineData("ALTER TABLE p1 DISABLE TRIGGER tr", "p")]   // the partition's own copy
    public async Task A_declared_trigger_that_was_switched_off_is_not_in_sync(string off, string table)
    {
        Declare("t.sql", "CREATE TABLE a (id int, note text); CREATE TABLE p (id int, note text) PARTITION BY RANGE (id); CREATE TABLE p1 PARTITION OF p FOR VALUES FROM (0) TO (9);");
        Declare("f.sql", Function);
        Declare("ta.sql", "CREATE TRIGGER tr BEFORE INSERT ON a FOR EACH ROW EXECUTE FUNCTION stamp();");
        Declare("tp.sql", "CREATE TRIGGER tr BEFORE INSERT ON p FOR EACH ROW EXECUTE FUNCTION stamp();");
        await ApplyAsync();
        Assert.Empty(await RedefinedAsync());

        await RunAsync(off);
        if (!off.Contains("p1")) Assert.Contains("-- This trigger is disabled", await InspectedAsync($".{table}.tr.sql"));
        Assert.Equal([$"{table}.tr"], await RedefinedAsync());
        await RunAsync($"INSERT INTO {table} VALUES (1)");
        Assert.Equal("stamped", await ScalarAsync($"SELECT note FROM {table}"));
        Assert.Empty(await RedefinedAsync());
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_foreign_key_whose_triggers_are_off_is_made_again_and_checks_the_rows(bool online)
    {
        Declare("t.sql", "CREATE TABLE a (id int PRIMARY KEY); CREATE TABLE b (id int PRIMARY KEY, a_id int CONSTRAINT fk REFERENCES a);");
        await ApplyAsync();
        await RunAsSuperuserAsync("ALTER TABLE b DISABLE TRIGGER ALL; INSERT INTO b VALUES (1, 7)");   // nothing refuses the orphan

        Assert.Equal("b", Assert.Single((await CompareAsync()).Changes).ObjectName);
        Assert.Contains("-- Its triggers are disabled", await InspectedAsync(".b.sql"));
        var refused = await ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(_dir, _url, Online: online));
        Assert.False(refused.Success);
        Assert.Contains(refused.Errors, e => (e.Code + e.Text).Contains("23503"));

        await RunAsync("DELETE FROM b");
        await ApplyAsync(online);
        await Assert.ThrowsAsync<PostgresException>(() => RunAsync("INSERT INTO b VALUES (1, 7)"));
        await AssertInSyncAsync();

        await RunAsSuperuserAsync("ALTER TABLE a DISABLE TRIGGER ALL");   // the other half: a delete of the referenced row
        Assert.Equal("b", Assert.Single((await CompareAsync()).Changes).ObjectName);
        await ApplyAsync(online);
        await AssertInSyncAsync();
    }

    [SkippableFact]
    public async Task A_partitions_part_of_a_foreign_key_counts_too()
    {
        Declare("t.sql", """
            CREATE TABLE a (id int PRIMARY KEY);
            CREATE TABLE p (id int, a_id int CONSTRAINT fk REFERENCES a) PARTITION BY RANGE (id);
            CREATE TABLE p1 PARTITION OF p FOR VALUES FROM (0) TO (9);
            """);
        await ApplyAsync();
        await RunAsSuperuserAsync("ALTER TABLE p1 DISABLE TRIGGER ALL");
        Assert.Equal("p", Assert.Single((await CompareAsync()).Changes).ObjectName);
        await ApplyAsync();
        await Assert.ThrowsAsync<PostgresException>(() => RunAsync("INSERT INTO p VALUES (1, 7)"));
        await AssertInSyncAsync();
    }

    [SkippableFact]
    public async Task A_constraint_trigger_is_created_and_changed()
    {
        const string Trigger = "CREATE CONSTRAINT TRIGGER ct AFTER INSERT ON a DEFERRABLE INITIALLY {0} FOR EACH ROW EXECUTE FUNCTION stamp();";
        Declare("t.sql", "CREATE TABLE a (id int, note text);");
        Declare("f.sql", Function);
        Declare("tr.sql", string.Format(Trigger, "IMMEDIATE"));
        await ApplyAsync();
        Assert.Empty(await RedefinedAsync());
        Declare("tr.sql", string.Format(Trigger, "DEFERRED"));
        await ApplyAsync();
        Assert.Equal("True", await ScalarAsync("SELECT tginitdeferred FROM pg_trigger WHERE tgname = 'ct'"));
    }
}
