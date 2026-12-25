using Npgsql;
using Schemorph.Core.Operations;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Tests;

/// <summary>
/// Partitioned tables and partitions are read, compared and changed, each as a table of its own. What the engine has no
/// statement for (another key, a table that becomes partitioned) is refused by name before anything runs.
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

    private async Task<ApplyOperation.Outcome> ApplyAsync(bool allowDestructive = false, bool online = false)
        => await ApplyOperation.RunAsync(_provider, _ledger,
            new ApplyOperation.Request(_dir, _url, AllowDestructive: allowDestructive, Online: online));

    private async Task ConvergesAsync(string[] planned, bool online = false)
    {
        Assert.Equal(planned.Order(StringComparer.Ordinal), (await PlannedAsync()).Order(StringComparer.Ordinal));
        var outcome = await ApplyAsync(allowDestructive: true, online);
        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Empty(await PlannedAsync());
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_url);
        await connection.OpenAsync();
        return (T)(await new NpgsqlCommand(sql, connection).ExecuteScalarAsync())!;
    }

    private Task<long> RowsAsync() => ScalarAsync<long>("SELECT count(*) FROM \"Part\"");

    [SkippableTheory]
    [InlineData("Part_2026", "'2027-01-01'", "'2026-07-01'")]                       // the bound
    [InlineData("Part_2026", "DEFAULT 7", "DEFAULT 2")]                             // its own default
    [InlineData("Part_2026", "\"Keep\" DESC", "\"Keep\"")]                          // its own index
    [InlineData("Part_2026", "< 100", "< 200")]                                     // its own constraint
    [InlineData("Part_rest", "\"N\" NOT NULL DEFAULT NULL", "\"N\" DEFAULT NULL")]  // its own NOT NULL goes
    [InlineData("Part_rest", "\"N\" NOT NULL DEFAULT NULL", "\"N\" NOT NULL")]      // back to the parent's default
    [InlineData("Part", "\"N\" integer", "\"N\" bigint")]                           // the parent's column
    [InlineData("Part", "DEFAULT 1", "DEFAULT 2")]                                  // the parent's default
    [InlineData("Part", "\"Keep\" integer", "\"Keep\" integer,\n    \"New\" text")] // a new column
    [InlineData("Part", "\"Keep\" integer", "\"Keep\" integer NOT NULL DEFAULT 1")]
    public async Task A_change_is_planned_on_the_table_that_declares_it_and_converges(string table, string from, string to)
    {
        if (to.EndsWith("NOT NULL DEFAULT 1", StringComparison.Ordinal))
            await ExecuteAsync("INSERT INTO \"Keep\" VALUES (1); UPDATE \"Part\" SET \"Keep\" = 1;");
        await EditAsync(table, from, to);

        await ConvergesAsync([table]);

        Assert.Equal(1L, await RowsAsync());
    }

    [SkippableFact]
    public async Task A_column_dropped_from_the_parent_takes_what_the_partitions_say_about_it()
    {
        await File.WriteAllTextAsync(FileOf("Part"), string.Join("\n", (await File.ReadAllTextAsync(FileOf("Part")))
            .ReplaceLineEndings("\n").Split('\n').Where(l => !l.Contains("\"N\"") && !l.Contains("\"CK_N\""))));
        await EditAsync("Part_2026", "\"N\" DEFAULT 7", "\"Id\" DEFAULT 5");
        await File.WriteAllTextAsync(FileOf("Part_rest"), $"CREATE TABLE \"{_live.Name}\".\"Part_rest\" PARTITION OF \"{_live.Name}\".\"Part\" DEFAULT;");
        var keeps = await ApplyAsync();

        Assert.True(keeps.Success, string.Join("; ", keeps.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Equal(7, await ScalarAsync<int>(
            $"INSERT INTO \"{_live.Name}\".\"Part_2026\" (\"Id\", \"Day\") VALUES (2, '2026-06-01') RETURNING \"N\""));
        await ConvergesAsync(["Part"]);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_index_added_to_the_parent_is_one_change_and_reaches_every_partition(bool online)
    {
        await File.AppendAllTextAsync(FileOf("Part"), $"CREATE INDEX \"IX_Keep\" ON \"{_live.Name}\".\"Part\" (\"Keep\");");

        await ConvergesAsync(["Part"], online);

        // Part, its four partitions and the one below Part_2027. The engine uses the partition's own index where it fits
        // (it does not look at the direction); the online stage names the index it attaches, and leaves that one alone.
        Assert.Equal(6L, await ScalarAsync<long>("SELECT count(*) FROM pg_partition_tree('\"IX_Keep\"')"));
        Assert.Equal(online ? 0L : 1L, await ScalarAsync<long>("SELECT count(*) FROM pg_partition_tree('\"IX_Keep\"') WHERE relid = '\"IX_Own\"'::regclass"));

        // The parent's index takes it along when it goes; the file still declares it.
        await EditAsync("Part", $"CREATE INDEX \"IX_Keep\" ON \"{_live.Name}\".\"Part\" (\"Keep\");", "");
        await ConvergesAsync(online ? ["Part"] : ["Part", "Part_2026"], online);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM pg_class WHERE oid = '\"IX_Own\"'::regclass"));
    }

    private Task DeclareAsync(string table, string index, string on)
        => File.AppendAllTextAsync(FileOf(table), $"\nCREATE INDEX \"{index}\" ON \"{_live.Name}\".\"{table}\" ({on});");

    private Task<bool> IsValidAsync(string index) => ScalarAsync<bool>($"SELECT indisvalid FROM pg_index WHERE indexrelid = '\"{index}\"'::regclass");

    /// <summary>The indexes on partitions that no file declares and no index of the parent's holds.</summary>
    private Task<string> LeftAsync() => ScalarAsync<string>("""
        SELECT coalesce(string_agg(relname, ',' ORDER BY relname), '') FROM pg_class
        WHERE relnamespace = current_schema()::regnamespace AND relkind IN ('i', 'I') AND NOT relispartition AND relname LIKE 'Part\_%\_IX\_New\_%'
        """);

    [SkippableFact]
    public async Task The_online_stage_builds_a_parents_index_partition_by_partition_and_attaches_them_in_one_transaction()
    {
        await DeclareAsync("Part", "IX_New", "\"Keep\"");

        var outcome = await ApplyAsync(online: true);

        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        var steps = outcome.Plan!.Online;
        Assert.All(steps, s => Assert.Equal("Part", s.ObjectName));
        // One per partition that holds rows: the one partitioned again has an index of its own, made with the parent's.
        Assert.Equal(4, steps.Count(s => s.Sql.StartsWith("CREATE INDEX CONCURRENTLY", StringComparison.Ordinal)));
        Assert.Equal(5, steps.Count);
        Assert.StartsWith("BEGIN;\nCREATE INDEX \"IX_New\" ON ONLY \"Part\"", steps[^1].Sql);
        Assert.True(await IsValidAsync("IX_New"));
        Assert.Equal("", await LeftAsync());
        Assert.Empty(await PlannedAsync());
    }

    private async Task<string> FailsHalfwayAsync()
    {
        await ExecuteAsync("INSERT INTO \"Keep\" VALUES (0); INSERT INTO \"Part\" (\"Id\", \"Day\", \"N\", \"Keep\") VALUES (2, '2030-01-01', 1, 0);");
        await DeclareAsync("Part", "IX_New", "(100 / \"Keep\")");

        var failed = await ApplyAsync(online: true);

        Assert.Equal(ApplyOperation.FailureStage.Online, failed.Stage);
        Assert.Equal("22012", failed.Engine!.Code);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM pg_class WHERE relname = 'IX_New' AND relnamespace = current_schema()::regnamespace"));
        // What is left is work done on an index that is still to come: the parent's change, not one of each partition.
        Assert.Equal(["Part"], await PlannedAsync());
        var left = await LeftAsync();
        Assert.Equal(4, left.Split(',').Length);
        return left;
    }

    /// <summary>
    /// Deletes and waits until no transaction can still see the rows. A CREATE INDEX that is not CONCURRENTLY evaluates its
    /// expression for a deleted row that an older transaction may still read, and the tests of the other classes run on
    /// this database at the same time.
    /// </summary>
    private async Task DeleteForEveryoneAsync(string rows)
    {
        var deletedBy = await ScalarAsync<string>($"WITH gone AS (DELETE FROM {rows} RETURNING 1) SELECT pg_current_xact_id()::xid::text FROM gone");
        var older = $"""
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()
                AND greatest(age(backend_xmin), age(backend_xid)) >= age('{deletedBy}'::xid)
            """;
        for (var i = 0; await ScalarAsync<long>(older) > 0; i++)
        {
            Assert.True(i < 600, "a transaction older than the delete stayed open for a minute");
            await Task.Delay(100);
        }
    }

    [SkippableFact]
    public async Task An_online_build_that_failed_goes_on_from_the_partitions_that_are_done()
    {
        var left = await FailsHalfwayAsync();
        await ExecuteAsync("DELETE FROM \"Part\" WHERE \"Id\" = 2;");

        var resumed = await ApplyAsync(online: true);

        Assert.True(resumed.Success, string.Join("; ", resumed.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Collection(resumed.Plan!.Online,
            s => Assert.StartsWith("DROP INDEX CONCURRENTLY", s.Sql),
            s => Assert.StartsWith("CREATE INDEX CONCURRENTLY", s.Sql),
            s => Assert.StartsWith("BEGIN;", s.Sql));
        Assert.Contains("Part_rest", resumed.Plan.Online[1].Sql);
        Assert.True(await IsValidAsync("IX_New"));
        foreach (var name in left.Split(',')) Assert.True(await IsValidAsync(name));
        Assert.Empty(await PlannedAsync());
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_failed_online_build_left_goes_when_the_index_is_built_in_the_transaction_or_given_up(bool givenUp)
    {
        await FailsHalfwayAsync();
        await DeleteForEveryoneAsync("\"Part\" WHERE \"Id\" = 2");
        if (givenUp) await EditAsync("Part", $"CREATE INDEX \"IX_New\" ON \"{_live.Name}\".\"Part\" ((100 / \"Keep\"));", "");

        await ConvergesAsync(givenUp ? ["Part_2025", "Part_2026", "Part_2027_a", "Part_rest"] : ["Part"]);

        Assert.Equal("", await LeftAsync());
    }

    [SkippableFact]
    public async Task An_index_rebuilt_online_is_there_until_the_new_one_replaces_it()
    {
        await DeclareAsync("Part", "IX_New", "\"Keep\"");
        Assert.True((await ApplyAsync(online: true)).Success);
        await EditAsync("Part", "\"Part\" (\"Keep\");", "\"Part\" (\"Keep\", \"Id\");");

        var outcome = await ApplyAsync(online: true);

        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.DoesNotContain("IX_New", outcome.Plan!.UpdateScript ?? "");
        Assert.All(outcome.Plan.Online.SkipLast(1), s => Assert.StartsWith("CREATE INDEX CONCURRENTLY", s.Sql));
        Assert.StartsWith($"BEGIN;\nDROP INDEX \"{_live.Name}\".\"IX_New\";\nCREATE INDEX \"IX_New\" ON ONLY", outcome.Plan.Online[^1].Sql);
        Assert.Equal("", await LeftAsync());
        Assert.Empty(await PlannedAsync());

        // And back: the parts of the first definition are gone, so their names are free again.
        await EditAsync("Part", "\"Part\" (\"Keep\", \"Id\");", "\"Part\" (\"Keep\");");
        await ConvergesAsync(["Part"], online: true);
    }

    [SkippableFact]
    public async Task An_index_a_partition_declares_is_used_where_it_is_the_one_the_parent_wants()
    {
        await DeclareAsync("Part_2025", "IX_2025_Keep", "\"Keep\"");
        await DeclareAsync("Part_2027", "IX_2027_Keep", "\"Keep\"");
        await ConvergesAsync(["Part_2025", "Part_2027"], online: true);
        await DeclareAsync("Part", "IX_New", "\"Keep\"");

        var outcome = await ApplyAsync(online: true);

        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Equal(2, outcome.Plan!.Online.Count(s => s.Sql.Contains("CONCURRENTLY")));
        Assert.Equal(2L, await ScalarAsync<long>(
            "SELECT count(*) FROM pg_partition_tree('\"IX_New\"') WHERE relid IN ('\"IX_2025_Keep\"'::regclass, '\"IX_2027_Keep\"'::regclass)"));
        Assert.Empty(await PlannedAsync());

        // Rebuilt, the parent's takes the partitions' along; the files still declare them.
        await EditAsync("Part", "\"Part\" (\"Keep\");", "\"Part\" (\"Keep\", \"Id\");");
        await ConvergesAsync(["Part", "Part_2025", "Part_2027"], online: true);
    }

    [SkippableFact]
    public async Task A_partition_made_by_the_same_apply_and_one_no_file_declares_get_the_index_too()
    {
        File.Delete(FileOf("Part_2025"));
        await File.WriteAllTextAsync(FileOf("Part_2028"),
            $"CREATE TABLE \"{_live.Name}\".\"Part_2028\" PARTITION OF \"{_live.Name}\".\"Part\" FOR VALUES FROM ('2028-01-01') TO ('2029-01-01');");
        await DeclareAsync("Part", "IX_New", "\"Keep\"");

        var outcome = await ApplyAsync(allowDestructive: false, online: true);

        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.True(await IsValidAsync("IX_New"));
        Assert.Equal(7L, await ScalarAsync<long>("SELECT count(*) FROM pg_partition_tree('\"IX_New\"')"));
        Assert.Equal(["Part_2025"], await PlannedAsync());
    }

    [SkippableFact]
    public async Task Constraints_added_to_the_parent_with_the_online_stage_converge()
    {
        await File.AppendAllTextAsync(FileOf("Part"), $"""
            ALTER TABLE "{_live.Name}"."Part" ADD CONSTRAINT "CK_New" CHECK ("Id" > 0);
            ALTER TABLE "{_live.Name}"."Part" ADD CONSTRAINT "FK_New" FOREIGN KEY ("N") REFERENCES "{_live.Name}"."Keep" ("Id");
            """);
        await ExecuteAsync("INSERT INTO \"Keep\" VALUES (1);");

        await ConvergesAsync(["Part"], online: true);
    }

    [SkippableFact]
    public async Task A_range_can_pass_from_one_partition_to_another()
    {
        await ExecuteAsync("DELETE FROM \"Part\"");
        await EditAsync("Part_2026", "FROM ('2026-01-01') TO ('2027-01-01')", "FROM ('2027-01-01') TO ('2028-01-01')");
        await EditAsync("Part_2027", "FROM ('2027-01-01') TO ('2028-01-01')", "FROM ('2026-01-01') TO ('2027-01-01')");

        await ConvergesAsync(["Part_2026", "Part_2027"]);
    }

    [SkippableFact]
    public async Task A_bound_the_rows_do_not_fit_fails_and_changes_nothing()
    {
        await EditAsync("Part_2026", "'2026-01-01'", "'2026-07-01'");

        var outcome = await ApplyAsync();

        Assert.False(outcome.Success);
        Assert.Equal(1L, await RowsAsync());
        Assert.Equal(["Part_2026"], await PlannedAsync());
    }

    [SkippableFact]
    public async Task The_files_build_an_empty_database()
    {
        await using var copy = await PostgresTestSchema.CreateAsync("SELECT 1;");
        foreach (var file in Directory.GetFiles(_dir, "*.sql", SearchOption.AllDirectories))
            await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace(_live.Name, copy.Name));
        var original = await CatalogReader.ReadTablesAsync(_url, _live.Name, normalizeSameSchemaReferences: true);
        _url = new NpgsqlConnectionStringBuilder(_url) { SearchPath = copy.Name }.ConnectionString;

        await ConvergesAsync(["Child", "Keep", "Part", "Part_2025", "Part_2026", "Part_2027", "Part_2027_a", "Part_rest", "Spread", "Spread_0"]);

        Assert.Empty(Shadow.SnapshotComparer.Compare(
            original, await CatalogReader.ReadTablesAsync(_url, copy.Name, normalizeSameSchemaReferences: true)));
    }

    [SkippableFact]
    public async Task A_partition_no_file_declares_is_dropped_only_when_that_is_allowed()
    {
        File.Delete(FileOf("Part_2026"));

        var kept = await ApplyAsync();
        Assert.Contains(kept.Plan!.Messages, m => m.Code == "SCHEMORPH001");
        Assert.Equal(1L, await RowsAsync());

        await ConvergesAsync(["Part_2026"]);
        Assert.Equal(0L, await RowsAsync());
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conname = 'FK_Part' AND conparentid = 0 AND conrelid = '\"Child\"'::regclass"));
    }

    [SkippableTheory]
    [InlineData("Part_2027", "Part_2027_a")]
    [InlineData("Child", "Part_2026")]   // a row of Child points into the partition
    [InlineData("Child", "Part", "Part_2025", "Part_2026", "Part_2027", "Part_2027_a", "Part_rest")]
    public async Task Partitions_and_what_points_at_them_are_dropped_together(params string[] tables)
    {
        await ExecuteAsync("INSERT INTO \"Child\" VALUES (1, '2026-05-01');");
        foreach (var table in tables) File.Delete(FileOf(table));
        if (tables.Contains("Part_2027")) Directory.Delete(Path.Combine(_dir, "views"), recursive: true);
        if (tables.Contains("Part")) Directory.Delete(Path.Combine(_dir, "triggers"), recursive: true);

        var outcome = await ApplyAsync(allowDestructive: true);

        Assert.True(outcome.Success, string.Join("; ", outcome.Errors.Select(e => $"{e.Code}: {e.Text}")));
        Assert.Empty(await PlannedAsync());
    }

    [SkippableFact]
    public async Task A_partition_added_next_to_a_default_one_is_warned_about_and_fails_when_its_rows_are_there()
    {
        await File.WriteAllTextAsync(FileOf("Part_2028"),
            "CREATE TABLE \"Part_2028\" PARTITION OF \"Part\" FOR VALUES FROM ('2028-01-01') TO ('2029-01-01');");
        await ExecuteAsync("INSERT INTO \"Part\" VALUES (1, '2028-05-01', 1);");

        var diff = await DiffOperation.RunAsync(_provider, _ledger, _dir, _url, allowDestructive: false);
        var warning = Assert.Single(diff.Plan!.Messages, m => m.Code == "SCHEMORPH111");
        Assert.Contains("Part_rest", warning.Text);
        Assert.Contains("Part_2028", warning.Text);
        Assert.False((await ApplyAsync()).Success);

        await ExecuteAsync("DELETE FROM \"Part\" WHERE \"Day\" = '2028-05-01';");
        await ConvergesAsync(["Part_2028"]);
        diff = await DiffOperation.RunAsync(_provider, _ledger, _dir, _url, allowDestructive: false);
        Assert.DoesNotContain(diff.Plan!.Messages, m => m.Code == "SCHEMORPH111");
    }

    [SkippableTheory]
    [InlineData("Part_2027", "LIST", "RANGE", "\"Part_2027\": partitioned differently")]
    [InlineData("Keep", "\n);", "\n) PARTITION BY LIST (\"Id\");", "\"Keep\": partitioned differently")]
    [InlineData("Part_2025", null, "CREATE TABLE \"Part_2025\" (\"Id\" integer);", "\"Part_2025\": a partition of another table, or of none")]
    [InlineData("Part_2026", "\"N\" DEFAULT 7", "\"Keep\" DEFAULT 7", null)]
    public async Task What_takes_a_new_table_is_refused_by_name(string table, string? from, string to, string? named)
    {
        if (table == "Part_2027") await File.WriteAllTextAsync(FileOf("Part_2027_a"), "");
        if (from is null) await File.WriteAllTextAsync(FileOf(table), to);
        else await EditAsync(table, from, to);

        if (named is null) await ConvergesAsync([table]);
        else Assert.Contains(named, await RefusedAsync());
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
