using Schemorph.Core.Operations;
using Schemorph.Core.Planning;
using Schemorph.Provider.SqlServer;

namespace Schemorph.IntegrationTests;

/// <summary>
/// What a failed apply leaves in a SQL Server database, stage by stage, and that running the same apply again
/// goes on from there - the claims of <c>docs/failure-semantics.md</c> for <c>atomicity: "partial"</c>. Each test
/// makes the server refuse one statement that has work before it and work after it, then reads the database
/// and the history, not the outcome's own account of them.
/// </summary>
public sealed class FailureStateTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"schemorph-fail-{Guid.NewGuid():N}")).FullName;
    private readonly SqlServerProvider _provider = new();
    private readonly SqlServerLedgerStore _ledger = new();

    private string SchemaDir => Path.Combine(_dir, "schema");
    private string MigrationsDir => Path.Combine(_dir, "migrations");
    private string PreDir => Path.Combine(_dir, "pre");

    private void Write(string relative, string sql)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sql);
    }

    private void Items(string extra = "") => Write("schema/tables/dbo.Items.sql",
        $"CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Code INT NOT NULL{extra});");

    private void View(string name, string select) => Write($"schema/views/dbo.{name}.sql", $"CREATE VIEW dbo.{name} AS {select};");

    private Task<ApplyOperation.Outcome> ApplyAsync(string? expected = null, bool pre = false) =>
        ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(SchemaDir, _db.Url,
            MigrationsDir: Directory.Exists(MigrationsDir) ? MigrationsDir : null, ExpectedPlanHash: expected, PreDir: pre ? PreDir : null));

    private async Task ApplyCleanlyAsync(bool pre = false)
    {
        var outcome = await ApplyAsync(pre: pre);
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
    }

    private int Column(string name) => _db.Scalar<int>(
        $"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Items') AND name = '{name}'");

    private int Exists(string name) => _db.Scalar<int>($"SELECT COUNT(*) FROM sys.objects WHERE object_id = OBJECT_ID('dbo.{name}')");

    /// <summary>The history rows of one kind written after the first <paramref name="skip"/>, oldest first.</summary>
    private async Task<string[]> RowsAsync(string kind, int skip = 0) =>
        (await _ledger.ReadAsync(_db.Url, kind)).Skip(skip).Select(e => $"{e.ObjectName} {(e.Succeeded ? "ok" : "failed")}").ToArray();

    [SkippableFact]
    public async Task A_failed_publish_leaves_none_of_its_changes_and_one_failure_row()
    {
        Items();
        await ApplyCleanlyAsync();
        _db.Execute("INSERT INTO dbo.Items (Id, Code) VALUES (1, 7), (2, 7);");
        var before = (await _ledger.ReadAsync(_db.Url, "declarative")).Count;

        // Two new tables and a column come with a unique constraint the rows violate.
        Items(", Note NVARCHAR(20) NULL, CONSTRAINT UQ_Items_Code UNIQUE (Code)");
        Write("schema/tables/dbo.Early.sql", "CREATE TABLE dbo.Early (Id INT NOT NULL PRIMARY KEY);");
        Write("schema/tables/dbo.Late.sql", "CREATE TABLE dbo.Late (Id INT NOT NULL PRIMARY KEY);");
        var failed = await ApplyAsync();

        Assert.Equal(ApplyOperation.FailureStage.Publish, failed.Stage);
        Assert.Equal((0, 0, 0), (Column("Note"), Exists("Early"), Exists("Late")));
        Assert.Equal(new[] { "(publish) failed" }, await RowsAsync("declarative", before));

        _db.Execute("UPDATE dbo.Items SET Code = Id;");
        await ApplyCleanlyAsync();
        Assert.Equal((1, 1, 1, 1), (Column("Note"), Exists("Early"), Exists("Late"), Exists("UQ_Items_Code")));
        Assert.DoesNotContain((await RowsAsync("declarative", before + 1)), r => r.EndsWith("failed", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task A_failed_redefinition_keeps_the_tables_and_the_objects_before_it()
    {
        Items();
        await ApplyCleanlyAsync();
        _db.Execute("INSERT INTO dbo.Items (Id, Code) VALUES (1, 0);");

        Items(", Note NVARCHAR(20) NULL");
        View("A_First", "SELECT Id, Note FROM dbo.Items");
        View("B_Breaks", "SELECT Id, 1 / Code AS Share FROM dbo.Items");   // the row already there divides by zero
        View("C_Last", "SELECT Id FROM dbo.Items");
        var failed = await ApplyAsync();

        Assert.Equal(ApplyOperation.FailureStage.Redefine, failed.Stage);
        Assert.Equal((1, 1, 0, 0), (Column("Note"), Exists("A_First"), Exists("B_Breaks"), Exists("C_Last")));
        Assert.Equal(new[] { "ok", "failed" }, (await RowsAsync("redefine")).Select(r => r.Split(' ')[^1]));

        View("B_Breaks", "SELECT Id, 1 / NULLIF(Code, 0) AS Share FROM dbo.Items");
        await ApplyCleanlyAsync();
        Assert.Equal((1, 1), (Exists("B_Breaks"), Exists("C_Last")));
        // The first view was not defined a second time.
        Assert.Single(await RowsAsync("redefine"), r => r.Contains("A_First", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task A_failed_migration_keeps_the_stages_and_the_scripts_before_it()
    {
        Items();
        View("Listed", "SELECT Id FROM dbo.Items");
        Write("migrations/V1__one.sql", "INSERT INTO dbo.Items (Id, Code) VALUES (1, 1);");
        Write("migrations/V2__two.sql", "INSERT INTO dbo.Items (Id, Code) VALUES (2, 2); INSERT INTO dbo.Items (Id, Code) VALUES (2, 2);");
        Write("migrations/V3__three.sql", "INSERT INTO dbo.Items (Id, Code) VALUES (3, 3);");
        var failed = await ApplyAsync();

        Assert.Equal(ApplyOperation.FailureStage.Migration, failed.Stage);
        Assert.Equal(1, Exists("Listed"));
        Assert.Equal(1, _db.Scalar<int>("SELECT SUM(Id) FROM dbo.Items"));   // the first script's row, nothing of the second
        Assert.Equal(new[] { "V1__one.sql ok", "V2__two.sql failed" }, await RowsAsync("migration"));

        Write("migrations/V2__two.sql", "INSERT INTO dbo.Items (Id, Code) VALUES (2, 2);");
        await ApplyCleanlyAsync();
        Assert.Equal(6, _db.Scalar<int>("SELECT SUM(Id) FROM dbo.Items"));
        Assert.Equal(new[] { "V2__two.sql ok", "V3__three.sql ok" }, await RowsAsync("migration", 2));
    }

    [SkippableFact]
    public async Task A_failed_pre_stage_keeps_the_scripts_before_it_and_goes_on_from_there()
    {
        Items();
        await ApplyCleanlyAsync();
        Write("pre/V1__one.sql", "EXEC sp_rename 'dbo.Items.Code', 'Number', 'COLUMN';");
        Write("pre/V2__two.sql", "SELECT 1 / 0;");
        Write("schema/tables/dbo.Items.sql", "CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Number INT NOT NULL, Note INT NULL);");
        var failed = await ApplyAsync(pre: true);

        Assert.Equal(ApplyOperation.FailureStage.PreStage, failed.Stage);
        Assert.Equal((1, 0), (Column("Number"), Column("Note")));

        Write("pre/V2__two.sql", "SELECT 1;");
        await ApplyCleanlyAsync(pre: true);   // the scripts that are left
        await ApplyCleanlyAsync(pre: true);   // the rest of the plan
        Assert.Equal((1, 1), (Column("Number"), Column("Note")));
    }

    [SkippableTheory]
    [InlineData("unparseable")]
    [InlineData("cycle")]
    [InlineData("mismatch")]
    public async Task A_failure_before_anything_runs_leaves_no_trace_not_even_the_history_table(string cause)
    {
        Items();
        if (cause == "unparseable") Write("schema/tables/dbo.Broken.sql", "CREATE TABLE dbo.Broken (Id INT NOT NULL,,);");
        if (cause == "cycle")
        {
            View("One", "SELECT Id FROM dbo.Two");
            View("Two", "SELECT Id FROM dbo.One");
        }

        var failed = false;
        try { failed = !(await ApplyAsync(expected: cause == "mismatch" ? new string('0', 64) : null)).Success; }
        catch (Exception e) when (e is Core.Redefine.RedefineException) { failed = true; }

        Assert.True(failed);
        Assert.Equal(0, _db.Scalar<int>("SELECT COUNT(*) FROM sys.tables"));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
