using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Planning;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>The rows that break a rule the plan adds, counted before the apply that would stop on the first of them.</summary>
public sealed class RowRulesTests : IAsyncLifetime
{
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
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-rows-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public async Task DisposeAsync()
    {
        if (_live is null) return;
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void SkipWithoutServer()
        => Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

    private Task RunAsync(string sql) => PostgresTestSchema.ExecuteAsync($"SET search_path TO \"{_live.Name}\"; {sql}");

    private void Declare(string sql) => File.WriteAllText(Path.Combine(_dir, "schema.sql"), sql);

    private async Task<Plan> PlanAsync(string? preDir = null, bool online = false, bool checkRows = true)
    {
        var result = await DiffOperation.RunAsync(
            _provider, _ledger, _dir, _url, allowDestructive: false, preDir: preDir, online: online, checkRows: checkRows);
        Assert.True(result.Success, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return result.Plan!;
    }

    private static Dictionary<string, long?> Counts(Plan plan) => plan.RowChecks!.ToDictionary(c => c.Constraint!, c => c.Violations);

    // ---- the queries, without a server

    [Theory]
    [InlineData("CHECK ((n > 0)) NOT VALID")]
    [InlineData("CHECK ((n > 0)) NOT ENFORCED")]
    [InlineData("PRIMARY KEY (n)")]
    [InlineData("UNIQUE (n)")]
    public void A_constraint_the_engine_checks_no_rows_against_has_no_rule(string definition)
        => Assert.Null(RowRules.Of("s", "t", new PostgresConstraint("c", definition)));

    [Fact]
    public void A_check_not_inherited_is_counted_in_its_own_table_only()
        => Assert.Equal("""SELECT count(*) FROM ONLY "s"."t" WHERE NOT ((n > 0))""",
            RowRules.Of("s", "t", new PostgresConstraint("c", "CHECK ((n > 0)) NO INHERIT"))!.CountSql);

    [Fact]
    public void A_key_is_read_with_the_names_the_engine_quotes()
        => Assert.Equal(
            """SELECT count(*) FROM "s"."t" AS c WHERE (c."a, ""b" IS NOT NULL AND c.d IS NOT NULL) AND NOT EXISTS (SELECT 1 FROM other."P (x)" AS p WHERE p."K 1" = c."a, ""b" AND p.k2 = c.d)""",
            RowRules.Of("s", "t", new PostgresConstraint("c",
                """FOREIGN KEY ("a, ""b", d) REFERENCES other."P (x)"("K 1", k2) ON DELETE CASCADE"""))!.CountSql);

    [Fact]
    public void A_key_over_a_period_says_it_was_not_read()
    {
        var rule = RowRules.Of("s", "t", new PostgresConstraint("c", "FOREIGN KEY (id, PERIOD span) REFERENCES p(id, PERIOD span)"))!;
        Assert.Null(rule.CountSql);
        Assert.NotNull(rule.Reason);
    }

    // ---- a live server

    private const string Old = "CREATE TABLE owners (id integer PRIMARY KEY); CREATE TABLE items (id integer PRIMARY KEY, code integer, a integer, b integer);";

    [SkippableFact]
    public async Task Every_rule_the_plan_adds_is_counted_at_once_and_the_plan_stays_the_same()
    {
        SkipWithoutServer();
        await RunAsync(Old + "INSERT INTO owners VALUES (1);" +
            "INSERT INTO items VALUES (1, 0, 1, 1), (2, -1, 7, 1), (3, NULL, NULL, 1), (4, 5, NULL, NULL);");
        Declare("""
            CREATE TABLE owners (id integer PRIMARY KEY, CONSTRAINT owners_id CHECK (id > 0));
            CREATE TABLE pairs (x integer, y integer, PRIMARY KEY (x, y));
            CREATE TABLE items (id integer PRIMARY KEY, code integer, a integer, b integer,
                CONSTRAINT code_positive CHECK (code > 0),
                CONSTRAINT a_owner FOREIGN KEY (a) REFERENCES owners (id));
            ALTER TABLE items ADD CONSTRAINT later CHECK (code < 0) NOT VALID;
            """);

        var plan = await PlanAsync();

        Assert.Equal(new() { ["owners_id"] = 0, ["code_positive"] = 2, ["a_owner"] = 1 }, Counts(plan));
        Assert.Equal(PlanFingerprint.Compute(plan), PlanFingerprint.Compute(await PlanAsync(checkRows: false)));
        Assert.Null((await PlanAsync(checkRows: false)).RowChecks);
        // The online stage adds the same rules another way.
        Assert.Equal(Counts(plan), Counts(await PlanAsync(online: true)));
    }

    [SkippableFact]
    public async Task A_full_match_refuses_a_row_with_some_of_its_columns_null()
    {
        SkipWithoutServer();
        await RunAsync("CREATE TABLE pairs (x integer, y integer, PRIMARY KEY (x, y));" + Old +
            "INSERT INTO pairs VALUES (1, 1); INSERT INTO items VALUES (1, 1, 1, 1), (2, 1, NULL, 1), (3, 1, NULL, NULL);");
        string With(string match) => $"""
            CREATE TABLE pairs (x integer, y integer, PRIMARY KEY (x, y));
            CREATE TABLE owners (id integer PRIMARY KEY);
            CREATE TABLE items (id integer PRIMARY KEY, code integer, a integer, b integer,
                CONSTRAINT pair FOREIGN KEY (a, b) REFERENCES pairs (x, y){match});
            """;

        Declare(With(""));
        Assert.Equal(0, Counts(await PlanAsync())["pair"]);
        Declare(With(" MATCH FULL"));
        Assert.Equal(1, Counts(await PlanAsync())["pair"]);
    }

    [SkippableFact]
    public async Task A_rule_on_a_column_the_plan_adds_is_not_counted_and_the_others_are()
    {
        SkipWithoutServer();
        await RunAsync(Old + "INSERT INTO items VALUES (1, 0);");
        Declare("""
            CREATE TABLE owners (id integer PRIMARY KEY);
            CREATE TABLE items (id integer PRIMARY KEY, code integer, a integer, b integer, extra integer,
                CONSTRAINT a_extra CHECK (extra > 0), CONSTRAINT code_positive CHECK (code > 0));
            """);

        var plan = await PlanAsync();

        Assert.Equal(new() { ["a_extra"] = null, ["code_positive"] = 1 }, Counts(plan));
        Assert.StartsWith("42703", plan.RowChecks!.Single(c => c.Constraint == "a_extra").Reason);
    }

    [SkippableFact]
    public async Task The_rows_are_counted_as_the_pre_stage_scripts_leave_them_and_nothing_is_kept()
    {
        SkipWithoutServer();
        await RunAsync(Old + "INSERT INTO items VALUES (1, 0), (2, -5);");
        Declare("""
            CREATE TABLE owners (id integer PRIMARY KEY);
            CREATE TABLE items (id integer PRIMARY KEY, code integer, a integer, b integer, CONSTRAINT code_positive CHECK (code > 0));
            """);
        var pre = Directory.CreateDirectory(Path.Combine(_dir, "..", Path.GetFileName(_dir) + "-pre")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(pre, "V1__fix.sql"), "UPDATE items SET code = 1 WHERE id = 1;");
            Assert.Equal(1, Counts(await PlanAsync(preDir: pre))["code_positive"]);
        }
        finally
        {
            Directory.Delete(pre, recursive: true);
        }
        Assert.Equal(2, Counts(await PlanAsync())["code_positive"]);
    }

    [SkippableFact]
    public async Task A_function_a_check_calls_can_write_nothing_while_the_rows_are_counted()
    {
        SkipWithoutServer();
        const string function = "CREATE FUNCTION noted(v integer) RETURNS boolean LANGUAGE plpgsql AS $$ BEGIN INSERT INTO owners VALUES (v); RETURN true; END $$;";
        await RunAsync(Old + function + "INSERT INTO items VALUES (1, 3);");
        File.WriteAllText(Path.Combine(_dir, "noted.sql"), function);
        Declare("""
            CREATE TABLE owners (id integer PRIMARY KEY);
            CREATE TABLE items (id integer PRIMARY KEY, code integer, a integer, b integer, CONSTRAINT code_noted CHECK (noted(code)));
            """);

        var check = Assert.Single((await PlanAsync()).RowChecks!);

        Assert.Null(check.Violations);
        Assert.StartsWith("25006", check.Reason);
    }
}
