using Schemorph.Core.Providers;
using Constraint = Schemorph.Provider.SqlServer.ConstraintValidation.Constraint;

namespace Schemorph.Provider.SqlServer.Tests;

/// <summary>Which constraints a plan checks against the rows already there, and with what statement.</summary>
public sealed class ConstraintValidationTests
{
    private const string Named = "CREATE TABLE dbo.T (Id INT NOT NULL, N INT NOT NULL, CONSTRAINT CK_N CHECK (N > 0));";
    private static readonly RawChange Altered = new("Change", "Table", "dbo.T");
    private static readonly RawChange Created = new("Add", "Table", "dbo.T");

    private static ConstraintValidation.Planned Plan(string desired, string? script, RawChange[] changes, params Constraint[] live) =>
        ConstraintValidation.Plan(ConstraintValidation.Declared(desired.Split("\nGO\n")), script, changes, live);

    private static Constraint Live(string? name) => new("dbo", "T", name, NoCheck: true);

    [Fact]
    public void A_constraint_added_to_an_existing_table_is_checked_after_the_commit()
    {
        var planned = Plan(Named, "ALTER TABLE [dbo].[T] WITH NOCHECK\n    ADD CONSTRAINT [CK_N] CHECK (N > 0);", [Altered]);

        var step = Assert.Single(planned.Steps);
        Assert.Equal(("dbo.T", "ALTER TABLE [dbo].[T] WITH CHECK CHECK CONSTRAINT [CK_N];"), (step.ObjectName, step.Sql));
        Assert.Empty(planned.OnCreate);
        Assert.Empty(planned.Unreported);
    }

    [Fact]
    public void A_constraint_of_a_created_table_is_checked_with_the_publish_and_shown_in_the_script()
    {
        const string script = "CREATE TABLE [dbo].[T] ([Id] INT);\nGO\nALTER TABLE [dbo].[T] WITH NOCHECK\n    ADD CONSTRAINT [CK_N] CHECK (N > 0);\nGO\n";
        var planned = Plan(Named, script, [Created]);

        Assert.Empty(planned.Steps);
        Assert.EndsWith("WITH CHECK CHECK CONSTRAINT [CK_N];\nGO\n", planned.Script(script));
    }

    [Fact]
    public void A_declared_constraint_the_database_never_checked_is_owed_even_when_nothing_else_changes()
    {
        var planned = Plan(Named, null, [], Live("ck_n"));

        Assert.Equal(Altered, Assert.Single(planned.Unreported));
        Assert.Single(planned.Steps);
        Assert.Equal(1, Assert.Single(planned.ChangeScripts(null)!).StatementCount);
    }

    [Theory]
    [InlineData("CREATE TABLE dbo.T (N INT);\nGO\nALTER TABLE dbo.T WITH NOCHECK ADD CONSTRAINT CK_N CHECK (N > 0);")]
    [InlineData(Named + "\nGO\nALTER TABLE dbo.T NOCHECK CONSTRAINT CK_N;")]
    [InlineData(Named + "\nGO\nALTER TABLE dbo.T NOCHECK CONSTRAINT ALL;")]
    [InlineData("CREATE TABLE dbo.T (N INT, CONSTRAINT CK_Other CHECK (N > 0));")]
    public void A_constraint_the_desired_state_leaves_unchecked_disables_or_does_not_declare_is_not_owed(string desired)
    {
        var added = Plan(desired, "ALTER TABLE [dbo].[T] WITH NOCHECK ADD CONSTRAINT [CK_N] CHECK (N > 0);", [Altered]);
        var live = Plan(desired, null, [], Live("CK_N"));

        Assert.Empty(added.Steps);
        Assert.Empty(live.Steps);
        Assert.Empty(live.Unreported);
    }

    [Fact]
    public void A_live_constraint_the_script_drops_is_not_owed()
    {
        var planned = Plan(Named, "ALTER TABLE [dbo].[T] DROP CONSTRAINT [CK_N];", [Altered], Live("CK_N"));
        Assert.Empty(planned.Steps);
    }

    [Fact]
    public void An_unchecked_constraint_is_written_without_a_check_of_the_rows() =>
        Assert.Equal("ALTER TABLE [dbo].[T] WITH NOCHECK\n    ADD CONSTRAINT [CK_N] CHECK (N > 0 AND X = ' ADD CONSTRAINT ');",
            ConstraintValidation.WithNoCheck("ALTER TABLE [dbo].[T]\n    ADD CONSTRAINT [CK_N] CHECK (N > 0 AND X = ' ADD CONSTRAINT ');"));

    [Fact]
    public void Constraints_the_engine_names_are_looked_up_when_the_statement_runs()
    {
        const string desired = "CREATE TABLE dbo.T (N INT CHECK (N > 0), P INT REFERENCES dbo.P (Id), CONSTRAINT CK_N CHECK (N < 9));";
        var planned = Plan(desired, "ALTER TABLE [dbo].[T] WITH NOCHECK ADD CHECK (N > 0);", [Altered], Live("CK_N"));

        var sql = Assert.Single(planned.Steps).Sql;
        Assert.StartsWith("ALTER TABLE [dbo].[T] WITH CHECK CHECK CONSTRAINT [CK_N];\nDECLARE @unnamed", sql);
    }
}
