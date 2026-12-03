using System.Text.Json;
using System.Text.RegularExpressions;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Core.Tests.Planning;

/// <summary>
/// The serialized plan, key by key, as docs/plan-format.md describes it: every field of its Fields table under the name and in the
/// shape the document gives, the lists that are always present, and what stays out of the document. The model-level tests hold what
/// the values mean; this holds the wire a consumer parses.
/// </summary>
public class PlanJsonContractTests
{
    private const string UpdateScript = "ALTER TABLE [dbo].[Orders] ADD [Note] NVARCHAR (10) NULL; -- the script itself";

    private static readonly Plan Full = new Plan(
        Plan.CurrentFormatVersion,
        new[]
        {
            new PlanAction("dbo.Orders", "Table", PlanOperation.Alter, RiskLevel.Warning,
                Sql: "ALTER TABLE [dbo].[Orders] ADD [Note] NVARCHAR (10) NULL;", Explanation: "altered in place", StatementCount: 1),
            new PlanAction("dbo.Legacy", "Table", PlanOperation.Drop, RiskLevel.Destructive, Explanation: "drops a table that holds data"),
            new PlanAction("dbo.OrderView", "View", PlanOperation.Redefine, RiskLevel.Safe,
                Sql: "CREATE OR ALTER VIEW dbo.OrderView AS SELECT 1 AS One;", Explanation: "checksum differs", StatementCount: 1),
        },
        new[]
        {
            new PlanMessage("Warning", "SCHEMORPH005", "Skipped a file that is not part of the model"),
            new PlanMessage("Warning", "SCHEMORPH102", "dbo.Orders: this change rebuilds the table", "dbo.Orders"),
        },
        ApplyAtomicity.Transactional,
        UpdateScript,
        Excluded: new[]
        {
            new PlanExclusion("dbo.Items", "the column drop is withheld", "ALTER TABLE [dbo].[Items] DROP COLUMN [Tag];"),
            new PlanExclusion("dbo.__SchemorphHistory", "the tool's own ledger"),
        },
        Migrations: new[] { new PlanMigration("V2__seed.sql", "aa11"), new PlanMigration("V3__fill.sql", "bb22") },
        PreScripts: new[] { new PlanMigration("V1__rename.sql", "cc33"), new PlanMigration("V2__split.sql", "dd44") },
        Online: new[] { new OnlineStep("dbo.Orders", "CREATE INDEX CONCURRENTLY ix ON orders (note)") });

    private static JsonElement Render(Plan plan) => JsonDocument.Parse(PlanRenderer.ToJson(plan)).RootElement.Clone();

    [Fact]
    public void Every_documented_top_level_field_is_there_under_its_name()
    {
        var root = Render(Full);

        Assert.Equal(Plan.CurrentFormatVersion, root.GetProperty("formatVersion").GetString());
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), root.GetProperty("planHash").GetString());   // SHA-256, 64 hex
        Assert.Equal(PlanFingerprint.Compute(Full), root.GetProperty("planHash").GetString());
        Assert.Equal("transactional", root.GetProperty("atomicity").GetString());
        Assert.True(root.GetProperty("hasChanges").GetBoolean());
        Assert.True(root.GetProperty("hasDestructiveChanges").GetBoolean());
        foreach (var list in new[] { "changes", "messages", "excluded", "migrations", "pre", "online" })
        {
            Assert.Equal(JsonValueKind.Array, root.GetProperty(list).ValueKind);
        }
    }

    [Fact]
    public void A_change_carries_its_name_type_one_verb_risk_sql_count_and_explanation()
    {
        var changes = Render(Full).GetProperty("changes");

        var alter = changes[0];
        Assert.Equal("dbo.Orders", alter.GetProperty("objectName").GetString());
        Assert.Equal("Table", alter.GetProperty("objectType").GetString());
        Assert.Equal(new[] { "alter" }, alter.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal("warning", alter.GetProperty("risk").GetString());
        Assert.StartsWith("ALTER TABLE", alter.GetProperty("sql").GetString());
        Assert.Equal(1, alter.GetProperty("statementCount").GetInt32());
        Assert.Equal("altered in place", alter.GetProperty("explanation").GetString());

        // An unattributed change: sql and statementCount are null together.
        var drop = changes[1];
        Assert.Equal(new[] { "drop" }, drop.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal("destructive", drop.GetProperty("risk").GetString());
        Assert.Equal(JsonValueKind.Null, drop.GetProperty("sql").ValueKind);
        Assert.Equal(JsonValueKind.Null, drop.GetProperty("statementCount").ValueKind);

        var redefine = changes[2];
        Assert.Equal(new[] { "redefine" }, redefine.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal("safe", redefine.GetProperty("risk").GetString());
    }

    [Fact]
    public void A_message_carries_severity_code_text_and_an_object_name_that_is_null_when_it_is_about_no_one_object()
    {
        var messages = Render(Full).GetProperty("messages");

        var general = messages[0];
        Assert.Equal("Warning", general.GetProperty("severity").GetString());
        Assert.Equal("SCHEMORPH005", general.GetProperty("code").GetString());
        Assert.Equal("Skipped a file that is not part of the model", general.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, general.GetProperty("objectName").ValueKind);   // written, as null
        Assert.Equal("dbo.Orders", messages[1].GetProperty("objectName").GetString());
    }

    [Fact]
    public void Exclusions_scripts_and_online_steps_are_written_in_order_with_their_fields()
    {
        var root = Render(Full);

        var excluded = root.GetProperty("excluded");
        Assert.Equal("dbo.Items", excluded[0].GetProperty("objectName").GetString());
        Assert.Equal("the column drop is withheld", excluded[0].GetProperty("reason").GetString());
        Assert.Contains("DROP COLUMN", excluded[0].GetProperty("statements").GetString());
        Assert.Equal(JsonValueKind.Null, excluded[1].GetProperty("statements").ValueKind);   // the whole object is excluded

        foreach (var (list, expected) in new[]
                 {
                     ("migrations", new[] { ("V2__seed.sql", "aa11"), ("V3__fill.sql", "bb22") }),
                     ("pre", new[] { ("V1__rename.sql", "cc33"), ("V2__split.sql", "dd44") }),
                 })
        {
            var items = root.GetProperty(list).EnumerateArray()
                .Select(m => (m.GetProperty("fileName").GetString(), m.GetProperty("checksum").GetString()));
            Assert.Equal(expected.Select(e => ((string?)e.Item1, (string?)e.Item2)), items);
        }

        var online = Assert.Single(root.GetProperty("online").EnumerateArray());
        Assert.Equal("dbo.Orders", online.GetProperty("objectName").GetString());
        Assert.StartsWith("CREATE INDEX CONCURRENTLY", online.GetProperty("sql").GetString());
    }

    [Fact]
    public void The_lists_are_present_and_empty_when_there_is_nothing_in_them()
    {
        var root = Render(new Plan(Plan.CurrentFormatVersion, Array.Empty<PlanAction>(), Array.Empty<PlanMessage>()));

        Assert.False(root.GetProperty("hasChanges").GetBoolean());
        foreach (var list in new[] { "changes", "messages", "excluded", "migrations", "pre", "online" })
        {
            Assert.Equal(0, root.GetProperty(list).GetArrayLength());
        }
    }

    [Fact]
    public void The_update_script_text_is_not_in_the_document()
    {
        var json = PlanRenderer.ToJson(Full);

        Assert.DoesNotContain("the script itself", json);   // bound by planHash, read through the review script, never embedded
    }

    [Fact]
    public void The_document_states_the_version_the_code_writes()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Schemorph.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var doc = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "plan-format.md"));

        Assert.Contains($"Current version: **`{Plan.CurrentFormatVersion}`**", doc);
        Assert.Contains($"\"formatVersion\": \"{Plan.CurrentFormatVersion}\"", doc);   // the Shape example too
    }
}
