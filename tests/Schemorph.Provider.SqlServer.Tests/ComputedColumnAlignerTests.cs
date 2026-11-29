using Schemorph.Provider.SqlServer;
using Xunit;
using Stored = Schemorph.Provider.SqlServer.ComputedColumnAligner.Stored;

namespace Schemorph.Provider.SqlServer.Tests;

/// <summary>
/// What the aligner writes once the engine has answered — the answers are given here, so these run without a server.
/// The engine side (a temporary copy of the table, the catalog read back) is measured by the integration convergence
/// scenario for the same shapes.
/// </summary>
public sealed class ComputedColumnAlignerTests
{
    private const string Table = """
        CREATE TABLE dbo.People (
            Id INT NOT NULL PRIMARY KEY,
            Hours DECIMAL(6, 2) NOT NULL,
            Planned AS (CAST(Hours + Hours AS DECIMAL(8, 2))) PERSISTED,
            Label AS (CONCAT(N'#', Id)) PERSISTED,
            Checked AS (Hours * 2) PERSISTED CONSTRAINT CK_People_Checked CHECK (Checked >= 0)
        );
        """;

    private static readonly Stored PlannedHeld = new("(CONVERT([decimal](8,2),[Hours]+[Hours]))", Persisted: true, Nullable: true);
    private static readonly Stored LabelHeld = new("(concat(N'#',[Id]))", Persisted: true, Nullable: false);

    private static Dictionary<(string, string), Stored> Live(params ((string, string) Key, Stored Value)[] rows)
        => rows.ToDictionary(r => r.Key, r => r.Value);

    private static string Align(IReadOnlyDictionary<(string, string), Stored> live, IReadOnlyDictionary<string, Stored>? probed)
    {
        var batches = new[] { Table };
        var declared = ComputedColumnAligner.Declared(batches);
        return ComputedColumnAligner.Rewrite(batches, declared, live, _ => probed).Single();
    }

    [Fact]
    public void A_column_the_engine_holds_identically_is_written_as_the_engine_holds_it()
    {
        var aligned = Align(
            Live((("dbo.People", "Planned"), PlannedHeld), (("dbo.People", "Label"), LabelHeld)),
            new Dictionary<string, Stored> { ["Planned"] = PlannedHeld, ["Label"] = LabelHeld });

        Assert.Contains("[Planned] AS (CONVERT([decimal](8,2),[Hours]+[Hours])) PERSISTED,", aligned);
        // The engine infers NOT NULL for an expression that cannot be NULL; the comparison needs it said.
        Assert.Contains("[Label] AS (concat(N'#',[Id])) PERSISTED NOT NULL,", aligned);
        // Everything else is the batch as written.
        Assert.Contains("Hours DECIMAL(6, 2) NOT NULL,", aligned);
        Assert.Contains("Checked AS (Hours * 2) PERSISTED CONSTRAINT CK_People_Checked CHECK (Checked >= 0)", aligned);
    }

    [Fact]
    public void A_column_the_engine_would_hold_differently_is_left_as_written()
    {
        var changed = new Stored("(CONVERT([decimal](8,2),[Hours]*(3)))", Persisted: true, Nullable: true);
        var aligned = Align(
            Live((("dbo.People", "Planned"), changed)),
            new Dictionary<string, Stored> { ["Planned"] = PlannedHeld });

        Assert.Equal(Table, aligned);
    }

    [Fact]
    public void A_column_that_carries_a_constraint_is_left_as_written()
    {
        var held = new Stored("([Hours]*(2))", Persisted: true, Nullable: true);
        var aligned = Align(
            Live((("dbo.People", "Checked"), held)),
            new Dictionary<string, Stored> { ["Checked"] = held });

        Assert.Equal(Table, aligned);
    }

    [Fact]
    public void Nothing_changes_when_the_engine_refuses_the_probe_or_the_table_is_new()
    {
        Assert.Equal(Table, Align(Live((("dbo.People", "Planned"), PlannedHeld)), probed: null));
        Assert.Equal(Table, Align(Live(), new Dictionary<string, Stored> { ["Planned"] = PlannedHeld }));
    }

    [Fact]
    public void The_probe_is_the_desired_table_under_a_temporary_name()
    {
        var table = Assert.Single(ComputedColumnAligner.Declared([Table]));
        Assert.Equal("dbo.People", table.Name);
        Assert.StartsWith("CREATE TABLE #schemorph_computed_probe (", table.ProbeScript);
        Assert.Equal(3, table.Computed.Count);
    }
}
