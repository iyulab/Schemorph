using Schemorph.Core.Operations;
using Schemorph.Provider.SqlServer;

namespace Schemorph.IntegrationTests;

/// <summary>
/// Two applies on one database at the same time: a run-once script runs once. The second apply starts while the
/// first is inside the script, so without a lock over the whole apply it has already read a history that does
/// not hold the script yet, and runs it again.
/// </summary>
public sealed class ConcurrentApplyTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"schemorph-concurrent-{Guid.NewGuid():N}")).FullName;
    private readonly SqlServerProvider _provider = new();
    private readonly SqlServerLedgerStore _ledger = new();

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [SkippableFact]
    public async Task A_run_once_script_runs_once_when_two_applies_overlap()
    {
        var schemaDir = Directory.CreateDirectory(Path.Combine(_dir, "schema")).FullName;
        var migrationsDir = Directory.CreateDirectory(Path.Combine(_dir, "migrations")).FullName;
        const string table = "CREATE TABLE dbo.Prices (Id INT NOT NULL CONSTRAINT PK_Prices PRIMARY KEY, Amount INT NOT NULL);";
        File.WriteAllText(Path.Combine(schemaDir, "dbo.Prices.sql"), table);
        _db.Execute(table);
        _db.Execute("INSERT INTO dbo.Prices VALUES (1, 100);");
        // Long enough for the second apply to read the history before the first one commits, were it not to wait.
        File.WriteAllText(Path.Combine(migrationsDir, "V0001__double.sql"),
            "UPDATE dbo.Prices SET Amount = Amount * 2 WHERE Id = 1;\nWAITFOR DELAY '00:00:06';");
        var request = new ApplyOperation.Request(schemaDir, _db.Url, MigrationsDir: migrationsDir);

        var first = ApplyOperation.RunAsync(_provider, _ledger, request);
        for (var i = 0; !first.IsCompleted && _db.Scalar<int>(
                 "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE wait_type = 'WAITFOR' AND database_id = DB_ID()") == 0; i++)
        {
            await Task.Delay(100);
        }
        Assert.False(first.IsCompleted, "The first apply was over before the second one started.");
        var second = await ApplyOperation.RunAsync(_provider, _ledger, request);
        Assert.True((await first).Success);
        Assert.True(second.Success, string.Join("; ", second.Errors.Select(e => e.Text)));

        Assert.Equal(200, _db.Scalar<int>("SELECT Amount FROM dbo.Prices"));
        Assert.Equal(["V0001__double.sql"], (await first).Migrations!.Applied);
        Assert.Empty(second.Migrations!.Applied);
        Assert.True((await ApplyOperation.RunAsync(_provider, _ledger, request)).Success);
    }
}
