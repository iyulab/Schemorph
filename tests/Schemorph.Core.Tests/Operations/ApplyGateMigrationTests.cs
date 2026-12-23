using System.Security.Cryptography;
using System.Text;
using Schemorph.Core.Operations;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Core.Tests.Operations;

/// <summary>
/// docs/plan-format.md, `migrations[]`: an apply that runs migrations is gated on a hash from a `diff` given the same
/// directory, and the checksum the plan shows for a migration is the one the history ledger records once it has run.
/// </summary>
public sealed class ApplyGateMigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("schemorph-gate-").FullName;
    private readonly FakeLedger _ledger = new();
    private readonly FakeProvider _provider;

    public ApplyGateMigrationTests()
    {
        var change = new RawChange("Change", "Table", "dbo.T");
        var compared = new CompareResult([change], Array.Empty<RawMessage>(), "ALTER TABLE dbo.T ADD Note INT;");
        _provider = new FakeProvider
        {
            Ledger = _ledger,
            DesiredState = new FakeDesiredState(),
            Programmables = new ProgrammableAnalysis(Array.Empty<ProgrammableObjectInfo>(), Array.Empty<RawMessage>()),
            CompareOutcome = compared,
            Computed = compared,
            ApplyOutcome = new ApplyResult(true, [change], Array.Empty<RawChange>(), Array.Empty<RawMessage>()),
        };
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Migration(string text)
    {
        var path = Path.Combine(_dir, "V1__seed.sql");
        File.WriteAllText(path, text);
        return path;
    }

    private async Task<Plan> DiffAsync(string? migrationsDir)
        => (await DiffOperation.RunAsync(_provider, _ledger, "schema", "conn", allowDestructive: false, migrationsDir: migrationsDir)).Plan!;

    private Task<ApplyOperation.Outcome> ApplyAsync(Plan reviewed, string? migrationsDir)
        => ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(
            "schema", "conn", MigrationsDir: migrationsDir, ExpectedPlanHash: PlanFingerprint.Compute(reviewed)));

    private void AssertRefusedBeforeAnythingRan(ApplyOperation.Outcome outcome)
    {
        Assert.False(outcome.Success);
        Assert.Equal(ApplyOperation.FailureStage.PlanMismatch, outcome.Stage);
        Assert.Equal("plan_mismatch", Assert.Single(outcome.Errors).Code);
        Assert.Empty(_provider.ExecutedScripts);
        Assert.Empty(_ledger.Entries);
    }

    [Fact]
    public async Task A_hash_from_a_diff_without_the_directory_does_not_gate_an_apply_given_it()
    {
        Migration("INSERT A;");

        AssertRefusedBeforeAnythingRan(await ApplyAsync(await DiffAsync(migrationsDir: null), _dir));
    }

    [Fact]
    public async Task A_hash_from_a_diff_with_the_directory_does_not_gate_an_apply_without_it()
    {
        Migration("INSERT A;");

        AssertRefusedBeforeAnythingRan(await ApplyAsync(await DiffAsync(_dir), migrationsDir: null));
    }

    [Fact]
    public async Task A_migration_edited_after_the_review_is_refused()
    {
        Migration("INSERT A;");
        var reviewed = await DiffAsync(_dir);
        Migration("INSERT B;");

        AssertRefusedBeforeAnythingRan(await ApplyAsync(reviewed, _dir));
    }

    [Fact]
    public async Task The_checksum_the_plan_shows_is_the_one_the_ledger_records_whatever_the_files_line_ends()
    {
        Migration("INSERT A;\r\nINSERT B;\r\n");
        var reviewed = await DiffAsync(_dir);

        var outcome = await ApplyAsync(reviewed, _dir);

        Assert.True(outcome.Success);
        var shown = Assert.Single(reviewed.Migrations);
        var recorded = Assert.Single(_ledger.Entries, e => e.ObjectName == "V1__seed.sql");
        Assert.Equal(recorded.Checksum, shown.Checksum);
        // SHA-256 of the text with LF line ends: computed here, not by the product's own helper.
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("INSERT A;\nINSERT B;\n"))), shown.Checksum);
    }
}
