using PgSqlParser;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// What a table file can say that no plan carries. The scratch schema accepts any <c>CREATE TABLE</c> and
/// <c>ALTER TABLE</c>, and only what <see cref="CatalogReader"/> reads back is compared and written, so everything else
/// a file says would disappear without a word. The list of what is carried is the closed one: a form this version does
/// not know is reported, not passed over.
/// </summary>
internal static class DeclaredSettings
{
    /// <summary>
    /// The part of <paramref name="statement"/> that has to be refused, or null: applied without it, the table would let
    /// through what its file says it does not (rows, or writes a trigger or rule handles), or not be there.
    /// </summary>
    public static string? Refused(Node statement)
    {
        if (statement.CreateStmt is { Relation.Relpersistence: "t" }) return "a TEMPORARY table";
        if (statement.AlterTableStmt is not { } alter) return null;

        foreach (var command in alter.Cmds.Select(c => c.AlterTableCmd).OfType<AlterTableCmd>())
        {
            switch (command.Subtype)
            {
                case AlterTableType.AtEnableRowSecurity or AlterTableType.AtDisableRowSecurity
                    or AlterTableType.AtForceRowSecurity or AlterTableType.AtNoForceRowSecurity:
                    return "row-level security; it and its policies are access control, set them in a migration";
                case AlterTableType.AtEnableTrig or AlterTableType.AtEnableAlwaysTrig or AlterTableType.AtEnableReplicaTrig
                    or AlterTableType.AtDisableTrig or AlterTableType.AtEnableTrigAll or AlterTableType.AtDisableTrigAll
                    or AlterTableType.AtEnableTrigUser or AlterTableType.AtDisableTrigUser:
                    return "switching a trigger on or off; a declared trigger is on";
                case AlterTableType.AtEnableRule or AlterTableType.AtEnableAlwaysRule
                    or AlterTableType.AtEnableReplicaRule or AlterTableType.AtDisableRule:
                    return "switching a rule on or off";
            }
        }
        return null;
    }

    /// <summary>The settings in <paramref name="statement"/> that are left out of the comparison and of every plan.</summary>
    public static IEnumerable<string> NotCarried(Node statement) => statement switch
    {
        { CreateStmt: { } create } => Of(create),
        { AlterTableStmt: { } alter } => alter.Cmds.Select(c => c.AlterTableCmd).OfType<AlterTableCmd>()
            .SelectMany(command => Of(command, alter.Objtype == ObjectType.ObjectIndex)),
        { IndexStmt.TableSpace.Length: > 0 } => [Tablespace],
        _ => [],
    };

    private const string Tablespace = "TABLESPACE";
    private const string AccessMethod = "a table access method";
    private const string StorageParameters = "storage parameters (WITH, SET, RESET)";

    private static IEnumerable<string> Of(CreateStmt create)
    {
        if (create.Options.Count > 0) yield return StorageParameters;
        if (create.Tablespacename.Length > 0) yield return Tablespace;
        if (create.AccessMethod.Length > 0) yield return AccessMethod;
        if (create.OfTypename is not null) yield return "OF a composite type";
        if (create.Partspec is not null && create.Relation.Relpersistence == "u")
            yield return "UNLOGGED on a partitioned table (declare it on each partition)";
        foreach (var setting in create.TableElts.SelectMany(OfElement)) yield return setting;
    }

    private static IEnumerable<string> Of(AlterTableCmd command, bool onIndex) => command.Subtype switch
    {
        AlterTableType.AtAddColumn or AlterTableType.AtAddConstraint => command.Def is { } added ? OfElement(added) : [],

        // Read back from the catalog, whatever they did to the table.
        AlterTableType.AtColumnDefault or AlterTableType.AtSetNotNull or AlterTableType.AtDropNotNull
            or AlterTableType.AtSetExpression or AlterTableType.AtDropExpression
            or AlterTableType.AtAlterColumnType or AlterTableType.AtDropColumn
            or AlterTableType.AtAddIdentity or AlterTableType.AtSetIdentity or AlterTableType.AtDropIdentity
            or AlterTableType.AtAlterConstraint or AlterTableType.AtValidateConstraint or AlterTableType.AtDropConstraint
            or AlterTableType.AtSetLogged or AlterTableType.AtSetUnLogged => [],

        AlterTableType.AtSetRelOptions or AlterTableType.AtResetRelOptions or AlterTableType.AtReplaceRelOptions
            => onIndex ? [] : [StorageParameters],   // an index's are part of its definition
        AlterTableType.AtSetTableSpace => [Tablespace],
        AlterTableType.AtSetAccessMethod => [AccessMethod],
        AlterTableType.AtSetStorage => ["STORAGE"],
        AlterTableType.AtSetCompression => ["COMPRESSION"],
        AlterTableType.AtSetStatistics => ["STATISTICS"],
        AlterTableType.AtSetOptions or AlterTableType.AtResetOptions => ["a column's options"],
        AlterTableType.AtReplicaIdentity => ["REPLICA IDENTITY"],
        AlterTableType.AtClusterOn or AlterTableType.AtDropCluster => ["CLUSTER ON"],
        AlterTableType.AtChangeOwner => ["OWNER TO"],
        AlterTableType.AtAddOf or AlterTableType.AtDropOf => ["OF a composite type"],
        var other => [$"ALTER TABLE … {other}"],
    };

    private static IEnumerable<string> OfElement(Node element)
    {
        if (element.ColumnDef is { } column)
        {
            if (column.StorageName.Length > 0) yield return "STORAGE";
            if (column.Compression.Length > 0) yield return "COMPRESSION";
        }
        var constraints = element.ColumnDef?.Constraints.Select(c => c.Constraint) ?? [element.Constraint];
        if (constraints.Any(c => c is { Options.Count: > 0 } or { Indexspace.Length: > 0 } && c.Contype != ConstrType.ConstrIdentity))
            yield return "the parameters or tablespace of a constraint's index";
    }
}
