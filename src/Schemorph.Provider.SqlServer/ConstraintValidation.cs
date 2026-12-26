using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.SqlServer;

/// <summary>
/// Plans the statements that check the rows already in a table against its CHECK and FOREIGN KEY constraints.
/// </summary>
/// <remarks>
/// <para>
/// The engine's publish adds every such constraint <c>WITH NOCHECK</c>: it holds for new rows at once, and the rows
/// already there are read by a later statement, once the publish has committed. DacFx can run that statement itself, but
/// then a row that breaks the rule fails an apply whose changes are all committed, and no later comparison finds
/// what is left — it does not compare whether a constraint is trusted, so a constraint nobody ever checked reads as in
/// sync. DacFx is therefore told not to (<c>ScriptNewConstraintValidation</c>), and the statements are planned here,
/// from two sources: the constraints this plan adds, and the declared ones the live database holds unchecked
/// (<c>is_not_trusted</c>), whatever left them so.
/// </para>
/// <para>
/// On a table that already exists they are the plan's <c>online</c> stage (ADR-0009): they run last, so a migration
/// in the same apply can still correct the rows. A table the plan creates is empty, so its constraints are checked as part of
/// the publish.
/// </para>
/// <para>
/// A constraint the desired state itself adds <c>WITH NOCHECK</c>, or disables, is left unchecked. DacFx's model drops
/// the first of these, so both are read from the files.
/// </para>
/// </remarks>
internal static class ConstraintValidation
{
    /// <param name="Steps">The statements for tables that already exist, one per table, in the order they run.</param>
    /// <param name="OnCreate">The statements for tables this plan creates.</param>
    /// <param name="Unreported">Tables with a statement whose own definition the comparison found unchanged.</param>
    internal sealed record Planned(
        IReadOnlyList<OnlineStep> Steps, IReadOnlyList<OnlineStep> OnCreate, IReadOnlyList<RawChange> Unreported)
    {
        /// <summary>The rules behind <see cref="Steps"/>, each with the query that counts the rows breaking it.</summary>
        public IReadOnlyList<RowRule> Rules { get; init; } = [];

        /// <summary>The changes the plan reports: the comparison's, and the tables where only a check is owed.</summary>
        public IReadOnlyList<RawChange> Changes(IReadOnlyList<RawChange> compared) =>
            Unreported.Count == 0 ? compared : [.. compared, .. Unreported];

        /// <summary>The engine's script with what is checked on the tables it creates; the online statements are listed apart from it.</summary>
        public string? Script(string? script) =>
            script is null || OnCreate.Count == 0
                ? script
                : $"{script.TrimEnd()}\n\n{string.Join("\n", OnCreate.Select(s => $"GO\n{s.Sql}"))}\nGO\n";

        /// <summary>Each object's slice with its own statement last.</summary>
        public IReadOnlyList<ChangeScript>? ChangeScripts(IReadOnlyList<ChangeScript>? slices)
        {
            if (Steps.Count + OnCreate.Count == 0) return slices;
            var owed = Steps.Concat(OnCreate).ToDictionary(s => s.ObjectName, StringComparer.OrdinalIgnoreCase);
            var result = (slices ?? []).Select(slice => owed.TryGetValue(slice.ObjectName, out var step)
                ? slice with { Sql = $"{slice.Sql.TrimEnd()}\nGO\n{step.Sql}", StatementCount = slice.StatementCount + 1 }
                : slice).ToList();
            result.AddRange(Unreported.Select(change => new ChangeScript(change.ObjectName, owed[change.ObjectName].Sql, Rebuild: false)));
            return result;
        }
    }

    /// <summary>One constraint: its table, and its name — null when the engine names it.</summary>
    internal sealed record Constraint(string Schema, string Table, string? Name, bool NoCheck)
    {
        public string TableName => $"{Schema}.{Table}";

        /// <summary>The query that counts the rows breaking it; null for one read from the database, which has no declaration here.</summary>
        public RowRule? Rule { get; init; }
    }

    public static Planned Plan(
        IEnumerable<string> desiredBatches, string? updateScript, IReadOnlyList<RawChange> changes,
        string connectionString, CancellationToken cancellationToken)
    {
        var declared = Declared(desiredBatches);
        return declared.Count == 0
            ? new Planned([], [], [])
            : Plan(declared, updateScript, changes, ReadUnchecked(connectionString, cancellationToken));
    }

    internal static Planned Plan(
        IReadOnlyList<Constraint> declared, string? updateScript, IReadOnlyList<RawChange> changes, IReadOnlyList<Constraint> unchecked_)
    {
        var ignoreCase = StringComparer.OrdinalIgnoreCase;
        var byTable = declared.GroupBy(c => c.TableName, ignoreCase).ToDictionary(g => g.Key, g => g.ToList(), ignoreCase);

        // Whether the desired state wants the constraint checked. One the engine named cannot be told from its
        // siblings by name, so it is checked only when every unnamed one on the table is.
        bool Wanted(Constraint c)
        {
            if (!byTable.TryGetValue(c.TableName, out var own)) return false;
            if (c.Name is not null && own.FirstOrDefault(d => ignoreCase.Equals(d.Name, c.Name)) is { } named) return !named.NoCheck;
            var unnamed = own.Where(d => d.Name is null).ToList();
            return unnamed.Count > 0 && unnamed.All(d => !d.NoCheck);
        }

        var script = updateScript is null ? [] : Batches(updateScript);
        var added = script.SelectMany(AddedBy).Where(Wanted).ToList();
        // A live constraint the script drops is gone, or added again, by the time these statements run.
        var dropped = script.OfType<AlterTableDropTableElementStatement>()
            .SelectMany(s => s.AlterTableDropTableElements.Where(e => e.Name is not null)
                .Select(e => $"{TableOf(s.SchemaObjectName).Schema}.{TableOf(s.SchemaObjectName).Table}.{e.Name.Value}"))
            .ToHashSet(ignoreCase);
        var owed = unchecked_.Where(c => !dropped.Contains($"{c.TableName}.{c.Name}") && Wanted(c));

        var toCheck = added.Concat(owed).ToList();
        var steps = toCheck
            .GroupBy(c => c.TableName, ignoreCase)
            .Select(g => new OnlineStep(g.Key, Statement(g.First(), g.Select(c => c.Name))))
            .ToList();

        var created = changes.Where(c => c is { Operation: "Add", ObjectType: "Table" }).Select(c => c.ObjectName).ToHashSet(ignoreCase);
        // By declaration. An unnamed one stands for every unnamed one of its table: which of them is new cannot be told.
        // Each carries its table's name as the change does, which can differ in case from the file's.
        string Reported(string table) => changes.Select(c => c.ObjectName).FirstOrDefault(n => ignoreCase.Equals(n, table)) ?? table;
        var rules = toCheck.Where(c => !created.Contains(c.TableName))
            .SelectMany(c => byTable[c.TableName].Where(d => c.Name is null ? d.Name is null : ignoreCase.Equals(d.Name, c.Name))
                .Select(d => d.Rule).OfType<RowRule>().Select(r => r with { ObjectName = Reported(c.TableName) }))
            .Distinct().ToList();
        var reported = changes.Select(c => c.ObjectName).ToHashSet(ignoreCase);
        return new Planned(
            steps.Where(s => !created.Contains(s.ObjectName)).ToList(),
            steps.Where(s => created.Contains(s.ObjectName)).ToList(),
            steps.Where(s => !reported.Contains(s.ObjectName)).Select(s => new RawChange("Change", "Table", s.ObjectName)).ToList())
        {
            Rules = rules,
        };
    }

    private static string Statement(Constraint table, IEnumerable<string?> names)
    {
        var target = $"{Quote(table.Schema)}.{Quote(table.Table)}";
        var all = names.ToList();
        var named = all.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Select(Quote).ToList();
        var statements = new List<string>();
        if (named.Count > 0) statements.Add($"ALTER TABLE {target} WITH CHECK CHECK CONSTRAINT {string.Join(", ", named)};");
        if (all.Contains(null))
        {
            // The engine gives these their names when it adds them, so the statement looks them up when it runs.
            var literal = target.Replace("'", "''", StringComparison.Ordinal);
            statements.Add($"""
                DECLARE @unnamed nvarchar(max);
                SELECT @unnamed = ISNULL(@unnamed + N', ', N'') + QUOTENAME(c.name)
                FROM (SELECT name, parent_object_id, is_system_named, is_not_trusted, is_disabled FROM sys.check_constraints
                      UNION ALL
                      SELECT name, parent_object_id, is_system_named, is_not_trusted, is_disabled FROM sys.foreign_keys) AS c
                WHERE c.parent_object_id = OBJECT_ID(N'{literal}') AND c.is_system_named = 1 AND c.is_not_trusted = 1 AND c.is_disabled = 0;
                IF @unnamed IS NOT NULL EXEC (N'ALTER TABLE {literal} WITH CHECK CHECK CONSTRAINT ' + @unnamed + N';');
                """.ReplaceLineEndings("\n"));
        }
        return string.Join("\n", statements);
    }

    /// <summary>
    /// The CHECK and FOREIGN KEY constraints a desired state declares. One it also disables
    /// (<c>ALTER TABLE … NOCHECK CONSTRAINT</c>) is not to be checked: the statement that checks a constraint enables it.
    /// </summary>
    internal static IReadOnlyList<Constraint> Declared(IEnumerable<string> batches)
    {
        var statements = batches.SelectMany(Parse).ToList();
        var disabled = statements.OfType<AlterTableConstraintModificationStatement>()
            .Where(s => s.ConstraintEnforcement == ConstraintEnforcement.NoCheck)
            .Select(s => (Table: TableOf(s.SchemaObjectName), s.All, Names: s.ConstraintNames.Select(n => n.Value).ToList()))
            .ToList();
        bool Disabled(Constraint c) => disabled.Any(d =>
            $"{d.Table.Schema}.{d.Table.Table}".Equals(c.TableName, StringComparison.OrdinalIgnoreCase)
            && (d.All || (c.Name is not null && d.Names.Contains(c.Name, StringComparer.OrdinalIgnoreCase))));
        var keys = statements.SelectMany(PrimaryKeyOf).ToLookup(k => k.Table, k => k.Columns, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string>? KeyOf(SchemaObjectName name) => keys[$"{TableOf(name).Schema}.{TableOf(name).Table}"].FirstOrDefault();
        return statements.SelectMany(s => ConstraintsOf(s).Select(c => new Constraint(c.Schema, c.Table, c.Definition.ConstraintIdentifier?.Value, c.NoCheck)
            {
                Rule = RowRules.Of(c.Schema, c.Table, c.Definition, c.Column, KeyOf),
            }))
            .Select(c => Disabled(c) ? c with { NoCheck = true } : c).ToList();
    }

    private static IEnumerable<Constraint> AddedBy(TSqlStatement statement) =>
        ConstraintsOf(statement).Select(c => new Constraint(c.Schema, c.Table, c.Definition.ConstraintIdentifier?.Value, c.NoCheck));

    private static TableDefinition? DefinitionOf(TSqlStatement statement, out SchemaObjectName? name)
    {
        (name, var definition) = statement switch
        {
            CreateTableStatement create => (create.SchemaObjectName, create.Definition),
            AlterTableAddTableElementStatement add => (add.SchemaObjectName, add.Definition),
            _ => (null, null),
        };
        return definition;
    }

    private static IEnumerable<(string Table, IReadOnlyList<string> Columns)> PrimaryKeyOf(TSqlStatement statement)
    {
        if (DefinitionOf(statement, out var name) is not { } definition || name is null) return [];
        var table = $"{TableOf(name).Schema}.{TableOf(name).Table}";
        return definition.TableConstraints.OfType<UniqueConstraintDefinition>().Where(k => k.IsPrimaryKey)
            .Select(k => (table, (IReadOnlyList<string>)k.Columns.Select(c => c.Column.MultiPartIdentifier.Identifiers[^1].Value).ToList()))
            .Concat(definition.ColumnDefinitions
                .Where(c => c.Constraints.OfType<UniqueConstraintDefinition>().Any(k => k.IsPrimaryKey))
                .Select(c => (table, (IReadOnlyList<string>)[c.ColumnIdentifier.Value])));
    }

    /// <summary>The CHECK and FOREIGN KEY constraints a statement adds; the column is the one an inline constraint is written on.</summary>
    private static IEnumerable<(string Schema, string Table, ConstraintDefinition Definition, string? Column, bool NoCheck)> ConstraintsOf(
        TSqlStatement statement)
    {
        if (DefinitionOf(statement, out var name) is not { } definition || name is null) return [];
        var noCheck = statement is AlterTableAddTableElementStatement { ExistingRowsCheckEnforcement: ConstraintEnforcement.NoCheck };
        var (schema, table) = TableOf(name);
        return definition.TableConstraints.Select(c => (Definition: c, Column: (string?)null))
            .Concat(definition.ColumnDefinitions.SelectMany(c => c.Constraints.Select(k => (Definition: k, Column: (string?)c.ColumnIdentifier.Value))))
            .Where(c => c.Definition is CheckConstraintDefinition or ForeignKeyConstraintDefinition)
            .Select(c => (schema, table, c.Definition, c.Column, noCheck));
    }

    /// <summary>
    /// The enabled constraints the live database has not checked against every row. One marked NOT FOR REPLICATION can
    /// never be trusted, so checking it would owe the same statement forever.
    /// </summary>
    internal static List<Constraint> ReadUnchecked(string connectionString, CancellationToken cancellationToken)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = new SqlCommand("""
            SELECT s.name, t.name, IIF(c.is_system_named = 1, NULL, c.name)
            FROM (SELECT name, parent_object_id, is_system_named, is_not_trusted, is_disabled, is_not_for_replication FROM sys.check_constraints
                  UNION ALL
                  SELECT name, parent_object_id, is_system_named, is_not_trusted, is_disabled, is_not_for_replication FROM sys.foreign_keys) AS c
            JOIN sys.tables t ON t.object_id = c.parent_object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE c.is_not_trusted = 1 AND c.is_disabled = 0 AND c.is_not_for_replication = 0
            ORDER BY s.name, t.name, c.name
            """, connection);
        using var registration = cancellationToken.Register(command.Cancel);
        using var reader = command.ExecuteReader();
        var found = new List<Constraint>();
        while (reader.Read())
        {
            found.Add(new Constraint(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), NoCheck: true));
        }
        return found;
    }

    /// <summary>The engine's <c>ALTER TABLE … ADD CONSTRAINT</c> for a constraint, adding it without checking the rows.</summary>
    internal static string WithNoCheck(string addConstraint) =>
        AddClause.Replace(addConstraint, " WITH NOCHECK$0", count: 1);

    private static readonly System.Text.RegularExpressions.Regex AddClause = new(@"\s+ADD\s+CONSTRAINT\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static List<TSqlStatement> Batches(string script) => SqlBatchSplitter.Split(script).SelectMany(Parse).ToList();

    /// <summary>A batch's statements; none when it does not parse (the engine's script carries SQLCMD lines).</summary>
    private static IEnumerable<TSqlStatement> Parse(string batch)
    {
        // Parsing every batch of a large script to find the few that matter is the expensive way round.
        if (!batch.Contains("TABLE", StringComparison.OrdinalIgnoreCase)) return [];
        using var reader = new StringReader(batch);
        var fragment = new TSql150Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);
        return errors.Count == 0 && fragment is TSqlScript parsed ? parsed.Batches.SelectMany(b => b.Statements) : [];
    }

    private static (string Schema, string Table) TableOf(SchemaObjectName name) =>
        (name.SchemaIdentifier?.Value ?? "dbo", name.BaseIdentifier.Value);

    private static string Quote(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";
}
