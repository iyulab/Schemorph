# Errors and exit codes

Schemorph's error surface is a machine contract: agents and scripts branch on it.
The shapes below are stable — changes are additive only. The single source of truth
in code is `SchemorphError` (`src/Schemorph.Core/Errors/SchemorphError.cs`); keep
this document and that file in sync.

## Exit codes

Terraform's `-detailed-exitcode` convention:

| Exit | Meaning |
|---|---|
| `0` | Success; for `diff`, additionally: no changes pending |
| `1` | Error (an `error` envelope was written to stderr; an unknown verb prints the usage text there instead) |
| `2` | Success, and work is pending — for `diff`, anything an apply would run (a change, or a pending migration or pre-stage script); for `status`, drift or scripts waiting to run; for `apply`, only the pre-stage ran (the provider plans the rest once it is done — `SCHEMORPH014`) and running it again finishes the work |

## The error envelope

With `--format json`, every failure writes exactly one JSON object to **stderr**:

```json
{
  "error": {
    "kind": "invalid_state",
    "code": "migration_failed",
    "message": "Migration V3__x.sql was modified after being applied (...)",
    "hint": "Applied migrations are immutable; add a new V####__*.sql instead of editing old ones."
  }
}
```

In text mode the same information renders as `error[<code>]: <message> (<hint>)`,
or `error[<code>]: <message>` when there is no hint.

- **`kind`** — stable coarse category. Branch on this.
- **`code`** — the specific failure. Stable, but new codes appear as features do.
- **`message`** / **`hint`** — human-oriented; no stability guarantee, never parse.

Optional fields are **absent, not null**, so an error that has none renders exactly
the four-field object above.

- **`hint`** is omitted when the tool has not established a cause. This is
  deliberate: a hint that names something never checked sends the reader after the
  wrong thing, which is worse than saying nothing.

### Engine errors: `engine`

When the failure is an error the database engine raised — a statement it refused, on any
verb and in any apply stage — the envelope says so. Here a view in the desired state reads a
column its table no longer declares, and `diff` finds it when the engine refuses the view:

```json
{
  "error": {
    "kind": "invalid_state",
    "code": "invalid_desired_state",
    "message": "SCHEMORPH013: NoteBodies (…/views/NoteBodies.sql): the view's file cannot be created against the desired state, so its column change cannot be checked — 42703: column \"Body\" does not exist (References a column that does not exist — check the desired state for a typo, or a statement-ordering issue against a column an earlier statement should have added.)",
    "engine": { "code": "42703", "translated": true }
  }
}
```

- **`engine.code`** — the engine's own code: a PostgreSQL SQLSTATE, or `Msg <number>`
  for SQL Server.
- **`engine.translated`** — whether Schemorph knows what the code means for a schema
  operation. When it does, the translation follows the engine's message, in `message`;
  only a failure that has no hint of its own (one not reported by a stage) carries it as
  the `hint`. When it does not, the engine's message is followed by
  **`untranslated engine error`**: the text is the database's, passed through unchanged,
  and no hint is guessed — the rule above applies to engine errors too.

Translations are curated per provider for the codes a schema operation actually hits.
These are all of them, in the form `engine.code` gives them:

| What went wrong | SQL Server | PostgreSQL |
|---|---|---|
| Existing rows break a constraint being added | `Msg 515` `Msg 547` `Msg 1505` `Msg 2601` `Msg 2627` | `23502` `23503` `23505` `23514` `23P01` |
| A column is narrowed below the data it holds | `Msg 2628` `Msg 8115` `Msg 8152` | `22001` `22003` |
| A column, table or routine it names is missing | `Msg 207` `Msg 208` | `42703` `42P01` `42883` |
| The object already exists | `Msg 1913` `Msg 2714` | `42710` `42P07` |
| Another object depends on it | `Msg 3729` `Msg 4922` `Msg 5074` | `2BP01` |
| A second cascade path | `Msg 1785` | |
| Authentication | `Msg 18456` | `28000` `28P01` |
| Permission | `Msg 229` `Msg 262` | `42501` |
| The database is missing or cannot be opened | `Msg 4060` | `3D000` |
| The database or session is read-only | `Msg 3906` | `25006` |
| Locked by another session | `Msg 1222` | `55006` `55P03` |
| Deadlock, or a conflict with a concurrent change | `Msg 1205` `Msg 3960` | `40P01` `40001` |
| A statement ran out of time | `Msg -2` | `57014` |
| No free connection | | `53300` |

A SQL Server error relayed by a failed publish is coded and translated by the server's own
number, and its message is the server's text without the publish's framing. `engine` is
absent when the failure was not the engine's: a connection nobody answered, or on PostgreSQL a statement
the client gave up on at its `Command Timeout` (the message says so).

### A failed `apply`: `stage` and `committed`

`apply` runs three strategies in order and does **not** roll back across them
([ADR-0004](adr/0004-failure-semantics-and-resume.md)), so what already committed
depends on where it stopped. A failed apply says so:

```json
{
  "error": {
    "kind": "execution",
    "code": "migration_execution_failed",
    "message": "Migration V7__backfill.sql failed: Invalid object name 'dbo.NoSuchTable'.",
    "hint": "Committed before the failure: 8 declarative change(s), 23 re-definition(s), 0 migration(s). Fix the failing object and re-run — apply is convergent; see docs/failure-semantics.md.",
    "stage": "migration",
    "committed": { "declarative": 8, "redefines": 23, "migrations": 0, "pre": 0 }
  }
}
```

- **`stage`** — `desiredState` failures and `planMismatch` never reach the database,
  so they carry no stage; `pre`, `redefine`, `migration` and `online` are the stages that
  can leave work behind. The declarative publish is one transaction: it commits fully or not
  at all. Under `atomicity: "transactional"` (PostgreSQL) there is a fourth stage,
  `commit`: every strategy ran inside one session and only the session's own
  commit failed to confirm, so `committed` counts what *ran*, not what is known to
  have persisted — see
  [failure-semantics.md](failure-semantics.md#commit-acknowledgement-failures).
- **`committed`** — counts, not names, of what the database is **known to hold**. The
  ledger is the per-object record ([failure-semantics.md](failure-semantics.md)
  explains how to read it); this exists so a caller can learn *whether anything
  changed* without querying. Under `atomicity: "transactional"` a `redefine` or
  `migration` stage failure rolls the whole session back, so `committed` is all zero
  there and the hint says "The session was rolled back — nothing was committed",
  naming what ran and was undone; the counts above are the `partial` shape. Only when
  the rollback itself does not confirm do the counts mean "ran", as on `commit`.

Re-running is the resume path — apply converges. Never finish a failed apply by
hand: the ledger is what makes the run-once and redefine contracts hold.

## Over MCP

A failed tool call returns this envelope as its text content **with `isError: true`**, the MCP signal a client
branches on — a model reads it to correct the call and retry. A successful call has no `isError`. A tool call that
leaves out a required argument is answered the same way (`invalid_arguments`, naming the argument or arguments)
rather than with a generic invocation failure; what is required is what `tools/list` advertises in the tool's input
schema. Resources have no envelope channel: a failed read is a protocol error whose message carries the same text.

When the SQL Server provider (the default) rejects a keyword of the connection string — typically a PostgreSQL
string such as `Host=…`, used without `SCHEMORPH_PROVIDER=postgres` — the error's `hint` says so and names the
variable, over MCP and on the command line alike. The provider is never chosen from the connection string; the hint
only points at the variable.

## Kinds

| Kind | Meaning | Sensible reaction |
|---|---|---|
| `usage` | The invocation is wrong (missing/invalid arguments or paths) | Fix the command line |
| `invalid_state` | The desired-state files — or their relationship to recorded history — are wrong | Edit the files; retrying unchanged will fail identically |
| `execution` | The operation failed against the database (connectivity, engine errors) | Inspect the message; retrying can help (apply is safe to re-run, see ADR-0004) |
| `unsupported` | The provider does not support what was asked of it | See [limitations](limitations.md) for what Schemorph does not do |
| `internal` | A code not yet classified — a Schemorph bug if ever observed | Report it |

## Codes

| Code | Kind | Emitted when |
|---|---|---|
| `invalid_arguments` | `usage` | Required options missing, an unknown option, or an option value the verb does not take (e.g. `--format sql` outside `diff`) — over MCP, a tool call that leaves out a required argument (the message names each one) |
| `schema_dir_not_found` | `usage` | `--desired` directory does not exist |
| `migrations_dir_not_found` | `usage` | `--migrations` directory does not exist |
| `pre_dir_not_found` | `usage` | `--pre` directory does not exist |
| `temp_workspace_unavailable` | `usage` | Schemorph could not create the directory it keeps its own intermediate files in (`<TMP>/schemorph`). Point `TMP`/`TEMP` at a writable directory — these files are the tool's, not yours, and it never names them in an error |
| `invalid_desired_state` | `invalid_state` | Desired-state files fail to load or validate (e.g. `SCHEMORPH003/004/007`) — same code on every verb, `diff`/`status`/`apply` alike |
| `migration_failed` | `invalid_state` | Duplicate versions, or an applied migration was edited (tamper detection) — found before any migration runs |
| `redefine_failed` | `invalid_state` | Dependency cycle among programmable objects — found before any re-definition runs |
| `redefine_execution_failed` | `execution` | A re-definition script failed against the database. Carries `stage` and `committed`; under `partial` atomicity the declarative publish had already committed, under `transactional` the session was rolled back and `committed` is zero |
| `migration_execution_failed` | `execution` | A migration script failed against the database. Carries `stage` and `committed` |
| `online_execution_failed` | `execution` | A statement of the online stage failed (PostgreSQL: `apply --online`; SQL Server: the check of the rows already in a table against a CHECK or FOREIGN KEY) after the transactional stages had committed. Carries `stage` (`online`) and `committed`; those stages **stay committed** (never rolled back). The message says how many online statements completed. Re-running the same apply converges - the failed statement leaves an invalid index, or a constraint not checked against every row, that the next plan sees ([failure-semantics.md](failure-semantics.md#the-online-stage-runs-after-the-commit)) |
| `pre_stage_execution_failed` | `execution` | A pre-stage script failed against the database during `apply`. Carries `stage` (`pre`) and `committed` (`pre` counts the scripts that committed — zero under `transactional`, where the session was rolled back). In `diff`, a failing pre-stage script is reported as `invalid_desired_state` with message code `pre_stage_failed` |
| `commit_failed` | `execution` | `atomicity: "transactional"` only: every strategy ran, but the session's own commit did not confirm (e.g. the connection dropped between the last statement and the acknowledgement). Carries `stage: "commit"` and `committed`; whether the database actually kept the work is unknown — see [failure-semantics.md](failure-semantics.md#commit-acknowledgement-failures) |
| `apply_in_progress` | `execution` | Another apply held the target for longer than `--lock-timeout` (MCP `lockTimeout`) let this one wait. Nothing was applied; run the same apply again when the other one is done |
| `plan_mismatch` | `invalid_state` | `apply --expect-plan` (or MCP `expectedPlanHash`): the plan computed at apply time differs from the reviewed fingerprint — nothing was applied; re-run `diff`, review, retry with the new hash |
| `compare_failed` | `execution` | `diff` could not compare (connection, engine error) |
| `apply_failed` | `execution` | `apply` failed (publish errors, script failure, connection) |
| `inspect_failed` | `execution` | `inspect` failed |
| `review_script_unavailable` | `execution` | `diff --format sql`: the plan has declarative changes but no update script was produced for them. No document is emitted — a partial approval artifact is worse than none. The cause is provider-specific, so the message echoes the diagnostic codes the plan carries (e.g. `SCHEMORPH002`) rather than asserting one |
| `not_implemented` | `unsupported` | The provider does not support an option it was given (e.g. `--online` or `--lock-timeout` on SQL Server); the hint names what it does support, when it declares that |

## Provider messages

Distinct from the error envelope: providers attach `SCHEMORPH###`-coded messages to
plans and results (rendered under the plan in text mode, in `messages` in JSON).
Warnings never change the exit code.

| Code | Severity | Meaning |
|---|---|---|
| `SCHEMORPH001` | Warning | Destructive change excluded from the plan (pass `--allow-destructive` to include) |
| `SCHEMORPH002` | Warning | Update-script generation failed (plan is still valid) |
| `SCHEMORPH003` | Error | A programmable object's file could not be turned into its idempotent re-definition. SQL Server: the object cannot be traced back to its file. PostgreSQL: a file classified as one programmable statement cannot be re-read, described, or rendered back by the parser — the last can happen for valid SQL that uses a construct the renderer does not support. The message names the object or file; if the file is valid SQL, report it with that file |
| `SCHEMORPH004` | Error | One file defines more than one programmable object (ADR-0002: one per file), or two files define the same one. On PostgreSQL two routine files with one name are two overloads, and refused only when their argument types are the same — or cannot be told apart before apply (`%TYPE`) |
| `SCHEMORPH005` | Warning | File skipped: SQLCMD syntax marks it as a deploy script, not desired state |
| `SCHEMORPH006` | Warning | File skipped: contains imperative statements (EXEC / DML) — not declarative DDL |
| `SCHEMORPH007` | Error | A `.sql` file failed to parse (file, line, and column are named) |
| `SCHEMORPH008` | Warning | The comparison could not read the target completely. The engine's own reason is echoed in the message. It accompanies an engine error, so the verb fails — see below |
| `SCHEMORPH009` | Error | The comparison reported a change the provider produced no statement for, and names it. Nothing is applied and no plan is emitted — the verb fails. A disagreement inside the provider, not a fault in the desired state; please report it |
| `SCHEMORPH010` | Error | PostgreSQL only: a view's column list changed in a way `CREATE OR REPLACE VIEW` cannot express (rename, reorder, retype, or removal — SQLSTATE 42P16), so the provider planned a DROP+CREATE instead, but an object outside the desired state depends on the view or on a view reading it — another schema's view, a rule, a routine body. The views in the target schema that read it are not a reason: declared ones are dropped with it and re-created from their files, undeclared ones are dropped by the plan anyway. Automatic `CASCADE` is not implemented — drop the named object yourself (or restructure to avoid the incompatible change) and re-run |
| `SCHEMORPH018` | Warning | PostgreSQL only: an overload of a declared routine name has argument types its file no longer declares — what changing a function's arguments leaves behind — but it is kept, because something other than a view in the target schema still uses it (a CHECK constraint, a column default or generation expression, an index expression, a materialized view, a trigger, a routine whose SQL-standard body calls it, a view in another schema). Those refuse the drop (`2BP01`), and the drop runs before the table statements that might change them. The message names the overload and what uses it. Change what uses it to call the declared signature and apply; the next `diff` plans the old overload's drop |
| `SCHEMORPH017` | Warning | SQL Server: a column the desired state no longer declares could not be kept out of the comparison, so the change to its table is withheld whole instead of only the column drop. The message says why — the live definition of the column could not be read back, or the desired state with the column and what hangs on it put back does not validate (e.g. a foreign key on the column points at a table the desired state no longer declares), or the column belongs to a system-versioned table, whose history table the desired state does not declare. What depends on the table is withheld with it (`SCHEMORPH015`). Declare the column again, or enable destructive changes |
| `SCHEMORPH015` | Warning | SQL Server: a change is withheld because it depends on a change that is — e.g. a new table whose foreign key references a table whose change is withheld whole (`SCHEMORPH017`) or is a gated table drop. A column drop alone does not cause it: the comparison is made with the column kept, and what depends on the table runs. The engine leaves a change out only together with what depends on it, so running this one would carry the gated change out with it. The message names the change it waits for; the object is in `excluded[]` with the same reason. Both run once that change is in the plan (`--allow-destructive`), or once the desired state no longer asks for it (declare the column again). Independently of the plan, an apply that finds the engine would still run a change it leaves out publishes nothing (`SCHEMORPH016`) |
| `SCHEMORPH016` | Error | SQL Server: the apply was about to publish, and the engine still carried a change the plan withholds — another change depends on it in a way the plan did not foresee. Nothing is published; the apply fails with `apply_failed` and the history ledger records the refused publish. The message names the withheld change and, where known, what depends on it. Enable destructive changes to apply them together, or change the desired state so nothing in the plan depends on the withheld change. A plan that withholds what depends on its gated changes (`SCHEMORPH015`) does not reach this; if one does, please report it |
| `SCHEMORPH019` | Error | SQL Server: the login cannot write the history table (`dbo.__SchemorphHistory` is missing and it may not create it, or it may not `INSERT` into it). The apply fails with `apply_failed` before anything is published — afterwards the change would stand with no record of it. The message names the missing permission |
| `SCHEMORPH020` | Warning | PostgreSQL only: a table file declares settings the comparison does not read and no plan writes — storage parameters, `TABLESPACE`, `OWNER TO`, `REPLICA IDENTITY` and others ([the list](limitations.md#what-a-postgresql-table-file-does-not-carry)). The message names the file and each setting. The rest of the file is applied. Set them in a migration and take them out of the file |
| `SCHEMORPH014` | Warning | Pre-stage scripts are pending and this provider cannot plan as of after them (SQL Server: the engine compares on a connection of its own, so a script is invisible to the comparison until it commits). The plan is the pre-stage alone; its apply runs the scripts and stops, and the next `diff` plans the rest against the schema they leave. Re-running the same apply converges |
| `SCHEMORPH013` | Error | PostgreSQL only: a view that exists in the database is rebuilt from its file in a scratch schema holding the desired state, to check whether its column change can be applied in place — and the file cannot be built there. The message names the view and its file, then the engine's code and message (e.g. `42703`: a column the desired state does not declare); the error envelope's `engine` field carries the same code. The fault is in the desired state: fix the file and re-run. One failing file does not stop the other views from being checked |
| `SCHEMORPH012` | Warning | A column is added to a table while a column the desired state no longer declares is kept — the drop withheld by the destructive gate, the addition applied alone (on both engines: PostgreSQL withholds the drop statement, SQL Server compares with the column kept). That is how a **renamed** column looks: applied as it stands, the new column arrives empty beside the old one, which keeps the values. If it is a rename, rename the column in the database first, then diff again — or, after the apply, copy the values across before enabling the drop (expand/contract). An unrelated addition and removal in the same table get the same message |
| `SCHEMORPH011` | Warning | The plan creates a table while dropping another that holds data — how a **renamed** table looks in a desired-state diff. The drop is gated as usual (or executed, with `--allow-destructive`), which does not move rows into the new table. If it is a rename, rename the table (and any constraint named after it) in the database first, then diff again. Every table being created is named as a candidate; nothing distinguishes a rename from an unrelated create and drop in the same change set |

#### An incomplete comparison is a failure, not a partial answer

`SCHEMORPH008` never rides a successful plan. The engine reports the incompleteness
as an *error*, and both verbs stop there: `diff` fails with `compare_failed` (exit
`1`), `apply` refuses with `apply_failed` and runs nothing. There is no partial plan and no
`hasChanges: false` for automation to mistake for an in-sync database — a plan
exists only when the whole target was read.

The warning is what names the reason inside that failure, which is why it is worth
reading rather than just the envelope.

#### PostgreSQL: a desired-state statement's own target must match the connection's schema

`diff`/`inspect` on PostgreSQL compare against a scratch schema, not the target directly — the
target schema is whatever the connection's `search_path` resolves to (default `public`). If a
`CREATE TABLE`/`CREATE INDEX ... ON`/`ALTER TABLE` in the desired state is itself schema-qualified
to something other than that resolved schema, the verb refuses naming both schemas (`compare_failed`
from `diff`, `apply_failed` from `apply`), rather than running the statement against the schema it names. Point `search_path` at the
same schema the desired state is qualified to (or leave the desired state unqualified — it is
target-relative when there is no explicit schema). A statement that only *references* another
schema — a foreign key target, for example — is unaffected; that is a supported cross-schema
reference, not this statement's own target.

#### `SCHEMORPH008` fires on an incomplete comparison, not on a missing permission

The warning reports an **effect**: the comparison came back without having read the
whole target. It deliberately does not key on any particular grant, because
permissions turn out not to predict completeness in either direction. Measured
against a live SQL Server, same database and same desired state, differing only in
what the login may read:

| Login | server `VIEW ANY DEFINITION` | database `VIEW DEFINITION` | on the changed object | comparison |
|---|---|---|---|---|
| `db_owner`, no server-scope grant | ✗ | ✓ | ✓ | **complete** |
| `db_datareader` + `DENY VIEW DEFINITION` | ✗ | ✗ | ✗ | **empty** |
| database-scope `GRANT` + object-level `DENY` | ✗ | ✓ | ✗ | **empty** |

The first row is the least-privilege shape this project's own guidance recommends,
and it reads every database object — so firing on "lacks `VIEW ANY DEFINITION`"
warns exactly the setups that are fine. The third row is why checking the
database-scoped permission instead would be worse than the problem: it looks
granted while the comparison still returns nothing, which turns a false alarm into
a silent miss.

DacFx's own warning is narrower than it first reads — it restricts the comparison
"to database scoped elements *if the source is a database*", and this tool's source
is always a dacpac built from the desired-state files. What it does report, in the
incomplete cases only, is an error: *the reverse engineering operation cannot
continue because you do not have View Definition permission on the '…' database* /
*…because you have been denied View Definition permission on at least one object in
the '…' database*. `SCHEMORPH008` fires on that and echoes it verbatim, because the
two reasons need different fixes and guessing between them helps nobody.

**Programmable-object re-definition is a separate path and is not gated by this at
all.** Views, procedures, functions, and triggers go through the idempotent redefine
strategy (ADR-0002), which reads live bodies with its own `sys.sql_modules` query.
That column is visible to any principal with `VIEW DEFINITION` — or `CONTROL` /
`ALTER` / `TAKE OWNERSHIP` — on the object or database ([Metadata visibility configuration](https://learn.microsoft.com/sql/relational-databases/security/metadata-visibility-configuration)),
so a `db_owner` login reads every body through its `CONTROL`. A programmable object
that is *absent* from the plan was reconciled — its live body matched the file —
never "skipped for lack of permission": an unreadable body makes the object
**appear** as a redefine, not vanish. The same check runs again just before an
object in the plan is redefined: when the declarative step had to create it first
(a function that a table's computed column, default or check calls) and the live body
now matches the file, the apply records it as reconciled instead of running it a
second time.

### Safety lint (`SCHEMORPH1xx`)

Lint findings over the plan, in their own code band. Always warnings — they inform
review and are machine-checkable (e.g. a CI policy failing on specific codes), but
never change the exit code; execution gating stays with the destructive gate.
Rules are deliberately conservative: they fire only on what is proven, so a
missing warning is possible but a wrong one is not.

What the band covers is **cost the apply changes**, of which lost data is the most
expensive kind rather than the only one. Reading it as "data loss" makes its silence
mean "nothing is at stake", which is not what silence here has ever guaranteed.

| Code | Severity | Meaning |
|---|---|---|
| `SCHEMORPH101` | Warning | A change adds a NOT NULL column without a default — fails on a table that already holds rows |
| `SCHEMORPH102` | Warning | A change rebuilds the table (new table, rows copied, old dropped, renamed) — cost grows with the data |
| `SCHEMORPH103` | Warning | A destructive change is included in the plan (`--allow-destructive`) — applying it loses data. The text names which loss: an object that holds data, or a column the desired state no longer declares |
| `SCHEMORPH104` | Warning | A pending migration TRUNCATEs a table — removes every row, not selectively recoverable |
| `SCHEMORPH105` | Warning | A pending migration UPDATEs or DELETEs without a WHERE clause — touches every row |
| `SCHEMORPH106` | Warning | A pending migration changes permissions (GRANT/REVOKE/DENY) |
| `SCHEMORPH107` | Warning | A change re-creates a column instead of altering it — that column's current values do not survive, though the table and its other columns do |
| `SCHEMORPH108` | Warning | A change drops an index the desired state does not declare — no data is lost and it is not gated, but every query that relied on it falls back to a scan |
| `SCHEMORPH109` | Warning | A pending migration contains a construct that cannot run inside a transaction (e.g. `CREATE INDEX CONCURRENTLY`) — informational here, for a provider that does not run migrations inside a shared transaction. A provider whose apply is one transaction it owns (`atomicity: transactional`) rejects this outright instead (`migration_failed`), with a hint of its own — see `MigrationException.Hint` |
| `SCHEMORPH110` | Warning | PostgreSQL only: a change holds a strong lock on a table that already exists while it rewrites, scans or indexes its rows — `ALTER COLUMN … TYPE`, `SET NOT NULL`, an added CHECK or FOREIGN KEY, a stored generated column, a column added with a volatile default or as an identity (each existing row gets its own value — volatility is read from the functions the engine resolved, not from the text), an index or a PRIMARY KEY / UNIQUE built inside the transaction. Readers (ACCESS EXCLUSIVE) or writers (SHARE, SHARE ROW EXCLUSIVE) wait until it ends, and the time grows with the table. One per table, naming its heaviest statement and the lock; it says when `--online` moves the work after the commit, and that `--lock-timeout` bounds the wait for the lock itself. A change that only touches the catalog (a nullable column, a drop, a rename, a default that is not volatile) and a table the plan creates say nothing. Never a gate |
| `SCHEMORPH111` | Warning | PostgreSQL only: a partition is added, or gets another bound, next to a default partition that stays. The engine scans the default partition for rows that belong to the new one, and one such row fails the apply — move them out first, in a pre-stage script |
| `SCHEMORPH112` | Warning | The history records a migration or pre-stage script as run more than once: before one apply waited for another, two that overlapped could both run it. It is not run again. Check the data it changed; removing the extra rows from the history table ends the warning |

Plan-side findings (`101`–`103`, `107`–`108`, `110`–`111`) ride the plan's `messages`; migration-side
findings (`104`–`106`, `109`) ride the `migrations.warnings` list on `status` and `apply`
output (text mode renders both under their section). Codes are assigned in the order
the rules were added, so a new plan-side rule does not renumber the band — a code is
an identifier, and consumers pin policy to it.
