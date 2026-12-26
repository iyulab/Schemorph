using Schemorph.Core.Operations;
using Schemorph.Core.Planning;
using Schemorph.Provider.SqlServer;

namespace Schemorph.IntegrationTests;

/// <summary>
/// A CHECK or FOREIGN KEY declared on a SQL Server table that already holds rows: what an apply leaves when a row breaks
/// it, that the next plan still owes the check, and what ends that.
/// </summary>
public sealed class ConstraintValidationTests : IDisposable
{
    private const string Rules =
        ", CONSTRAINT CK_Items_Code CHECK (Code > 0), CHECK (Code < 100), CONSTRAINT FK_Items_Owner FOREIGN KEY (OwnerId) REFERENCES dbo.Owners (Id)";

    private readonly TestDatabase _db = new();
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"schemorph-check-{Guid.NewGuid():N}")).FullName;
    private readonly SqlServerProvider _provider = new();
    private readonly SqlServerLedgerStore _ledger = new();

    private string SchemaDir => Path.Combine(_dir, "schema");
    private string MigrationsDir => Path.Combine(_dir, "migrations");

    private void Write(string relative, string sql)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sql);
    }

    private void Tables(string rules, string after = "")
    {
        Write("schema/tables/dbo.Owners.sql", "CREATE TABLE dbo.Owners (Id INT NOT NULL PRIMARY KEY);");
        Write("schema/tables/dbo.Items.sql", $"CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Code INT NOT NULL, OwnerId INT NULL{rules});{after}");
    }

    private Task<ApplyOperation.Outcome> ApplyAsync(string? expected = null) =>
        ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(SchemaDir, _db.Url,
            MigrationsDir: Directory.Exists(MigrationsDir) ? MigrationsDir : null, ExpectedPlanHash: expected));

    private async Task<ApplyOperation.Outcome> ApplyCleanlyAsync(string? expected = null)
    {
        var outcome = await ApplyAsync(expected);
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return outcome;
    }

    private async Task<Plan> DiffAsync() =>
        (await DiffOperation.RunAsync(_provider, _ledger, SchemaDir, _db.Url, allowDestructive: false)).Plan!;

    private int Unchecked() => _db.Scalar<int>(
        "SELECT (SELECT COUNT(*) FROM sys.check_constraints WHERE is_not_trusted = 1) + (SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1)");

    [SkippableFact]
    public async Task A_row_that_breaks_an_added_rule_leaves_the_check_in_every_later_plan_until_it_passes()
    {
        Tables("");
        await ApplyCleanlyAsync();
        _db.Execute("INSERT INTO dbo.Items (Id, Code, OwnerId) VALUES (1, 0, 9);");

        Tables(", Note INT NULL" + Rules);
        var failed = await ApplyAsync();

        Assert.Equal(ApplyOperation.FailureStage.Online, failed.Stage);
        Assert.Equal(ApplyOperation.Durability.Committed, failed.Durability);
        Assert.Equal("Msg 547", failed.Engine?.Code);
        Assert.Equal(1, failed.Committed.Declarative);
        Assert.Equal(1, _db.Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Items') AND name = 'Note'"));

        // Nothing but the check is left, and it is not forgotten.
        var plan = await DiffAsync();
        Assert.Equal("dbo.Items", Assert.Single(plan.Actions).ObjectName);
        Assert.Single(plan.Online);
        Assert.DoesNotContain("Items", plan.UpdateScript ?? "");
        Assert.False((await ApplyAsync(PlanFingerprint.Compute(plan))).Success);
        Assert.Equal(3, Unchecked());

        _db.Execute("INSERT INTO dbo.Owners VALUES (9); UPDATE dbo.Items SET Code = 1;");
        await ApplyCleanlyAsync(PlanFingerprint.Compute(await DiffAsync()));
        Assert.Equal(0, Unchecked());
        Assert.False((await DiffAsync()).HasChanges);
    }

    [SkippableFact]
    public async Task A_migration_in_the_same_apply_can_correct_the_rows_first()
    {
        Tables("");
        await ApplyCleanlyAsync();
        _db.Execute("INSERT INTO dbo.Items (Id, Code) VALUES (1, 0);");

        Tables(Rules);
        Write("migrations/V1__codes.sql", "UPDATE dbo.Items SET Code = 1 WHERE Code < 1;");
        await ApplyCleanlyAsync();
        Assert.Equal(0, Unchecked());
    }

    [SkippableFact]
    public async Task Constraints_of_created_tables_are_checked_by_the_publish()
    {
        Tables(Rules);
        var outcome = await ApplyCleanlyAsync();

        Assert.Null(outcome.Online);
        Assert.Equal(0, Unchecked());
        Assert.False((await DiffAsync()).HasChanges);
    }

    [SkippableFact]
    public async Task A_constraint_declared_with_nocheck_leaves_the_rows_already_there_alone()
    {
        Tables("");
        await ApplyCleanlyAsync();
        _db.Execute("INSERT INTO dbo.Items (Id, Code) VALUES (1, 0);");

        Tables("", "\nGO\nALTER TABLE dbo.Items WITH NOCHECK ADD CONSTRAINT CK_Items_Code CHECK (Code > 0);");
        await ApplyCleanlyAsync();
        Assert.Equal(1, Unchecked());
        Assert.False((await DiffAsync()).HasChanges);

        // What the tool reads out of that database says the same.
        var read = await _provider.InspectAsync(new Core.Providers.InspectRequest(_db.Url));
        Assert.Contains("WITH NOCHECK", Assert.Single(read.Files, f => f.RelativePath.Contains("Items", StringComparison.Ordinal)).Content);
    }

    [SkippableFact]
    public async Task A_rule_left_unchecked_outside_the_tool_is_drift()
    {
        Tables(Rules);
        await ApplyCleanlyAsync();
        _db.Execute("ALTER TABLE dbo.Items NOCHECK CONSTRAINT FK_Items_Owner; ALTER TABLE dbo.Items WITH NOCHECK CHECK CONSTRAINT FK_Items_Owner;");

        Assert.Equal("ALTER TABLE [dbo].[Items] WITH CHECK CHECK CONSTRAINT [FK_Items_Owner];", Assert.Single((await DiffAsync()).Online).Sql);
        await ApplyCleanlyAsync();
        Assert.Equal(0, Unchecked());
    }

    [SkippableFact]
    public async Task The_rows_that_break_each_added_rule_are_counted_before_the_apply()
    {
        Tables("");
        await ApplyCleanlyAsync();
        _db.Execute("INSERT INTO dbo.Owners VALUES (1); INSERT INTO dbo.Items (Id, Code, OwnerId) VALUES (1, 0, 9), (2, -1, 1), (3, 500, NULL);");
        Tables(", Extra INT NULL" + Rules + ", CONSTRAINT CK_Items_Extra CHECK (Extra > 0)");

        var plan = (await DiffOperation.RunAsync(_provider, _ledger, SchemaDir, _db.Url, allowDestructive: false, checkRows: true)).Plan!;

        Assert.Equal(
            [("", 1L), ("CK_Items_Code", 2L), ("CK_Items_Extra", (long?)null), ("FK_Items_Owner", 1)],
            plan.RowChecks!.Select(c => (c.Constraint ?? "", c.Violations)).Order());
        Assert.StartsWith("Msg 207", plan.RowChecks!.Single(c => c.Constraint == "CK_Items_Extra").Reason);
        Assert.Equal(PlanFingerprint.Compute(await DiffAsync()), PlanFingerprint.Compute(plan));

        // What an apply left unchecked is counted by the next plan too.
        Assert.False((await ApplyAsync()).Success);
        var owed = (await DiffOperation.RunAsync(_provider, _ledger, SchemaDir, _db.Url, allowDestructive: false, checkRows: true)).Plan!;
        Assert.Equal(
            [("", 1), ("CK_Items_Code", 2), ("CK_Items_Extra", 0), ("FK_Items_Owner", 1)],
            owed.RowChecks!.Select(c => (c.Constraint ?? "", c.Violations)).Order());
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}
