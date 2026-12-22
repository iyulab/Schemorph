namespace Schemorph.Provider.Postgres.Tests;

public class DesiredStateRendererTests
{
    private static PostgresTable Workspaces() => new(
        "sample_app", "Workspaces",
        Columns:
        [
            new PostgresColumn("Id", "uuid", NotNull: true, Default: "gen_random_uuid()"),
            new PostgresColumn("Name", "text", NotNull: true, Default: null),
            new PostgresColumn("CreatedAt", "timestamp with time zone", NotNull: true, Default: "now()"),
        ],
        Constraints:
        [
            new PostgresConstraint("PK_Workspaces", "PRIMARY KEY (\"Id\")"),
            new PostgresConstraint("CK_Workspaces_Status", "CHECK ((\"Status\" = ANY (ARRAY['active'::text, 'suspended'::text])))"),
        ],
        Indexes: [new PostgresIndex("IX_Workspaces_Name", "CREATE UNIQUE INDEX \"IX_Workspaces_Name\" ON sample_app.\"Workspaces\" USING btree (\"Name\")")]);

    [Fact]
    public void One_file_per_table_under_the_conventional_layout()
    {
        var files = DesiredStateRenderer.Render([Workspaces()]);

        var file = Assert.Single(files);
        Assert.Equal("tables/sample_app.Workspaces.sql", file.RelativePath);
    }

    [Fact]
    public void Every_identifier_is_quoted()
    {
        // Postgres folds unquoted identifiers to lower case, so a PascalCase
        // schema that renders unquoted does not round-trip. This is the same
        // defect that eliminated psqldef in the engine spike.
        var sql = DesiredStateRenderer.Render([Workspaces()])[0].Content;

        Assert.Contains("CREATE TABLE \"sample_app\".\"Workspaces\"", sql);
        Assert.Contains("\"Id\" uuid NOT NULL", sql);
        Assert.DoesNotContain("CREATE TABLE sample_app", sql);
    }

    [Fact]
    public void Defaults_and_nullability_render_verbatim_from_the_catalog()
    {
        var sql = DesiredStateRenderer.Render([Workspaces()])[0].Content;

        Assert.Contains("\"Id\" uuid NOT NULL DEFAULT gen_random_uuid()", sql);
        Assert.Contains("\"Name\" text NOT NULL,", sql);
        Assert.Contains("\"CreatedAt\" timestamp with time zone NOT NULL DEFAULT now()", sql);
    }

    [Fact]
    public void Constraints_are_attached_to_their_table_file()
    {
        // Each file is a complete, self-applicable desired state — the same rule
        // the SQL Server renderer follows by folding constraints into the table.
        var sql = DesiredStateRenderer.Render([Workspaces()])[0].Content;

        Assert.Contains(
            "ALTER TABLE \"sample_app\".\"Workspaces\" ADD CONSTRAINT \"PK_Workspaces\" PRIMARY KEY (\"Id\");",
            sql);
        Assert.Contains("ADD CONSTRAINT \"CK_Workspaces_Status\" CHECK", sql);
    }

    [Fact]
    public void Index_statements_are_emitted_as_the_catalog_gave_them()
    {
        var sql = DesiredStateRenderer.Render([Workspaces()])[0].Content;

        Assert.Contains("CREATE UNIQUE INDEX \"IX_Workspaces_Name\"", sql);
        Assert.EndsWith(";\n", sql.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void No_TSql_batch_separators_leak_into_Postgres_output()
    {
        var sql = DesiredStateRenderer.Render([Workspaces()])[0].Content;

        Assert.DoesNotContain("GO", sql, StringComparison.Ordinal);
    }

    /// <summary>
    /// Backs the round-trip-stability half of the desired-state format contract
    /// (docs/desired-state-format.md) — a consumer diffing its own copy of rendered
    /// output against a fresh <c>inspect</c> to answer "does my ORM model match the
    /// deployed schema" can only trust that comparison if the renderer itself is a
    /// pure function of the catalog state it was given, never picking up incidental
    /// nondeterminism (dictionary/hash-set enumeration order, etc.) of its own.
    /// </summary>
    [Fact]
    public void Rendering_the_same_table_twice_is_byte_identical()
    {
        var first = DesiredStateRenderer.Render([Workspaces()]);
        var second = DesiredStateRenderer.Render([Workspaces()]);

        Assert.Equal(first.Select(f => f.RelativePath), second.Select(f => f.RelativePath));
        Assert.Equal(first.Select(f => f.Content), second.Select(f => f.Content));
    }

    /// <summary>Two machines of different systems render the same bytes: no line end is the running system's.</summary>
    [Fact]
    public void Every_line_ends_with_a_line_feed_alone()
    {
        var invalid = Workspaces() with
        {
            Indexes = [new PostgresIndex("ix", "CREATE INDEX ix ON workspaces USING btree (id)", IsValid: false)],
        };

        foreach (var table in new[] { Workspaces(), invalid, new PostgresTable("public", "bare", [], [], []) })
        {
            var sql = DesiredStateRenderer.Render([table])[0].Content;

            Assert.DoesNotContain('\r', sql);
            Assert.EndsWith(";\n", sql);
        }
    }

    [Fact]
    public void An_embedded_quote_in_an_identifier_is_doubled()
    {
        var table = new PostgresTable("public", "we\"ird", [new PostgresColumn("c", "text", false, null)], [], []);

        var sql = DesiredStateRenderer.Render([table])[0].Content;

        Assert.Contains("\"we\"\"ird\"", sql);
    }

    [Fact]
    public void A_table_with_no_columns_still_renders_valid_sql()
    {
        // Postgres allows zero-column tables; rendering must not emit a dangling
        // comma or an empty parenthesis pair that fails to parse.
        var table = new PostgresTable("public", "Empty", [], [], []);

        var sql = DesiredStateRenderer.Render([table])[0].Content;

        Assert.Contains("CREATE TABLE \"public\".\"Empty\" ();", sql);
    }

    [Fact]
    public void A_generated_column_renders_as_generated_not_as_default()
    {
        // The catalog stores the generation expression in the DEFAULT slot;
        // rendering it as DEFAULT is wrong SQL.
        var table = new PostgresTable("public", "Prices",
            [new PostgresColumn("Total", "numeric", NotNull: true, Default: null,
                GeneratedAs: "(\"Price\" * \"Qty\")")],
            [], []);

        var sql = DesiredStateRenderer.Render([table])[0].Content;

        Assert.Contains("\"Total\" numeric NOT NULL GENERATED ALWAYS AS ((\"Price\" * \"Qty\")) STORED", sql);
        Assert.DoesNotContain("DEFAULT", sql);
    }

    [Theory]
    [InlineData(PostgresIdentity.Always, "GENERATED ALWAYS AS IDENTITY")]
    [InlineData(PostgresIdentity.ByDefault, "GENERATED BY DEFAULT AS IDENTITY")]
    public void An_identity_column_renders_its_identity_clause(PostgresIdentity identity, string clause)
    {
        var table = new PostgresTable("public", "T",
            [new PostgresColumn("Id", "bigint", NotNull: true, Default: null, Identity: identity)],
            [], []);

        var sql = DesiredStateRenderer.Render([table])[0].Content;

        Assert.Contains($"\"Id\" bigint NOT NULL {clause}", sql);
        Assert.DoesNotContain("(", sql.Split(clause)[1].Split('\n')[0]);   // no empty option list
    }

    [Fact]
    public void Non_default_identity_options_survive_the_round_trip()
    {
        var table = new PostgresTable("public", "T",
            [new PostgresColumn("Id", "integer", NotNull: true, Default: null,
                Identity: PostgresIdentity.ByDefault, IdentityOptions: "INCREMENT BY 5 START WITH 100")],
            [], []);

        var sql = DesiredStateRenderer.Render([table])[0].Content;

        Assert.Contains("GENERATED BY DEFAULT AS IDENTITY (INCREMENT BY 5 START WITH 100)", sql);
    }

    [Fact]
    public void A_file_name_never_carries_identifier_characters_the_file_system_rejects()
    {
        // The SQL content must keep the identifier exact; only the file NAME is
        // sanitized (a quoted identifier like we"ird is a valid Postgres name
        // and an invalid Windows file name).
        var table = new PostgresTable("public", "we\"ird", [new PostgresColumn("c", "text", false, null)], [], []);

        var file = DesiredStateRenderer.Render([table])[0];

        Assert.DoesNotContain("\"", Path.GetFileName(file.RelativePath));
        Assert.StartsWith("tables/public.we_ird-", file.RelativePath);
        Assert.Contains("\"we\"\"ird\"", file.Content);   // content untouched
    }
}
