using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// Partitioned tables and partitions are read and compared, each as a table of its own, and not changed yet. So a
/// database that has them can be inspected and managed: what matches its file is in sync, the tables next to it change
/// as always, and a change to the partitioning itself is refused by name before anything runs.
/// </summary>
public sealed class PartitionedTableTests : IAsyncLifetime
{
    // Every way a partition can differ from its parent, and everything the engine derives from the parent on its own:
    // indexes and constraints on each partition, a trigger on each, a foreign key per partition on "Child".
    private const string Database = """
        CREATE TABLE "Keep" ("Id" integer PRIMARY KEY);
        CREATE TABLE "Part" ("Id" integer NOT NULL, "Day" date NOT NULL, "N" integer DEFAULT 1, "Keep" integer REFERENCES "Keep" ("Id"),
            CONSTRAINT "PK_Part" PRIMARY KEY ("Id", "Day"), CONSTRAINT "CK_N" CHECK ("N" IN (1, 2, 7))) PARTITION BY RANGE ("Day");
        CREATE TABLE "Part_2026" PARTITION OF "Part" ("N" DEFAULT 7, CONSTRAINT "CK_Own" CHECK ("Id" < 100))
            FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
        CREATE TABLE "Part_2027" PARTITION OF "Part" FOR VALUES FROM ('2027-01-01') TO ('2028-01-01') PARTITION BY LIST ("Id");
        CREATE TABLE "Part_2027_a" PARTITION OF "Part_2027" FOR VALUES IN (1, 2);
        CREATE TABLE "Part_rest" PARTITION OF "Part" DEFAULT;
        ALTER TABLE "Part_rest" ALTER COLUMN "N" DROP DEFAULT, ALTER COLUMN "N" SET NOT NULL;
        CREATE TABLE "Part_2025" ("Id" integer NOT NULL, "Day" date NOT NULL, "N" integer DEFAULT 1, "Keep" integer,
            CONSTRAINT "CK_N" CHECK ("N" IN (1, 2, 7)));
        CREATE INDEX "IX_2025_N" ON "Part_2025" ("N") WHERE "N" IN (1, 2);
        ALTER TABLE "Part" ATTACH PARTITION "Part_2025" FOR VALUES FROM ('2025-01-01') TO ('2026-01-01');
        CREATE INDEX "IX_N" ON "Part" ("N") WHERE "N" IN (1, 2);
        CREATE INDEX "IX_Own" ON "Part_2026" ("Keep" DESC);
        CREATE TABLE "Spread" ("Id" integer) PARTITION BY HASH ("Id");
        CREATE TABLE "Spread_0" PARTITION OF "Spread" FOR VALUES WITH (MODULUS 2, REMAINDER 0);
        CREATE TABLE "Child" ("Id" integer, "Day" date, CONSTRAINT "FK_Part" FOREIGN KEY ("Id", "Day") REFERENCES "Part" ("Id", "Day"));
        CREATE VIEW "Recent" AS SELECT "Id" FROM "Part_2027";
        CREATE FUNCTION touch() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN RETURN NEW; END$$;
        CREATE TRIGGER "Touch" BEFORE INSERT ON "Part" FOR EACH ROW EXECUTE FUNCTION touch();
        INSERT INTO "Part" ("Id", "Day", "N") VALUES (1, '2026-05-01', 1);
        """;

    private PostgresTestSchema _live = null!;
    private string _url = null!;
    private string _dir = null!;
    private readonly PostgresProvider _provider = new();
    private readonly PostgresLedgerStore _ledger = new();

    public async Task InitializeAsync()
    {
        _live = await PostgresTestSchema.CreateAsync(Database);
        _url = new NpgsqlConnectionStringBuilder(PostgresTestSchema.ServerUrl!) { SearchPath = _live.Name }.ConnectionString;
        _dir = Path.Combine(Path.GetTempPath(), "schemorph-pg-partition-" + Guid.NewGuid().ToString("n")[..8]);
        await InspectOperation.RunAsync(_provider, _url, _dir);
    }

    public async Task DisposeAsync()
    {
        await _live.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string FileOf(string table) => Path.Combine(_dir, "tables", $"{_live.Name}.{table}.sql");

    private async Task EditAsync(string table, string from, string to)
    {
        var text = await File.ReadAllTextAsync(FileOf(table));
        Assert.Contains(from, text);
        await File.WriteAllTextAsync(FileOf(table), text.Replace(from, to));
    }

    private Task ExecuteAsync(string sql) => PostgresTestSchema.ExecuteAsync($"SET search_path TO \"{_live.Name}\"; {sql}");

    // What the comparison planned. A view, function or trigger with no history is re-defined once on any database, and
    // that is not a difference.
    private async Task<IReadOnlyList<string>> PlannedAsync(string? url = null)
    {
        var diff = await DiffOperation.RunAsync(_provider, _ledger, _dir, url ?? _url, allowDestructive: true);
        Assert.True(diff.Success, string.Join("; ", diff.Errors.Select(e => $"{e.Code}: {e.Text}")));
        return [.. diff.Plan!.Actions.Where(a => a.Operation != PlanOperation.Redefine).Select(a => a.ObjectName)];
    }

    private async Task<string> RefusedAsync()
    {
        var diff = await Assert.ThrowsAsync<UnsupportedByProviderException>(
            () => DiffOperation.RunAsync(_provider, _ledger, _dir, _url, allowDestructive: true));
        await Assert.ThrowsAsync<UnsupportedByProviderException>(() => StatusOperation.RunAsync(
            _provider, _ledger, new StatusOperation.Request(_dir, _url)));
        await Assert.ThrowsAsync<UnsupportedByProviderException>(() => ApplyOperation.RunAsync(
            _provider, _ledger, new ApplyOperation.Request(_dir, _url, AllowDestructive: true)));

        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        Assert.Equal(1L, await new NpgsqlCommand("SELECT count(*) FROM \"Part\"", connection).ExecuteScalarAsync());
        return diff.Message;
    }

    [SkippableFact]
    public async Task The_files_inspect_writes_are_in_sync_with_the_database_they_came_from()
    {
        Assert.Empty(await PlannedAsync());

        var schema = $"\"{_live.Name}\"";
        Assert.Equal($"""
            CREATE TABLE {schema}."Part_2026" PARTITION OF {schema}."Part" (
                "N" DEFAULT 7
            ) FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');

            ALTER TABLE {schema}."Part_2026" ADD CONSTRAINT "CK_Own" CHECK (("Id" < 100));

            CREATE INDEX "IX_Own" ON {_live.Name}."Part_2026" USING btree ("Keep" DESC);

            """, (await File.ReadAllTextAsync(FileOf("Part_2026"))).ReplaceLineEndings(), ignoreLineEndingDifferences: true);
        Assert.Contains("\"N\" NOT NULL DEFAULT NULL", await File.ReadAllTextAsync(FileOf("Part_rest")));
        Assert.Contains("TO ('2028-01-01') PARTITION BY LIST (\"Id\");", await File.ReadAllTextAsync(FileOf("Part_2027")));
        Assert.Contains($"CREATE INDEX \"IX_N\" ON {_live.Name}.\"Part\" USING", await File.ReadAllTextAsync(FileOf("Part")));
        // What the engine made for the parent's sake is the parent's: one foreign key on the child, one trigger.
        Assert.Single((await File.ReadAllTextAsync(FileOf("Child"))).Split("FOREIGN KEY").Skip(1));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "triggers")));
    }

    [SkippableFact]
    public async Task The_same_files_build_the_same_schema_in_an_empty_database()
    {
        await using var copy = await PostgresTestSchema.CreateAsync("SELECT 1;");
        foreach (var file in Directory.GetFiles(_dir, "*.sql", SearchOption.AllDirectories))
        {
            await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace(_live.Name, copy.Name));
        }
        string[] order = ["Keep", "Part", "Part_2025", "Part_2026", "Part_2027", "Part_2027_a", "Part_rest", "Spread", "Spread_0", "Child"];
        foreach (var table in order)
        {
            var sql = await File.ReadAllTextAsync(FileOf(table));
            await PostgresTestSchema.ExecuteAsync($"SET search_path TO \"{copy.Name}\"; {sql}");
        }
        foreach (var kind in new[] { "functions", "triggers", "views" })
        {
            foreach (var file in Directory.GetFiles(Path.Combine(_dir, kind)))
                await PostgresTestSchema.ExecuteAsync($"SET search_path TO \"{copy.Name}\"; {await File.ReadAllTextAsync(file)}");
        }

        var url = new NpgsqlConnectionStringBuilder(_url) { SearchPath = copy.Name }.ConnectionString;
        var original = await CatalogReader.ReadTablesAsync(_url, _live.Name, normalizeSameSchemaReferences: true);
        var rebuilt = await CatalogReader.ReadTablesAsync(url, copy.Name, normalizeSameSchemaReferences: true);

        Assert.Empty(Shadow.SnapshotComparer.Compare(original, rebuilt));
        Assert.Empty(await PlannedAsync(url));
    }

    [SkippableFact]
    public async Task A_table_next_to_a_partitioned_one_changes_as_always()
    {
        await EditAsync("Keep", "\"Id\" integer NOT NULL", "\"Id\" integer NOT NULL,\n    \"Note\" text");

        Assert.Equal(["Keep"], await PlannedAsync());
        var outcome = await ApplyOperation.RunAsync(_provider, _ledger, new ApplyOperation.Request(_dir, _url));

        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Empty(await PlannedAsync());
    }

    [SkippableFact]
    public async Task The_order_of_the_statements_in_the_files_does_not_matter()
    {
        // Partitions before their parent, and a key inline in a table the parent itself references.
        foreach (var table in Directory.GetFiles(Path.Combine(_dir, "tables"))) File.Delete(table);
        await ExecuteAsync("""
            DROP VIEW "Recent"; DROP TABLE "Child", "Part", "Keep", "Spread";
            CREATE TABLE "Part" ("Id" integer PRIMARY KEY, "Other" integer) PARTITION BY LIST ("Id");
            CREATE TABLE "Part_1" PARTITION OF "Part" FOR VALUES IN (1);
            CREATE TABLE "Other" ("Id" integer PRIMARY KEY, "Part" integer REFERENCES "Part_1" ("Id"));
            ALTER TABLE "Part" ADD FOREIGN KEY ("Other") REFERENCES "Other" ("Id");
            """);
        Directory.Delete(Path.Combine(_dir, "views"), recursive: true);
        Directory.Delete(Path.Combine(_dir, "triggers"), recursive: true);
        await File.WriteAllTextAsync(FileOf("all"), """
            CREATE TABLE "Part_1" PARTITION OF "Part" FOR VALUES IN (1);
            CREATE TABLE "Part" ("Id" integer PRIMARY KEY, "Other" integer REFERENCES "Other" ("Id")) PARTITION BY LIST ("Id");
            CREATE TABLE "Other" ("Id" integer PRIMARY KEY, "Part" integer REFERENCES "Part_1" ("Id"));
            """);

        Assert.Empty(await PlannedAsync());
    }

    [SkippableTheory]
    [InlineData("Part_2026", "'2027-01-01'", "'2026-07-01'", "\"Part_2026\" (different)")]                      // the bound
    [InlineData("Part_2027", "LIST", "RANGE", "\"Part_2027\" (different)")]                                  // the key
    [InlineData("Part_2026", "DEFAULT 7", "DEFAULT 2", "\"Part_2026\" (different)")]                         // its own default
    [InlineData("Part_2026", "\"Keep\" DESC", "\"Keep\"", "\"Part_2026\" (different)")]                    // its own index
    [InlineData("Part", "\"N\" integer", "\"N\" bigint", "\"Part\" (different)")]                          // the parent's column
    public async Task A_difference_in_the_partitioning_is_refused_by_name(string table, string from, string to, string named)
    {
        if (table == "Part_2027") await File.WriteAllTextAsync(FileOf("Part_2027_a"), "");
        await EditAsync(table, from, to);

        Assert.Contains(named, await RefusedAsync());
    }

    [SkippableFact]
    public async Task A_partition_on_one_side_only_is_refused_not_planned_as_a_drop_or_an_ordinary_table()
    {
        File.Delete(FileOf("Part_2026"));
        await File.WriteAllTextAsync(FileOf("Part_2028"),
            "CREATE TABLE \"Part_2028\" PARTITION OF \"Part\" FOR VALUES FROM ('2028-01-01') TO ('2029-01-01');");

        var message = await RefusedAsync();

        Assert.Contains("\"Part_2026\" (in the database, not declared)", message);
        Assert.Contains("\"Part_2028\" (declared, not in the database)", message);
    }

    [SkippableFact]
    public async Task Attaching_a_partition_in_the_desired_state_is_refused()
    {
        await File.WriteAllTextAsync(FileOf("attach"),
            "ALTER TABLE \"Part\" ATTACH PARTITION \"Part_2029\" FOR VALUES FROM ('2029-01-01') TO ('2030-01-01');");

        var message = await RefusedAsync();

        Assert.Contains("ATTACH PARTITION", message);
        Assert.Contains("attach.sql", message);
    }

    [SkippableFact]
    public async Task A_partition_whose_parent_is_in_another_schema_is_refused()
    {
        await using var other = await PostgresTestSchema.CreateAsync(
            $"CREATE TABLE away PARTITION OF \"{_live.Name}\".\"Part\" FOR VALUES FROM ('2030-01-01') TO ('2031-01-01');");
        var url = new NpgsqlConnectionStringBuilder(_url) { SearchPath = other.Name }.ConnectionString;

        var refusal = await Assert.ThrowsAsync<UnsupportedByProviderException>(
            () => InspectOperation.RunAsync(_provider, url, Path.Combine(_dir, "away")));

        Assert.Contains("\"away\"", refusal.Message);
    }

    /// <summary>The comparison builds the files in a scratch schema; a partition of a real table made there would receive its rows.</summary>
    [SkippableFact]
    public async Task A_file_whose_parent_is_in_another_schema_is_refused()
    {
        await using var other = await PostgresTestSchema.CreateAsync(
            "CREATE TABLE \"Away\" (\"Id\" integer) PARTITION BY LIST (\"Id\");");
        await File.WriteAllTextAsync(FileOf("Stray"),
            $"CREATE TABLE \"Stray\" PARTITION OF \"{other.Name}\".\"Away\" FOR VALUES IN (1);");

        var message = await RefusedAsync();

        Assert.Contains("\"Stray\"", message);
        Assert.Contains($"\"{other.Name}\".", message);
    }

    /// <summary>Inheritance that is not partitioning would be lost without a word: the child reads as a table of its own.</summary>
    [SkippableTheory]
    [InlineData("CREATE TABLE \"Heir\" (\"More\" integer) INHERITS (\"Keep\");")]
    [InlineData("CREATE TABLE \"Heir\" (\"Id\" integer NOT NULL); ALTER TABLE \"Heir\" INHERIT \"Keep\";")]
    public async Task A_table_that_inherits_is_refused_in_a_file_and_in_the_database(string ddl)
    {
        await File.WriteAllTextAsync(FileOf("Heir"), ddl);
        Assert.Contains("Heir.sql", await RefusedAsync());

        File.Delete(FileOf("Heir"));
        await ExecuteAsync(ddl);
        Assert.Contains("\"Heir\"", await RefusedAsync());
        var inspect = await Assert.ThrowsAsync<UnsupportedByProviderException>(
            () => InspectOperation.RunAsync(_provider, _url, Path.Combine(_dir, "again")));
        Assert.Contains("\"Heir\"", inspect.Message);
    }
}
