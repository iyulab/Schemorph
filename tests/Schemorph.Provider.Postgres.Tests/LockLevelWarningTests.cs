using Npgsql;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// <c>SCHEMORPH110</c>: a plan says when a statement holds a strong lock on a table that already exists while it
/// rewrites, scans or indexes the rows — what a busy table goes through while the apply runs. A statement that
/// only changes the catalog, one on a table the plan creates, and work the online stage moves after the commit
/// say nothing.
/// </summary>
public sealed class LockLevelWarningTests
{
    private sealed class DesiredDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "schemorph-pg-lock-" + Guid.NewGuid().ToString("n")[..8]);

        public DesiredDir() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "tables"));

        public async Task WriteAsync(string sql)
            => await File.WriteAllTextAsync(System.IO.Path.Combine(Path, "tables", "t.sql"), sql);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    private static string Table(string s, string extra = "")
        => $"""CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, CONSTRAINT pk_t PRIMARY KEY (id){extra});""";

    public static TheoryData<string, string, string?> Changes => new()
    {
        // what the desired table becomes, the index statement if any, the lock the warning names (null: no warning)
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount bigint, CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer NOT NULL, CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, CONSTRAINT pk_t PRIMARY KEY (id), CONSTRAINT ck_t CHECK (amount > 0));""", "", "ACCESS EXCLUSIVE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, CONSTRAINT pk_t PRIMARY KEY (id));""", """CREATE INDEX ix_t_amount ON "{s}".t (amount);""", "SHARE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, note text, CONSTRAINT pk_t PRIMARY KEY (id));""", "", null },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, CONSTRAINT pk_t PRIMARY KEY (id));""", "", null },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, doubled integer GENERATED ALWAYS AS (amount * 2) STORED, CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
        // A default is catalog-only, whatever words its expression holds — the mark is the statement's kind, not its text.
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer DEFAULT length('A TYPE B'), CONSTRAINT pk_t PRIMARY KEY (id));""", "", null },
        // ... unless the default is volatile: then every existing row gets its own value and the table is rewritten. The
        // engine says which (the functions its stored expression calls), not the text.
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, token uuid DEFAULT gen_random_uuid(), CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, at timestamptz DEFAULT clock_timestamp(), CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, n double precision DEFAULT random() * 10, CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, at timestamptz DEFAULT now(), CONSTRAINT pk_t PRIMARY KEY (id));""", "", null },
        // An identity column numbers the existing rows: a rewrite.
        { """CREATE TABLE "{s}".t (id integer NOT NULL, amount integer, seq bigint GENERATED ALWAYS AS IDENTITY, CONSTRAINT pk_t PRIMARY KEY (id));""", "", "ACCESS EXCLUSIVE" },
    };

    private static async Task<(PostgresTestSchema Live, string Url)> LiveWithRowsAsync(DesiredDir dir)
    {
        var live = await PostgresTestSchema.CreateAsync("SELECT 1;");
        var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = live.Name }.ConnectionString;
        await dir.WriteAsync(Table(live.Name));
        var first = await ApplyOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), new ApplyOperation.Request(dir.Path, url));
        Assert.True(first.Success, string.Join("; ", first.Errors.Select(e => e.Text)));
        await PostgresTestSchema.ExecuteAsync($"""INSERT INTO "{live.Name}".t VALUES (1, 1), (2, 2);""");
        return (live, url);
    }

    [SkippableTheory]
    [MemberData(nameof(Changes))]
    public async Task A_change_that_holds_a_strong_lock_over_the_rows_of_an_existing_table_says_so(
        string desired, string index, string? expectedLock)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        using var dir = new DesiredDir();
        var (live, url) = await LiveWithRowsAsync(dir);
        await using var _ = live;
        await dir.WriteAsync(desired.Replace("{s}", live.Name) + "\n" + index.Replace("{s}", live.Name));

        var diff = await DiffOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), dir.Path, url, true);
        Assert.True(diff.Success, string.Join("; ", diff.Errors.Select(e => $"{e.Code}: {e.Text}")));
        var warnings = diff.Plan!.Messages.Where(m => m.Code == "SCHEMORPH110").ToList();
        if (expectedLock is null)
        {
            Assert.Empty(warnings);
            return;
        }
        var warning = Assert.Single(warnings);
        Assert.StartsWith("t: ", warning.Text);
        Assert.Contains($"under {expectedLock} ", warning.Text);
    }

    [SkippableFact]
    public async Task Work_the_online_stage_moves_after_the_commit_says_nothing_there()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        using var dir = new DesiredDir();
        var (live, url) = await LiveWithRowsAsync(dir);
        await using var _ = live;
        await dir.WriteAsync(Table(live.Name, ", CONSTRAINT ck_t CHECK (amount > 0)") +
            $"""

            CREATE INDEX ix_t_amount ON "{live.Name}".t (amount);
            """);

        var offline = await DiffOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), dir.Path, url, true);
        Assert.Contains("With --online", Assert.Single(offline.Plan!.Messages, m => m.Code == "SCHEMORPH110").Text);

        var online = await DiffOperation.RunAsync(
            new PostgresProvider(), new PostgresLedgerStore(), dir.Path, url, true, online: true);
        Assert.True(online.Success, string.Join("; ", online.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.DoesNotContain(online.Plan!.Messages, m => m.Code == "SCHEMORPH110");
    }

    [SkippableFact]
    public async Task A_table_the_plan_creates_says_nothing()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        await using var live = await PostgresTestSchema.CreateAsync("SELECT 1;");
        var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = live.Name }.ConnectionString;
        using var dir = new DesiredDir();
        await dir.WriteAsync(Table(live.Name, ", CONSTRAINT ck_t CHECK (amount > 0)") +
            $"""

            CREATE INDEX ix_t_amount ON "{live.Name}".t (amount);
            """);

        var diff = await DiffOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(), dir.Path, url, true);
        Assert.True(diff.Success, string.Join("; ", diff.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.DoesNotContain(diff.Plan!.Messages, m => m.Code == "SCHEMORPH110");
    }
}
