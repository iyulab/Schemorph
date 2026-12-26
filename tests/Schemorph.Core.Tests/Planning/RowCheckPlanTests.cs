using System.Text.Json;
using Schemorph.Core.Planning;

namespace Schemorph.Core.Tests.Planning;

/// <summary>What a plan says about the rows that break the rules it adds, and what it does not change by saying it.</summary>
public class RowCheckPlanTests
{
    private static readonly RowCheck Broken =
        new("dbo.Items", "CK_Code", RowRuleKind.Check, 3, "SELECT 1 /* a */", null);
    private static readonly RowCheck Clean =
        new("dbo.Items", null, RowRuleKind.ForeignKey, 0, "SELECT 2", null);
    private static readonly RowCheck Unknown =
        new("dbo.Items", "CK_New", RowRuleKind.Check, null, "SELECT 3", "Msg 207: Invalid column name 'New'.");

    private static Plan With(params RowCheck[]? checks) => new(Plan.CurrentFormatVersion,
        [new PlanAction("dbo.Items", "Table", PlanOperation.Alter, RiskLevel.Safe, "ALTER TABLE x;", StatementCount: 1)],
        [], UpdateScript: "ALTER TABLE x;") { RowChecks = checks };

    [Fact]
    public void Counting_the_rows_does_not_change_the_hash() =>
        Assert.Equal(PlanFingerprint.Compute(With(null)), PlanFingerprint.Compute(With(Broken, Clean, Unknown)));

    [Fact]
    public void The_json_tells_not_asked_from_nothing_to_count_and_not_counted_from_no_rows()
    {
        static JsonElement Checks(Plan plan) => JsonDocument.Parse(PlanRenderer.ToJson(plan)).RootElement.GetProperty("rowChecks");

        Assert.Equal(JsonValueKind.Null, Checks(With(null)).ValueKind);
        Assert.Equal(0, Checks(With()).GetArrayLength());

        var checks = Checks(With(Broken, Clean, Unknown));
        Assert.Equal("check", checks[0].GetProperty("kind").GetString());
        Assert.Equal(3, checks[0].GetProperty("violations").GetInt64());
        Assert.Equal("foreignKey", checks[1].GetProperty("kind").GetString());
        Assert.Equal(0, checks[1].GetProperty("violations").GetInt64());
        Assert.Equal(JsonValueKind.Null, checks[2].GetProperty("violations").ValueKind);
        Assert.StartsWith("Msg 207", checks[2].GetProperty("reason").GetString());
    }

    [Fact]
    public void The_text_shows_every_rule_and_the_query_of_a_broken_one()
    {
        var text = PlanRenderer.ToText(With(Broken, Clean, Unknown));

        Assert.Contains("3 rule(s) on tables that already exist, 1 broken by rows there now, 1 not counted", text);
        Assert.Contains("CK_Code  3 row(s) break it", text);
        Assert.Contains("SELECT 1", text);
        Assert.Contains("(unnamed)  0 rows", text);
        Assert.Contains("CK_New  not counted: Msg 207", text);
        Assert.DoesNotContain("Row checks", PlanRenderer.ToText(With(null)));
    }

    [Fact]
    public void A_comment_inside_a_query_does_not_end_the_review_documents_own()
    {
        var script = ReviewScriptRenderer.Render(With(Broken), "Server=x", DateTimeOffset.UnixEpoch);

        Assert.Contains("SELECT 1 /* a * /", script);
        Assert.Contains("not part of the planHash", script);
    }
}
