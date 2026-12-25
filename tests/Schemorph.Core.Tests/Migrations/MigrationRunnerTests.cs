using Schemorph.Core.Ledger;
using Schemorph.Core.Migrations;
using Schemorph.Core.Providers;

namespace Schemorph.Core.Tests.Migrations;

public sealed class MigrationRunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"schemorph-mig-{Guid.NewGuid():N}")).FullName;
    private readonly FakeLedger _ledger = new();
    private readonly FakeProvider _provider;

    public MigrationRunnerTests() => _provider = new FakeProvider { Ledger = _ledger };

    private MigrationRunner Runner => new(_provider, _ledger);

    private string WriteMigration(string fileName, string content)
    {
        var path = Path.Combine(_dir, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task A_script_recorded_twice_counts_as_run_and_is_named()
    {
        WriteMigration("V1__double.sql", "UPDATE A;");
        await Runner.RunAsync(_dir, "conn");
        _ledger.Entries.Add(_ledger.Entries.Single());

        var plan = await Runner.PlanAsync(_dir, "conn");

        Assert.Empty(plan.Pending);
        Assert.Equal(1, plan.AppliedCount);
        var warning = Assert.Single(plan.Warnings);
        Assert.Equal("SCHEMORPH112", warning.Code);
        Assert.Contains("V1__double.sql", warning.Text);
    }

    [Fact]
    public async Task A_pre_stage_runner_records_its_scripts_under_its_own_kind_and_reads_only_those()
    {
        WriteMigration("V1__rename.sql", "RENAME A;");
        // A migration with the same file name already ran — it is not this stage's history.
        _ledger.Entries.Add(new LedgerEntry(MigrationRunner.LedgerKind, "V1__rename.sql", "Run", "other", true, null));
        var pre = new MigrationRunner(_provider, _ledger, VersionedStage.Pre);

        var result = await pre.RunAsync(_dir, "conn");

        Assert.Equal(new[] { "V1__rename.sql" }, result.Applied);
        var recorded = _ledger.Entries.Last();
        Assert.Equal("pre", recorded.Kind);
        Assert.Equal(VersionedStage.Pre.LedgerKind, recorded.Kind);
        Assert.Empty((await pre.PlanAsync(_dir, "conn")).Pending);   // run once
    }

    [Fact]
    public async Task A_pre_stage_script_edited_after_it_ran_is_refused_in_its_own_words()
    {
        var path = WriteMigration("V1__rename.sql", "RENAME A;");
        var pre = new MigrationRunner(_provider, _ledger, VersionedStage.Pre);
        await pre.RunAsync(_dir, "conn");
        File.WriteAllText(path, "RENAME B;");

        var ex = await Assert.ThrowsAsync<MigrationException>(() => pre.PlanAsync(_dir, "conn"));

        Assert.StartsWith("Pre-stage script V1__rename.sql was modified after being applied", ex.Message);
    }

    [Fact]
    public async Task A_failing_pre_stage_script_names_its_stage()
    {
        WriteMigration("V1__rename.sql", "RENAME A;");
        var provider = new FakeProvider { Ledger = _ledger, FailOnScriptContaining = "RENAME A" };

        var ex = await Assert.ThrowsAsync<MigrationExecutionException>(
            () => new MigrationRunner(provider, _ledger, VersionedStage.Pre).RunAsync(_dir, "conn"));

        Assert.Same(VersionedStage.Pre, ex.Stage);
        Assert.StartsWith("Pre-stage script V1__rename.sql failed", ex.Message);
    }

    [Fact]
    public async Task Runs_pending_migrations_in_numeric_version_order()
    {
        // Lexicographic order would run V10 before V2 — numeric order must win.
        WriteMigration("V10__second.sql", "INSERT B;");
        WriteMigration("V2__first.sql", "INSERT A;");

        var result = await Runner.RunAsync(_dir, "conn");

        Assert.Equal(new[] { "V2__first.sql", "V10__second.sql" }, result.Applied);
        Assert.Equal(new[] { "INSERT A;", "INSERT B;" }, _provider.ExecutedScripts);
        Assert.Equal(2, _ledger.Entries.Count);
        Assert.All(_ledger.Entries, e => Assert.Equal(MigrationRunner.LedgerKind, e.Kind));
    }

    [Fact]
    public async Task Pending_migrations_carry_lint_warnings_applied_ones_stay_silent()
    {
        var applied = WriteMigration("V1__old.sql", "TRUNCATE TABLE dbo.Log;");
        WriteMigration("V2__risky.sql", "TRUNCATE TABLE dbo.Log;");
        _ledger.Entries.Add(new LedgerEntry(MigrationRunner.LedgerKind, "V1__old.sql", "Run",
            MigrationScript.ComputeChecksum(File.ReadAllText(applied)), true, null));
        _provider.LintSignals.Add(MigrationLintSignal.Truncate);

        var plan = await Runner.PlanAsync(_dir, "conn");

        // Only the pending script warns — history is history.
        var warning = Assert.Single(plan.Warnings);
        Assert.Equal("SCHEMORPH104", warning.Code);
        Assert.Contains("V2__risky.sql", warning.Text);
        Assert.Equal("Warning", warning.Severity);
    }

    [Fact]
    public async Task Already_applied_migrations_are_skipped()
    {
        var path = WriteMigration("V1__seed.sql", "INSERT A;");
        _ledger.Entries.Add(new LedgerEntry(MigrationRunner.LedgerKind, "V1__seed.sql", "Run",
            MigrationScript.ComputeChecksum(File.ReadAllText(path)), true, null));

        var result = await Runner.RunAsync(_dir, "conn");

        Assert.Empty(result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(_provider.ExecutedScripts);
    }

    [Fact]
    public async Task Tampered_applied_migration_fails_before_anything_runs()
    {
        WriteMigration("V1__seed.sql", "INSERT A -- tampered;");
        WriteMigration("V2__next.sql", "INSERT B;");
        _ledger.Entries.Add(new LedgerEntry(MigrationRunner.LedgerKind, "V1__seed.sql", "Run",
            "0000deadbeef", true, null));

        var ex = await Assert.ThrowsAsync<MigrationException>(() => Runner.RunAsync(_dir, "conn"));

        Assert.Contains("V1__seed.sql", ex.Message);
        Assert.Empty(_provider.ExecutedScripts);   // fail-fast: pending V2 must not run
        // Not the transactional-rejection cause — the CLI's own fixed wording covers this one.
        Assert.Null(ex.Hint);
    }

    [Fact]
    public async Task Duplicate_versions_are_rejected()
    {
        WriteMigration("V1__a.sql", "A;");
        WriteMigration("V01__b.sql", "B;");

        var ex = await Assert.ThrowsAsync<MigrationException>(() => Runner.RunAsync(_dir, "conn"));

        Assert.Null(ex.Hint);
    }

    [Fact]
    public async Task Checksum_is_stable_across_line_endings()
    {
        Assert.Equal(
            MigrationScript.ComputeChecksum("INSERT A;\r\nINSERT B;"),
            MigrationScript.ComputeChecksum("INSERT A;\nINSERT B;"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Migration_commits_its_ledger_entry_with_the_script()
    {
        // ADR-0004 decision 2: script and ledger row are one atomic unit — the entry
        // must travel WITH the script into the provider, not in a later append.
        var path = WriteMigration("V1__seed.sql", "INSERT A;");

        await Runner.RunAsync(_dir, "conn");

        var (script, entries) = Assert.Single(_provider.AtomicExecutions);
        Assert.Equal("INSERT A;", script);
        var entry = Assert.Single(entries);
        Assert.Equal("V1__seed.sql", entry.ObjectName);
        Assert.Equal(MigrationScript.ComputeChecksum(File.ReadAllText(path)), entry.Checksum);
        Assert.True(entry.Succeeded);
    }

    [Fact]
    public async Task Failed_migration_records_a_failure_row_and_stops()
    {
        WriteMigration("V1__ok.sql", "INSERT A;");
        WriteMigration("V2__bad.sql", "FAILING;");
        WriteMigration("V3__after.sql", "INSERT C;");
        var provider = new FakeProvider { Ledger = _ledger, FailOnScriptContaining = "FAILING" };

        var ex = await Assert.ThrowsAsync<MigrationExecutionException>(
            () => new MigrationRunner(provider, _ledger).RunAsync(_dir, "conn"));

        // Run-once makes "which ones already ran" the first question asked, and
        // the answer exists only here.
        Assert.Equal("V2__bad.sql", ex.FileName);
        Assert.Equal(new[] { "V1__ok.sql" }, ex.Applied);
        Assert.Equal(new[] { "INSERT A;" }, provider.ExecutedScripts);   // fail-fast: V3 never ran
        var failure = Assert.Single(_ledger.Entries, e => !e.Succeeded);
        Assert.Equal("V2__bad.sql", failure.ObjectName);
        Assert.Contains("boom", failure.Detail);
    }

    [Fact]
    public async Task Failure_row_write_failure_never_masks_the_original_error()
    {
        WriteMigration("V1__bad.sql", "FAILING;");
        var provider = new FakeProvider { Ledger = _ledger, FailOnScriptContaining = "FAILING" };
        _ledger.AppendThrows = true;

        var ex = await Assert.ThrowsAsync<MigrationExecutionException>(
            () => new MigrationRunner(provider, _ledger).RunAsync(_dir, "conn"));

        Assert.Contains("boom", ex.Message);   // the script error, not "ledger unavailable"
        Assert.Contains("boom", ex.InnerException!.Message);   // and reachable unwrapped
    }

    [Fact]
    public async Task Non_matching_file_names_are_ignored_but_reported()
    {
        WriteMigration("V1__ok.sql", "A;");
        WriteMigration("notes.sql", "not a migration");

        var result = await Runner.RunAsync(_dir, "conn");

        Assert.Equal(new[] { "V1__ok.sql" }, result.Applied);
        Assert.Equal(new[] { "notes.sql" }, result.IgnoredFiles);
    }

    [Fact]
    public async Task A_transactional_providers_non_transactional_migration_signal_is_fatal()
    {
        WriteMigration("V1__boom.sql", "CREATE INDEX CONCURRENTLY ix ON t (c);");
        var provider = new FakeProvider
        {
            Capabilities = new(new[] { "fake" }, ApplyAtomicity.Transactional),
        };
        provider.LintSignals.Add(MigrationLintSignal.NonTransactional);

        var ex = await Assert.ThrowsAsync<MigrationException>(
            () => new MigrationRunner(provider, _ledger).PlanAsync(_dir, "conn"));

        Assert.Contains("V1__boom.sql", ex.Message);
        Assert.Contains("transaction", ex.Message, StringComparison.OrdinalIgnoreCase);
        // This cause's hint is distinct from the CLI's fixed "immutable migrations"
        // wording (that one is wrong here) — it names the actual fix: split the
        // construct out, or drop it.
        Assert.NotNull(ex.Hint);
        Assert.Contains("transaction", ex.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("immutable", ex.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_partial_providers_non_transactional_migration_signal_is_only_a_warning()
    {
        WriteMigration("V1__ok.sql", "CREATE INDEX CONCURRENTLY ix ON t (c);");
        var provider = new FakeProvider();   // default Capabilities: Partial
        provider.LintSignals.Add(MigrationLintSignal.NonTransactional);

        var plan = await new MigrationRunner(provider, _ledger).PlanAsync(_dir, "conn");

        Assert.Contains(plan.Warnings, m => m.Code == "SCHEMORPH109" && m.Text.Contains("V1__ok.sql"));
    }

    /// <summary>
    /// docs/errors.md, «Migration lint»: each signal a provider reports is its own warning code, naming the file.
    /// (NonTransactional is 109 only under a partial provider — the transactional case refuses the plan, above.)
    /// </summary>
    [Theory]
    [InlineData(MigrationLintSignal.Truncate, "SCHEMORPH104", "TRUNCATE")]
    [InlineData(MigrationLintSignal.UnfilteredUpdate, "SCHEMORPH105", "UPDATE without a WHERE")]
    [InlineData(MigrationLintSignal.UnfilteredDelete, "SCHEMORPH105", "DELETE without a WHERE")]
    [InlineData(MigrationLintSignal.PermissionChange, "SCHEMORPH106", "GRANT/REVOKE/DENY")]
    [InlineData(MigrationLintSignal.NonTransactional, "SCHEMORPH109", "cannot run inside a transaction")]
    public async Task Each_lint_signal_is_its_documented_warning(MigrationLintSignal signal, string code, string says)
    {
        WriteMigration("V1__x.sql", "SELECT 1;");
        _provider.LintSignals.Add(signal);

        var plan = await Runner.PlanAsync(_dir, "conn");

        var warning = Assert.Single(plan.Warnings);
        Assert.Equal(("Warning", code), (warning.Severity, warning.Code));
        Assert.StartsWith("V1__x.sql: ", warning.Text);
        Assert.Contains(says, warning.Text);
    }

    [Fact]
    public void Every_lint_signal_has_a_row_above() =>
        Assert.Equal(5, Enum.GetValues<MigrationLintSignal>().Length);   // a new signal needs its own row and code above

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
