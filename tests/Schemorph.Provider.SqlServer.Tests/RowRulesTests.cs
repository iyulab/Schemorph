using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.SqlServer.Tests;

/// <summary>The rules a plan adds to a table with rows, and the query that counts the rows breaking each.</summary>
public sealed class RowRulesTests
{
    private static readonly RawChange Altered = new("Change", "Table", "dbo.T");

    private static IReadOnlyList<RowRule> Rules(string desired, string script, params RawChange[] changes) =>
        ConstraintValidation.Plan(ConstraintValidation.Declared(desired.Split("\nGO\n")), script, changes, []).Rules;

    private static string Adding(string constraint) => $"ALTER TABLE [dbo].[T] WITH NOCHECK ADD {constraint};";

    [Fact]
    public void A_check_counts_the_rows_its_condition_is_false_for()
    {
        var rule = Assert.Single(Rules(
            "CREATE TABLE T (N INT NULL, CONSTRAINT CK_N CHECK (N > 0 -- positive\n));", Adding("CONSTRAINT [CK_N] CHECK (N > 0)"), Altered));

        Assert.Equal(("dbo.T", "CK_N", RowRuleKind.Check), (rule.ObjectName, rule.Constraint, rule.Kind));
        Assert.Equal("SELECT COUNT_BIG(*) FROM [dbo].[T] WHERE NOT (N > 0\n)", rule.CountSql);
    }

    [Fact]
    public void A_key_that_names_no_columns_refers_to_the_primary_key_the_files_declare()
    {
        var rule = Assert.Single(Rules(
            "CREATE TABLE dbo.P (A INT, B INT, PRIMARY KEY (A, B));\nGO\n" +
            "CREATE TABLE dbo.T (X INT, Y INT, CONSTRAINT FK_P FOREIGN KEY (X, Y) REFERENCES dbo.P);",
            Adding("CONSTRAINT [FK_P] FOREIGN KEY (X, Y) REFERENCES dbo.P (A, B)"), Altered));

        Assert.Equal(
            "SELECT COUNT_BIG(*) FROM [dbo].[T] AS c WHERE c.[X] IS NOT NULL AND c.[Y] IS NOT NULL " +
            "AND NOT EXISTS (SELECT 1 FROM [dbo].[P] AS p WHERE p.[A] = c.[X] AND p.[B] = c.[Y])", rule.CountSql);
    }

    [Fact]
    public void An_inline_key_is_on_its_own_column()
    {
        var rule = Assert.Single(Rules("CREATE TABLE dbo.T (X INT REFERENCES dbo.P (A));", Adding("FOREIGN KEY (X) REFERENCES dbo.P (A)"), Altered));

        Assert.Null(rule.Constraint);
        Assert.Contains("p.[A] = c.[X]", rule.CountSql);
    }

    [Fact]
    public void A_key_to_a_table_no_file_declares_says_why_it_has_no_query()
    {
        var rule = Assert.Single(Rules("CREATE TABLE dbo.T (X INT, CONSTRAINT FK_P FOREIGN KEY (X) REFERENCES dbo.P);",
            Adding("CONSTRAINT [FK_P] FOREIGN KEY (X) REFERENCES dbo.P"), Altered));

        Assert.Null(rule.CountSql);
        Assert.NotNull(rule.Reason);
    }

    [Fact]
    public void Nothing_is_counted_for_a_created_table_or_a_rule_declared_unchecked()
    {
        const string declared = "CREATE TABLE dbo.T (N INT, CONSTRAINT CK_N CHECK (N > 0));";
        Assert.Empty(Rules(declared, Adding("CONSTRAINT [CK_N] CHECK (N > 0)"), new RawChange("Add", "Table", "dbo.T")));
        Assert.Empty(Rules("CREATE TABLE dbo.T (N INT);\nGO\nALTER TABLE dbo.T WITH NOCHECK ADD CONSTRAINT CK_N CHECK (N > 0);",
            Adding("CONSTRAINT [CK_N] CHECK (N > 0)"), Altered));
    }

    [Fact]
    public void A_rule_carries_the_name_the_change_has() =>
        Assert.Equal("dbo.T", Assert.Single(Rules("CREATE TABLE DBO.t (N INT, CONSTRAINT CK_N CHECK (N > 0));",
            Adding("CONSTRAINT [CK_N] CHECK (N > 0)"), Altered)).ObjectName);
}
