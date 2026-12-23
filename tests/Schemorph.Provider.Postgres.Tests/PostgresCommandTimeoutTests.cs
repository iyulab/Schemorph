using Npgsql;
using Schemorph.Core.Errors;
using Schemorph.Core.Operations;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// A statement that carries out the plan runs as long as it takes: the driver's 30-second default is not a limit a
/// migration should meet. The connection string's own <c>Command Timeout</c> is.
/// </summary>
/// <remarks>
/// Runs while no other test does. A long statement holds a snapshot, and that reaches every other session of the
/// database: CREATE INDEX CONCURRENTLY waits for it, past a lock timeout, and an index build still reads the rows
/// deleted since.
/// </remarks>
[Collection(LongStatementCollection.Name)]
public sealed class PostgresCommandTimeoutTests
{
    [Theory]
    [InlineData("Host=h;Database=d", 0)]
    [InlineData("Host=h;Database=d;Command Timeout=45", 45)]
    [InlineData("Host=h;Database=d;CommandTimeout=45", 45)]
    [InlineData("Host=h;Database=d;command timeout=30", 30)]   // written out, even at the driver's default
    public void Work_has_no_limit_unless_the_connection_string_names_one(string url, int seconds)
        => Assert.Equal(seconds, new NpgsqlConnectionStringBuilder(PostgresCommandTimeout.ForWork(url)).CommandTimeout);

    [Fact]
    public void Nothing_else_in_the_connection_string_changes()
    {
        var worked = new NpgsqlConnectionStringBuilder(
            PostgresCommandTimeout.ForWork("Host=h;Port=6000;Database=d;Username=u;Password='p;w';Search Path=app;Pooling=false"));

        Assert.Equal(("h", 6000, "d", "u", "p;w", "app", false),
            (worked.Host, worked.Port, worked.Database, worked.Username, worked.Password, worked.SearchPath, worked.Pooling));
    }

    [SkippableFact]
    public async Task A_migration_longer_than_the_drivers_default_limit_completes()
    {
        var result = await ApplyMigrationAsync("SELECT pg_sleep(31);", "");
        Assert.True(result.Success, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Text}")));
    }

    [SkippableFact]
    public async Task A_limit_the_connection_string_names_is_kept()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await ApplyMigrationAsync("SELECT pg_sleep(60);", ";Command Timeout=5");
        Assert.False(result.Success);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(55), $"{clock.Elapsed}");
        Assert.Contains("V1__long.sql failed: The statement did not finish within the connection's Command Timeout", result.Errors[0].Text);
        Assert.Null(result.Engine);   // the engine refused nothing
    }

    /// <summary>What the driver throws, on a real server: were it to word its timeout another way, the message would be lost again.</summary>
    [SkippableFact]
    public async Task A_failure_with_no_stage_of_its_own_says_that_the_command_timeout_ended_it()
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");
        await using var connection = new NpgsqlConnection(PostgresTestSchema.ServerUrl + ";Command Timeout=1");
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_sleep(20)", connection);
        var thrown = await Assert.ThrowsAsync<NpgsqlException>(() => command.ExecuteNonQueryAsync());

        var error = SchemorphError.ForException("apply_failed", new InvalidOperationException("outer", thrown), new PostgresProvider());

        Assert.StartsWith("The statement did not finish within the connection's Command Timeout", error.Message);
        Assert.Null(error.Engine);
    }

    [Fact]
    public async Task A_connection_nobody_answers_keeps_the_drivers_own_words()
    {
        using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
        await using var connection = new NpgsqlConnection($"Host=127.0.0.1;Port={port};Username=u;Password=p;Database=d;Timeout=1");
        var thrown = await Assert.ThrowsAsync<NpgsqlException>(() => connection.OpenAsync());

        Assert.IsType<TimeoutException>(thrown.InnerException);
        Assert.Null(new PostgresProvider().DescribeCommandTimeout(thrown));
    }

    private static async Task<ApplyOperation.Outcome> ApplyMigrationAsync(string migration, string urlSuffix)
    {
        Skip.If(PostgresTestSchema.ServerUrl is null, "SCHEMORPH_PG_TEST_URL is not set; Postgres tests need a live server.");

        await using var live = await PostgresTestSchema.CreateAsync("");
        var dir = Directory.CreateTempSubdirectory("schemorph-pg-commandtimeout-").FullName;
        try
        {
            var schema = Directory.CreateDirectory(Path.Combine(dir, "schema", "tables")).FullName;
            var migrations = Directory.CreateDirectory(Path.Combine(dir, "migrations")).FullName;
            await File.WriteAllTextAsync(Path.Combine(schema, "T.sql"), $"CREATE TABLE \"{live.Name}\".\"T\" (\"Id\" integer NOT NULL);");
            await File.WriteAllTextAsync(Path.Combine(migrations, "V1__long.sql"), migration);
            var url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = live.Name }.ConnectionString + urlSuffix;
            return await ApplyOperation.RunAsync(new PostgresProvider(), new PostgresLedgerStore(),
                new ApplyOperation.Request(Path.Combine(dir, "schema"), url, MigrationsDir: migrations));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LongStatementCollection
{
    public const string Name = "long statement";
}
