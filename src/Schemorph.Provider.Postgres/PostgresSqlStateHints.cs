using Npgsql;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// Curated hints for the PostgreSQL SQLSTATE codes a schema operation can actually surface
/// (Appendix A, https://www.postgresql.org/docs/current/errcodes-appendix.html) — not a
/// translation of the ~300-code catalog. They apply wherever an engine error reaches the user —
/// the declarative publish, a re-definition, a migration, a comparison — through
/// <see cref="Describe"/>, which <see cref="PostgresProvider.DescribeEngineError"/> exposes to the
/// core. A code with no entry keeps no hint and is shown as untranslated rather than given a
/// guessed one: a hint for an unfamiliar code would send the reader after the wrong thing, which
/// is worse than the raw message alone.
/// </summary>
internal static class PostgresSqlStateHints
{
    private static readonly IReadOnlyDictionary<string, string> ByCode = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["2BP01"] = "Another object — typically a view — still depends on what this statement drops. " +
                    "Drop or change the dependent object first, then re-run.",
        ["22001"] = "A column was narrowed below the length of data it already holds — shorten or clean " +
                    "the data first, or keep the wider type.",
        ["22003"] = "A value already in the data does not fit the numeric type it is converted to — a column " +
                    "narrowed below the values it holds, or a re-defined view whose cast those values overflow. " +
                    "Widen the type or fix the data first.",
        ["23502"] = "A NOT NULL constraint was added against a column that already has NULLs — " +
                    "backfill the column first, or add it nullable and tighten it once the data is clean. A generated " +
                    "column cannot be backfilled: its expression gives NULL for an existing row — change the expression " +
                    "or the data, or leave the column nullable.",
        ["23503"] = "A foreign key was added or is being enforced against rows that violate it — " +
                    "fix the referencing data first (or add the constraint NOT VALID and validate it later).",
        ["23505"] = "A unique constraint or index was added against a column that already has " +
                    "duplicate values — de-duplicate the data first.",
        ["23514"] = "Rows already there violate a CHECK constraint or a partition bound this adds — bring the data " +
                    "into compliance first (a CHECK can also be added NOT VALID and validated later).",
        ["23P01"] = "An exclusion constraint rejected an existing or incoming row — resolve the " +
                    "conflicting rows first.",
        ["25006"] = "The connection is to a read-only session (e.g. a hot standby replica) — point " +
                    "the URL at the primary.",
        ["28000"] = "Authentication failed — check the role and its permissions in the connection string.",
        ["28P01"] = "Authentication failed — check the password in the connection string.",
        ["3D000"] = "The database named in the connection string does not exist.",
        ["40001"] = "Lost a serialization conflict with concurrent activity on the database — safe to retry.",
        ["40P01"] = "A deadlock was detected against concurrent activity on the database — safe to retry.",
        ["42501"] = "The connecting role lacks a permission this change requires (e.g. CREATE on the " +
                    "schema, or ownership of the object) — grant it, or use a more privileged role.",
        ["42703"] = "References a column that does not exist — check the desired state for a typo, " +
                    "or a statement-ordering issue against a column an earlier statement should have added.",
        ["42883"] = "Calls a function that does not exist with these argument types — check the desired state " +
                    "for a typo, a missing function file, or an argument that needs a cast.",
        ["42P01"] = "References a table that does not exist — check the desired state for a typo, " +
                    "or a statement-ordering issue (a referenced table must already exist earlier in the script).",
        ["42710"] = "The object already exists — this can happen when the live database changed after " +
                    "the plan was reviewed; re-run diff and compare against the current plan before retrying.",
        ["42P07"] = "The table already exists — this can happen when the live database changed after " +
                    "the plan was reviewed; re-run diff and compare against the current plan before retrying.",
        ["53300"] = "The server has no free connection slots — retry once load drops, or raise max_connections.",
        ["55006"] = "The object is locked by another session — retry once that session releases it.",
        ["55P03"] = "A statement waited longer than the lock timeout for a lock another session holds. " +
                    "The apply is one transaction and has rolled back: nothing was applied. Find the session " +
                    "holding the lock (pg_locks, pg_stat_activity), wait for it to finish, then re-run — " +
                    "or raise the lock timeout if the wait is expected.",
        ["57014"] = "The statement exceeded statement_timeout — a full-table rewrite (adding a column " +
                    "with a volatile default, or building an index) can take longer than the default " +
                    "timeout on a large table.",
    };

    /// <summary>
    /// The hints that differ when the statement ran in the online stage (ADR-0009). That stage runs after
    /// the apply's transaction has committed, one statement at a time, so a hint written for a statement
    /// inside the transaction - "has rolled back: nothing was applied" - would be false there. A code absent
    /// here keeps its ordinary hint.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ByCodeOnline = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["23503"] = "Existing rows violate the foreign key. It was added NOT VALID, so it is already enforced for new rows; " +
                    "fix the referencing data, then re-run the same apply - the plan is the validation alone.",
        ["23505"] = "A unique index build found duplicate values. The failed build left an invalid index; the next " +
                    "run drops and rebuilds it. De-duplicate the data, then re-run the same apply.",
        ["23514"] = "Existing rows violate the CHECK constraint. It was added NOT VALID, so it is already enforced for new " +
                    "rows; bring the existing rows into compliance, then re-run the same apply - the plan is the validation alone.",
        ["55P03"] = "A statement of the online stage waited longer than the lock timeout for a lock another session holds. " +
                    "The apply's transactional stages have committed and stay committed; this statement did not run. " +
                    "Find the session holding the lock (pg_locks, pg_stat_activity), wait for it to finish, then re-run " +
                    "the same apply - or raise the lock timeout if the wait is expected.",
    };

    /// <summary>The codes with a hint — the PostgreSQL column of the table in docs/errors.md ("Engine errors").</summary>
    public static IEnumerable<string> Codes => ByCode.Keys;

    /// <summary>The codes whose hint changes in the online stage.</summary>
    public static IEnumerable<string> OnlineCodes => ByCodeOnline.Keys;

    /// <summary>The known hint for <paramref name="sqlState"/>, or <c>null</c> for an unrecognized code.</summary>
    public static string? TryGet(string sqlState) => ByCode.GetValueOrDefault(sqlState);

    /// <summary>
    /// The engine error an exception carries, with its hint when there is one. Uses the
    /// primary message alone (<see cref="PostgresException.MessageText"/>): the exception's own
    /// <see cref="Exception.Message"/> appends the statement position, which names an offset in
    /// SQL the reader never sees.
    /// </summary>
    public static EngineError Describe(PostgresException exception)
        => new(exception.SqlState, exception.MessageText, TryGet(exception.SqlState));

    /// <summary>
    /// The same, for a statement that ran in the online stage: its own hint where the stage changes what
    /// is true (<see cref="ByCodeOnline"/>), the ordinary one otherwise.
    /// </summary>
    public static EngineError DescribeOnline(PostgresException exception)
        => new(exception.SqlState, exception.MessageText,
            ByCodeOnline.GetValueOrDefault(exception.SqlState) ?? TryGet(exception.SqlState));
}
