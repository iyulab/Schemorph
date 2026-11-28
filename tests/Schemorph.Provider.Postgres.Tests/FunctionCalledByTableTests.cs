using Npgsql;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// A table can call a function four ways — a CHECK, a column default, a generated column and an
/// index expression — and the function has to exist when the table is created. When the desired
/// state declares that function in a file of its own, the first apply to an empty schema must
/// create it on the way, and the comparison must be able to build the table in its scratch schema
/// although the target schema does not hold the function yet.
/// </summary>
public sealed class FunctionCalledByTableTests
{
    private sealed class DesiredDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "schemorph-pg-fncall-" + Guid.NewGuid().ToString("n")[..8]);

        public DesiredDir()
        {
            foreach (var kind in new[] { "tables", "functions" })
            {
                Directory.CreateDirectory(System.IO.Path.Combine(Path, kind));
            }
        }

        public async Task WriteAsync(string relative, string sql)
            => await File.WriteAllTextAsync(System.IO.Path.Combine(Path, relative), sql);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    public static TheoryData<string, bool> Uses => new()
    {
        { "check", true }, { "check", false },
        { "default", true }, { "default", false },
        { "generated", true }, { "generated", false },
        { "index", true }, { "index", false },
    };

    /// <summary>
    /// The call written with the target schema, or bare — two paths: the rewrite moves the first into
    /// the scratch schema, its search_path resolves the second.
    /// </summary>
    private static string Call(string s, bool qualified, string args)
        => qualified ? $"\"{s}\".f({args})" : $"f({args})";

    private static string TableFor(string use, string s, bool qualified) => use switch
    {
        "check" => $"""CREATE TABLE "{s}".t (x integer NOT NULL, CONSTRAINT ck_t CHECK ({Call(s, qualified, "x")}));""",
        "default" => $"""CREATE TABLE "{s}".t (x integer NOT NULL, y boolean NOT NULL DEFAULT {Call(s, qualified, "1")});""",
        "generated" => $"""CREATE TABLE "{s}".t (x integer NOT NULL, y boolean GENERATED ALWAYS AS ({Call(s, qualified, "x")}) STORED);""",
        "index" => $"""
            CREATE TABLE "{s}".t (x integer NOT NULL);
            CREATE INDEX ix_t_f ON "{s}".t (({Call(s, qualified, "x")}));
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(use)),
    };

    // A generated column and an index expression take only an immutable function.
    private static string Function(string s) =>
        $"""CREATE OR REPLACE FUNCTION "{s}".f(x integer) RETURNS boolean LANGUAGE sql IMMUTABLE AS $$ SELECT x > 0 $$;""";

    private static async Task<(PostgresTestSchema Live, string Url)> LiveAsync()
    {
        var live = await PostgresTestSchema.CreateAsync("SELECT 1;");
        var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = live.Name }
            .ConnectionString;
        return (live, url);
    }

    private static async Task<ApplyOperation.Outcome> ApplyAsync(string dir, string url)
    {
        var outcome = await ApplyOperation.RunAsync(
            new PostgresProvider(), new PostgresLedgerStore(), new ApplyOperation.Request(dir, url));
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return outcome;
    }

    private static async Task AssertConvergedAsync(string dir, string url)
    {
        var diff = await DiffOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), dir, url, false);
        Assert.True(diff.Success, string.Join("; ", diff.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.False(diff.Plan!.HasChanges,
            string.Join("; ", diff.Plan.Actions.Select(a => $"{a.Operation} {a.ObjectType} {a.ObjectName}")));

        // And a second apply has nothing to do — the function is not defined again either.
        var again = await ApplyAsync(dir, url);
        Assert.Empty(again.Applied);
        Assert.Equal(0, again.Redefines?.Redefined.Count ?? 0);
    }

    [SkippableTheory]
    [MemberData(nameof(Uses))]
    public async Task A_table_that_calls_a_declared_function_applies_to_an_empty_schema_and_converges(
        string use, bool qualified)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var (live, url) = await LiveAsync();
        await using var _ = live;
        var s = live.Name;
        using var dir = new DesiredDir();
        await dir.WriteAsync("functions/f.sql", Function(s));
        await dir.WriteAsync("tables/t.sql", TableFor(use, s, qualified));

        // The plan names the function once — as the definition it is — though the table's statements
        // carry its creation, and nothing of the scratch schema reaches the script that runs.
        var plan = await DiffOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), dir.Path, url, false);
        Assert.True(plan.Success, string.Join("; ", plan.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Single(plan.Plan!.Actions, a => a.ObjectName == "f");
        Assert.DoesNotContain("schemorph_shadow", plan.Plan.UpdateScript ?? "");

        await ApplyAsync(dir.Path, url);
        await AssertConvergedAsync(dir.Path, url);
    }

    /// <summary>
    /// The same, on a table that already exists and has rows: a default, a generated column and an
    /// index run the function as the statement executes, so it must exist by then, not merely be
    /// declared.
    /// </summary>
    [SkippableTheory]
    [InlineData("check")]
    [InlineData("default")]
    [InlineData("generated")]
    [InlineData("index")]
    public async Task A_function_added_with_the_table_statement_that_calls_it_applies_over_rows(string use)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var (live, url) = await LiveAsync();
        await using var _ = live;
        var s = live.Name;
        using var dir = new DesiredDir();
        await dir.WriteAsync("tables/t.sql", $"""CREATE TABLE "{s}".t (x integer NOT NULL);""");
        await ApplyAsync(dir.Path, url);
        await PostgresTestSchema.ExecuteAsync($"""INSERT INTO "{s}".t (x) VALUES (1), (2), (3);""");

        await dir.WriteAsync("functions/f.sql", Function(s));
        await dir.WriteAsync("tables/t.sql", TableFor(use, s, qualified: false));
        await ApplyAsync(dir.Path, url);
        await AssertConvergedAsync(dir.Path, url);
    }

    /// <summary>
    /// The declared functions a called function's body calls go with it: adding a column with a default over
    /// rows runs the default as the statement executes, so <c>g</c> has to exist when <c>f</c> runs.
    /// </summary>
    [SkippableFact]
    public async Task A_function_a_called_function_calls_is_created_with_it()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var (live, url) = await LiveAsync();
        await using var _ = live;
        var s = live.Name;
        using var dir = new DesiredDir();
        await dir.WriteAsync("tables/t.sql", $"""CREATE TABLE "{s}".t (x integer NOT NULL);""");
        await ApplyAsync(dir.Path, url);
        await PostgresTestSchema.ExecuteAsync($"""INSERT INTO "{s}".t (x) VALUES (1), (2);""");

        await dir.WriteAsync("functions/g.sql",
            $"""CREATE OR REPLACE FUNCTION "{s}".g(x integer) RETURNS boolean LANGUAGE sql IMMUTABLE AS $$ SELECT x > 0 $$;""");
        await dir.WriteAsync("functions/f.sql",
            $"""CREATE OR REPLACE FUNCTION "{s}".f(x integer) RETURNS boolean LANGUAGE sql IMMUTABLE AS $$ SELECT "{s}".g(x) $$;""");
        await dir.WriteAsync("tables/t.sql",
            $"""CREATE TABLE "{s}".t (x integer NOT NULL, y boolean NOT NULL DEFAULT f(1));""");
        await ApplyAsync(dir.Path, url);
        await AssertConvergedAsync(dir.Path, url);
    }

    /// <summary>
    /// A function whose body reads another table the same plan creates: created before the tables,
    /// its body cannot be checked yet — and need not be, for nothing runs it until a row is written.
    /// </summary>
    [SkippableFact]
    public async Task A_check_whose_function_reads_a_table_the_same_plan_creates_applies_to_an_empty_schema()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        var (live, url) = await LiveAsync();
        await using var _ = live;
        var s = live.Name;
        using var dir = new DesiredDir();
        await dir.WriteAsync("functions/known.sql", $"""
            CREATE OR REPLACE FUNCTION "{s}".known(code text) RETURNS boolean LANGUAGE sql STABLE
            AS $$ SELECT EXISTS (SELECT 1 FROM "{s}".codes c WHERE c.code = known.code) $$;
            """);
        await dir.WriteAsync("tables/codes.sql",
            $"""CREATE TABLE "{s}".codes (code text NOT NULL, CONSTRAINT pk_codes PRIMARY KEY (code));""");
        await dir.WriteAsync("tables/t.sql",
            $"""CREATE TABLE "{s}".t (code text NOT NULL, CONSTRAINT ck_t CHECK (known(code)));""");

        await ApplyAsync(dir.Path, url);
        await AssertConvergedAsync(dir.Path, url);

        await PostgresTestSchema.ExecuteAsync($"""INSERT INTO "{s}".codes VALUES ('a'); INSERT INTO "{s}".t VALUES ('a');""");
        await Assert.ThrowsAsync<PostgresException>(
            () => PostgresTestSchema.ExecuteAsync($"""INSERT INTO "{s}".t VALUES ('b');"""));
    }
}
