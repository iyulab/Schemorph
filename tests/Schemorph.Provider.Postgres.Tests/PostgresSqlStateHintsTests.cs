namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// The lookup table in isolation — no live server needed. <see cref="PostgresSqlStateHintApplyTests"/>
/// covers one entry end-to-end through a real <c>PostgresException</c>; this covers the rest of
/// the curated allowlist and the "unrecognized code" default.
/// </summary>
public class PostgresSqlStateHintsTests
{
    [Theory]
    [InlineData("2BP01")] // dependent_objects_still_exist
    [InlineData("22001")] // string_data_right_truncation
    [InlineData("22003")] // numeric_value_out_of_range
    [InlineData("23502")] // not_null_violation
    [InlineData("23503")] // foreign_key_violation
    [InlineData("23505")] // unique_violation
    [InlineData("23514")] // check_violation
    [InlineData("23P01")] // exclusion_violation
    [InlineData("25006")] // read_only_sql_transaction
    [InlineData("28000")] // invalid_authorization_specification
    [InlineData("28P01")] // invalid_password
    [InlineData("3D000")] // invalid_catalog_name
    [InlineData("40001")] // serialization_failure
    [InlineData("40P01")] // deadlock_detected
    [InlineData("42501")] // insufficient_privilege
    [InlineData("42703")] // undefined_column
    [InlineData("42883")] // undefined_function
    [InlineData("42P01")] // undefined_table
    [InlineData("42710")] // duplicate_object
    [InlineData("42P07")] // duplicate_table
    [InlineData("53300")] // too_many_connections
    [InlineData("55006")] // object_in_use
    [InlineData("55P03")] // lock_not_available
    [InlineData("57014")] // query_canceled
    public void Every_curated_code_has_a_non_empty_hint(string sqlState)
    {
        var hint = PostgresSqlStateHints.TryGet(sqlState);

        Assert.NotNull(hint);
        Assert.NotEmpty(hint);
    }

    // The documented table is the contract, so it is read rather than copied here: a code curated without a row, or a
    // row whose hint was taken away, fails.
    [Fact]
    public void The_documented_translations_are_the_curated_ones()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Schemorph.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var rows = File.ReadAllLines(Path.Combine(dir!.FullName, "docs", "errors.md"))
            .SkipWhile(l => l != "| What went wrong | SQL Server | PostgreSQL |")
            .Skip(2)
            .TakeWhile(l => l.StartsWith('|'))
            .ToList();

        var documented = rows.SelectMany(r => r.Split('|')[3].Split('`').Where((_, i) => i % 2 == 1));

        Assert.Equal(PostgresSqlStateHints.Codes.Order(StringComparer.Ordinal), documented.Order(StringComparer.Ordinal));
    }

    // An online hint replaces an ordinary one; on a code with no ordinary hint it would be a translation the document leaves out.
    [Fact]
    public void Every_online_hint_replaces_an_ordinary_one()
        => Assert.Subset(PostgresSqlStateHints.Codes.ToHashSet(), PostgresSqlStateHints.OnlineCodes.ToHashSet());

    [Theory]
    [InlineData("XX000")] // internal_error — deliberately not in the allowlist
    [InlineData("08006")] // connection_failure — deliberately not in the allowlist
    [InlineData("")]
    public void An_unrecognized_code_gets_no_guessed_hint(string sqlState)
    {
        Assert.Null(PostgresSqlStateHints.TryGet(sqlState));
    }
}
