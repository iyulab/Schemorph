using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// Declarative partitioning is not compared yet: the catalog reads ordinary tables, so a partitioned table was
/// invisible on both sides and its partitions read as ordinary tables. The result was a schema nobody declared —
/// a desired partitioned table was never created and its partition became a standalone table; a live one the
/// desired state does not mention was planned as a DROP of the partition holding its rows; inspect wrote the
/// partition without its parent. Each path now refuses (<c>not_implemented</c>), as an index built CONCURRENTLY is.
/// </summary>
public sealed class PartitionedTableRefusalTests : IAsyncLifetime
{
    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync("""CREATE TABLE "Keep" ("Id" integer PRIMARY KEY);""");
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-partition-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(Path.Combine(_dir, "tables"));
        await DeclareAsync($"""CREATE TABLE "{_live.Name}"."Keep" ("Id" integer PRIMARY KEY);""");
    }

    public async Task DisposeAsync()
    {
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private Task DeclareAsync(string sql, string file = "keep.sql")
        => File.WriteAllTextAsync(Path.Combine(_dir, "tables", file), sql);

    private string Partitioned(string table = "Part") => $"""
        CREATE TABLE "{_live.Name}"."{table}" ("Id" integer NOT NULL, "Day" date NOT NULL) PARTITION BY RANGE ("Day");
        """;

    private string Partition(string table = "Part") => $"""
        CREATE TABLE "{_live.Name}"."{table}_2026" PARTITION OF "{_live.Name}"."{table}" FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
        """;

    private Task<UnsupportedByProviderException> DiffRefusedAsync()
        => Assert.ThrowsAsync<UnsupportedByProviderException>(
            () => DiffOperation.RunAsync(_provider, _ledger, _dir, _url, allowDestructive: true));

    [SkippableFact]
    public async Task A_desired_partitioned_table_is_refused()
    {
        await DeclareAsync(Partitioned(), "part.sql");

        var error = await DiffRefusedAsync();

        Assert.Contains("partition", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("part.sql", error.Message);
    }

    [SkippableFact]
    public async Task A_desired_partition_of_a_table_is_refused()
    {
        await DeclareAsync(Partitioned() + Partition(), "part.sql");

        var error = await DiffRefusedAsync();

        Assert.Contains("part.sql", error.Message);
    }

    [SkippableFact]
    public async Task Attaching_a_partition_in_the_desired_state_is_refused()
    {
        await DeclareAsync(Partitioned() + $"""
            CREATE TABLE "{_live.Name}"."Part_2026" ("Id" integer NOT NULL, "Day" date NOT NULL);
            ALTER TABLE "{_live.Name}"."Part" ATTACH PARTITION "{_live.Name}"."Part_2026" FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
            """, "part.sql");

        await DiffRefusedAsync();
    }

    [SkippableFact]
    public async Task A_live_partitioned_table_the_desired_state_does_not_mention_is_refused_not_planned_as_a_drop()
    {
        await PostgresTestSchema.ExecuteAsync(Partitioned() + Partition() +
            $"""INSERT INTO "{_live.Name}"."Part" VALUES (1, '2026-05-01');""");

        var error = await DiffRefusedAsync();

        Assert.Contains("\"Part\"", error.Message);
        Assert.Contains("\"Part_2026\"", error.Message);
        // Nothing ran: the partition and its row are where they were.
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        Assert.Equal(1L, await new NpgsqlCommand("SELECT count(*) FROM \"Part\"", connection).ExecuteScalarAsync());
    }

    [SkippableFact]
    public async Task Apply_refuses_before_running_anything()
    {
        await PostgresTestSchema.ExecuteAsync(Partitioned() + Partition());

        await Assert.ThrowsAsync<UnsupportedByProviderException>(() => ApplyOperation.RunAsync(
            _provider, _ledger, new ApplyOperation.Request(_dir, _url, AllowDestructive: true)));
        await Assert.ThrowsAsync<UnsupportedByProviderException>(() => StatusOperation.RunAsync(
            _provider, _ledger, new StatusOperation.Request(_dir, _url)));

        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        Assert.Equal(1L, await new NpgsqlCommand(
            $"SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{_live.Name}' AND c.relname = 'Part_2026'",
            connection).ExecuteScalarAsync());
    }

    [SkippableFact]
    public async Task Inspect_refuses_rather_than_writing_the_partition_without_its_parent()
    {
        await PostgresTestSchema.ExecuteAsync(Partitioned() + Partition());
        var outDir = Path.Combine(_dir, "inspected");

        var error = await Assert.ThrowsAsync<UnsupportedByProviderException>(
            () => InspectOperation.RunAsync(_provider, _url, outDir));

        Assert.Contains("\"Part\"", error.Message);
        Assert.False(Directory.Exists(outDir));
    }
}
