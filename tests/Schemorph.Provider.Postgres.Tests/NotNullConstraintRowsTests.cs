namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// PostgreSQL 18 stores a column's NOT NULL in <c>pg_constraint</c> as well as in
/// <c>attnotnull</c>. The column already carries the flag, so the constraint list must not
/// carry the row too, and must carry every other kind.
/// </summary>
public class NotNullConstraintRowsTests
{
    [Fact]
    public void The_constraint_query_leaves_out_not_null_rows()
    {
        Assert.Contains("con.contype <> 'n'", CatalogReader.ConstraintsSql);
    }

    [SkippableFact]
    public async Task Every_other_kind_of_constraint_is_read()
    {
        await using var schema = await PostgresTestSchema.CreateAsync("""
            CREATE TABLE parent (id integer CONSTRAINT pk PRIMARY KEY);
            CREATE TABLE child (a integer NOT NULL, b integer, during int4range,
                CONSTRAINT ck CHECK (a > 0), CONSTRAINT fk FOREIGN KEY (b) REFERENCES parent (id),
                CONSTRAINT uq UNIQUE (a, b), CONSTRAINT ex EXCLUDE USING gist (during WITH &&));
            """);

        var tables = await CatalogReader.ReadTablesAsync(PostgresTestSchema.ServerUrl!, schema.Name);

        Assert.Equal(["ck", "ex", "fk", "uq", "pk"], tables.SelectMany(t => t.Constraints).Select(c => c.Name));
    }
}
