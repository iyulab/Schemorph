namespace Schemorph.Provider.Postgres.Tests;

public sealed class PostgresScriptTests
{
    [Fact]
    public void A_semicolon_inside_a_body_or_a_literal_does_not_end_the_statement()
    {
        const string atomic = "CREATE FUNCTION f() RETURNS integer LANGUAGE sql BEGIN ATOMIC SELECT 1; SELECT 2; END";
        const string dollar = "CREATE FUNCTION g() RETURNS integer LANGUAGE sql AS $$SELECT 1; SELECT 2;$$";

        Assert.Equal(
            ["COMMENT ON SCHEMA public IS '한; 글'", atomic, dollar, "SELECT 3"],
            PostgresScript.Statements($"COMMENT ON SCHEMA public IS '한; 글';\n{atomic};\n{dollar};;\nSELECT 3"));
    }

    [Fact]
    public void Text_the_parser_cannot_read_is_left_to_the_engine() => Assert.Empty(PostgresScript.Statements("SELEC 1; SELECT 2"));
}
