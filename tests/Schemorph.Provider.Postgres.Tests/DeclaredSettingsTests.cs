using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>A file that declares something no plan carries is told so, or refused; it is never applied as if it had not.</summary>
public sealed class DeclaredSettingsTests
{
    private const string Table = "CREATE TABLE a (id int PRIMARY KEY, name text);";

    private static PostgresDesiredState Load(string sql)
    {
        var directory = Directory.CreateTempSubdirectory("schemorph-pg-settings-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "a.sql"), sql);
            return PostgresDesiredState.Load(directory.FullName);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("CREATE TABLE a (id int) WITH (fillfactor = 70);", "storage parameters")]
    [InlineData("CREATE TABLE a (id int) TABLESPACE fast;", "TABLESPACE")]
    [InlineData("CREATE TABLE a (id int) USING heap;", "access method")]
    [InlineData("CREATE TABLE a (id int PRIMARY KEY WITH (fillfactor = 70));", "a constraint's index")]
    [InlineData("CREATE TABLE a (id int, UNIQUE (id) USING INDEX TABLESPACE fast);", "a constraint's index")]
    [InlineData("CREATE TABLE a (id int, name text COMPRESSION pglz);", "COMPRESSION")]
    [InlineData("CREATE TABLE a (id int, name text STORAGE external);", "STORAGE")]
    [InlineData("CREATE UNLOGGED TABLE a (id int) PARTITION BY RANGE (id);", "UNLOGGED on a partitioned table")]
    [InlineData(Table + "ALTER TABLE a SET (fillfactor = 70);", "storage parameters")]
    [InlineData(Table + "ALTER TABLE a ALTER name SET STORAGE external;", "STORAGE")]
    [InlineData(Table + "ALTER TABLE a ALTER name SET STATISTICS 500;", "STATISTICS")]
    [InlineData(Table + "ALTER TABLE a REPLICA IDENTITY FULL;", "REPLICA IDENTITY")]
    [InlineData(Table + "ALTER TABLE a CLUSTER ON a_pkey;", "CLUSTER ON")]
    [InlineData(Table + "ALTER TABLE a OWNER TO someone;", "OWNER TO")]
    [InlineData(Table + "ALTER TABLE a SET TABLESPACE fast;", "TABLESPACE")]
    [InlineData(Table + "CREATE INDEX ix ON a (name) TABLESPACE fast;", "TABLESPACE")]
    public void A_setting_no_plan_carries_is_named(string sql, string setting)
    {
        var state = Load(sql);

        var warning = Assert.Single(state.Warnings);
        Assert.Equal("SCHEMORPH020", warning.Code);
        Assert.Contains("a.sql", warning.Text);
        Assert.Contains(setting, warning.Text);
        Assert.Single(state.ModelTexts);   // the rest of the file is the desired state as before
    }

    [Theory]
    [InlineData(Table + "ALTER TABLE a ENABLE ROW LEVEL SECURITY;")]
    [InlineData(Table + "ALTER TABLE a FORCE ROW LEVEL SECURITY;")]
    [InlineData(Table + "ALTER TABLE a DISABLE TRIGGER ALL;")]
    [InlineData(Table + "ALTER TABLE a ENABLE ALWAYS TRIGGER tr;")]
    [InlineData(Table + "ALTER TABLE a DISABLE RULE r;")]
    [InlineData("CREATE TEMPORARY TABLE a (id int);")]
    public void What_would_leave_the_table_unlike_its_file_is_refused(string sql)
        => Assert.Contains("a.sql", Assert.Throws<UnsupportedByProviderException>(() => Load(sql)).Message);

    [Theory]
    [InlineData("CREATE UNLOGGED TABLE a (id int GENERATED ALWAYS AS IDENTITY, name text COLLATE \"C\" NOT NULL DEFAULT 'x' UNIQUE, b int REFERENCES a (id));")]
    [InlineData(Table + "ALTER TABLE a ADD COLUMN c int, ALTER c SET DEFAULT 1, ALTER c SET NOT NULL, ALTER name TYPE varchar(9), ADD CONSTRAINT ck CHECK (c > 0) NOT VALID;")]
    [InlineData(Table + "ALTER TABLE a VALIDATE CONSTRAINT a_pkey; ALTER TABLE a DROP CONSTRAINT a_pkey; ALTER TABLE a DROP COLUMN name; ALTER TABLE a SET UNLOGGED;")]
    [InlineData(Table + "CREATE INDEX ix ON a USING btree (name COLLATE \"C\" DESC) INCLUDE (id) WITH (fillfactor = 70) WHERE id > 0; ALTER INDEX ix SET (fillfactor = 80);")]
    public void What_the_comparison_reads_is_declared_without_a_word(string sql) => Assert.Empty(Load(sql).Warnings);
}
