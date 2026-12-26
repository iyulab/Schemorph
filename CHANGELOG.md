# Changelog

Notable changes per release. Versions are `0.x` — the surface is still settling, and
minor versions may adjust behaviour where it was wrong. Machine contracts (the plan
format, the error envelope, exit codes, the CLI manifest) are versioned separately and
change **additively**: consumers must ignore properties they do not know.

## 0.36.0 — 2026-12-26

### Added

- **`diff --check-rows`** (MCP: `checkRows`) counts the rows that break each CHECK and FOREIGN KEY the plan adds to a table that
  already exists, all of them at once, with the query that finds them. An apply stops at the first such rule. It is opt-in
  because it reads those tables in full; without it `diff` still reads no data. The counts are in `rowChecks` (plan format
  `1.13`), the text output and the review document; `planHash` and the exit code do not depend on them. CLI manifest `1.9`.

## 0.35.0 — 2026-12-26

### Fixed

- **PostgreSQL: a column's `COLLATE` and a table's `UNLOGGED` are applied and compared.** `apply` reported success and left both out, and
  `diff` then said that the database matched. **If your files declare either, the first plan after this upgrade changes the
  column or the table**: a collation change rebuilds the indexes on the column under an exclusive lock, and `SET UNLOGGED` /
  `SET LOGGED` rewrites the table. A database whose columns or tables have them while the files do not gets the opposite
  plan; run `inspect` or add the clause to the file to keep them.
- **PostgreSQL: a declared trigger that was disabled is drift**, on the table or on one partition, and `apply` enables it by
  defining it again.
- **PostgreSQL: a declared foreign key whose triggers are disabled is drift** (`ALTER TABLE … DISABLE TRIGGER ALL`, on either table).
  The engine then accepts rows that break the key while the catalog still calls it valid. `apply` drops and adds the key, which
  checks the rows; it fails and changes nothing if some break it.
- **PostgreSQL: a `CREATE CONSTRAINT TRIGGER` file can be applied.** The engine refuses `OR REPLACE` for one, so the apply failed; it
  is now dropped and created. A constraint trigger is no longer read as a constraint of its table as well.

### Added

- **`SCHEMORPH020`** (warning, PostgreSQL) names what a table file declares and no plan writes: storage parameters, `TABLESPACE`,
  `OWNER TO`, `REPLICA IDENTITY` and others. They were dropped without a word.
- `inspect` marks a disabled trigger, and a foreign key whose triggers are disabled, with a comment. Desired-state format `1.3`.

### Changed

- **PostgreSQL: a table file that enables or forces row-level security, or switches a trigger or a rule, is refused**
  (`not_implemented`). It was accepted and the statement ignored, so the table was open while its file said otherwise. Move the
  statement to a migration.

## 0.34.0 — 2026-12-26

### Fixed

- **SQL Server: a rule that existing rows break is no longer forgotten after the apply that failed on it.** The engine adds a CHECK
  or FOREIGN KEY without checking the rows already there and checks them after its commit. When a row broke the rule, `apply`
  reported a failed publish although the change had been committed, and from then on `diff`, `apply` and `status` answered that
  the database matched, with the rows still in it. The check is now a statement of the plan (`online[]`): a failure says
  what was committed (`online_execution_failed`, stage `online`; it was `apply_failed`), and every later plan lists the check
  until it passes.
- **SQL Server: a constraint declared `WITH NOCHECK` is added without checking the rows**, as written. The clause was ignored.

### Changed

- **SQL Server: a declared CHECK or FOREIGN KEY that the database holds unchecked is drift.** A database with such constraints
  (`is_not_trusted`, left by a bulk load or an earlier failed apply) gets a plan with one check per table after this
  upgrade. Apply it, or declare the constraint `WITH NOCHECK` to leave the rows alone. `inspect` now writes that clause for a
  named constraint the database has not checked.
- **SQL Server: the check runs after redefinitions and migrations**, so a migration in the same apply can correct the rows first.

## 0.33.0 — 2026-12-25

### Fixed

- **Two applies on the same database at the same time no longer run a run-once script twice.** Each read the history before
  the other had recorded anything, so both ran the same pending migration or pre-stage script: an `UPDATE` that multiplies a
  value multiplied it twice. An apply now holds a lock from before it reads the history until its last stage is over, and a
  second one waits for it, then plans against what it left. On PostgreSQL `--lock-timeout` bounds the wait
  (`apply_in_progress`). See `docs/failure-semantics.md`, "Two applies at the same time".
- **A history that records a script twice no longer stops every later `diff`, `apply` and `status`** with
  `An item with the same key has already been added`. The script counts as run, and the warning `SCHEMORPH112` names it.

### Changed

- **PostgreSQL: a statement that ran past `Command Timeout` says so.** The error read `Exception while reading from stream`; it now
  names the timeout, how to raise it, and where to see a session that holds a lock.

### Documentation

- `docs/plan-format.md` says how `migrations[].checksum` is computed: line ends count as LF. A checksum taken of the bytes of a
  file with CRLF line ends does not match it.
- `docs/failure-semantics.md`: a failure before anything runs is not recorded in the history table, which does not exist yet on a
  first apply (the page said it did). A concurrent index build that hits `--lock-timeout` behind another session's open write leaves
  an invalid index, not nothing; running the same apply again rebuilds it.

## 0.32.1 — 2026-12-23

### Fixed

- **`apply` no longer gives up on a statement that takes longer than 30 seconds.** A data migration, a pre-stage script,
  a re-definition or a PostgreSQL schema change that ran longer — a large backfill, an index on a large table, a wait
  for a lock — was cut off by the database driver's default limit and rolled back; on PostgreSQL the error said only
  `Exception while reading from stream`. A re-run stopped at the same place. These statements have no limit now unless
  the connection string sets `Command Timeout`. What bounds a wait for a lock on PostgreSQL is `--lock-timeout`, as
  documented. On SQL Server `inspect` had a limit of 60 seconds for each query and follows the same rule now.

### Added

- **PostgreSQL: `apply --online` builds a partitioned table's index without holding off its writers.** The index of
  each partition is built `CONCURRENTLY`, and one short transaction makes the parent's and attaches them; an index
  that is replaced stays until then. A build that fails is picked up by the next run where it stopped. Until now such
  an index was built in the apply's transaction, under a lock writers wait for. One entry of the plan's `online[]` can
  now hold that transaction — several statements; see [plan-format.md](docs/plan-format.md).

### Changed

- **PostgreSQL: `inspect` writes table files with LF line ends on every system** (desired-state format 1.2). On Windows
  they had CRLF beside the LF of views and routines, so a byte comparison between two systems reported drift that was
  not there. Files written on Windows before differ once from the ones written now.
- Dependencies: DacFx 170.6.60, Npgsql 10.0.4 and ModelContextProtocol 2.5.0.

## 0.31.0 — 2026-12-19

### Added

- **PostgreSQL: partitioned tables and partitions are created, changed and dropped.** A new partition, a changed bound
  (the partition is detached and attached, so its rows stay and the engine checks them), a partition no file declares
  (a drop, gated like any other) and everything declared on the parent are planned, each on the table whose file says
  it. Another partition key, or an ordinary table that becomes partitioned or a partition, is refused
  (`not_implemented`) — see [limitations.md](docs/limitations.md).
- **`SCHEMORPH111`** warns when a partition is added, or gets another bound, next to a default partition: rows of the
  default partition that belong to it make the apply fail.

### Fixed

- **SQL Server: an apply that cannot write the history table stops before it changes anything** (`SCHEMORPH019`, code
  `apply_failed`). The tables were published first, and the run then failed with a permission error and left no record
  of the change.
- **PostgreSQL: a view, trigger or function is defined after the routines it calls.** Only the tables and views it
  reads were counted, so on an empty database the apply failed with `42883` whenever the routine's name came later in
  the alphabet, and rolled back.
- **PostgreSQL: a routine with a `BEGIN ATOMIC` body can be applied**, in a desired-state file or a migration. The text
  was cut at the first semicolon inside the body and every apply failed with `42601`.
- **PostgreSQL: tables that reference each other can be dropped together.** They were dropped in name order, so when a
  table went before one whose foreign key points at it the whole apply failed with `2BP01` and rolled back.

## 0.30.0 — 2026-12-19

### Added

- **PostgreSQL: a schema with partitioned tables can be inspected and managed.** Partitioned tables and partitions (by
  range, list or hash, at any depth, created in place or attached) are read and compared, one file each, and the objects
  next to them change as always. Before, one partitioned table in the schema made every command refuse. A change to the
  partitioning itself is still refused (`not_implemented`), now naming each table and how it differs — see
  `docs/limitations.md`.

### Fixed

- **PostgreSQL: table inheritance is refused instead of lost** (`not_implemented`). A table declared with `INHERITS` was
  created as an ordinary table with its parent's columns and reported in sync, and one in the database was inspected
  that way. Files and databases that use inheritance are refused now, by name, before anything runs.
- **`apply` says why it stopped when the login may not create the history table either.** A login that cannot read the
  target completely was answered `CREATE TABLE permission denied` — the failure row it could not write — instead of the
  comparison's own reason (`SCHEMORPH008`).

## 0.29.0 — 2026-12-19

### Fixed

- **The MCP `diff` and `status` tools report a dependency cycle as `redefine_failed`.** They answered `compare_failed`
  (kind `execution`, no hint), which tells an agent that a retry may help, where the CLI answered `redefine_failed`
  (kind `invalid_state`) with the way out: the files have to change.
- **The error reference lists every engine code that is translated, per provider.** It said PostgreSQL has no translation for
  narrowing a column below its data; `22001` and `22003` have one.

### Changed

- **`SchemorphError.ForUnclassified` is now `SchemorphError.ForException`.** It also answers the exceptions that have a code of
  their own (`TemporaryWorkspaceException`, `MigrationException`, `RedefineException`, `UnsupportedByProviderException`,
  `ScriptUnavailableException`), so a library caller needs one `catch`; the CLI and the MCP tools use it for every verb.
  To move: rename the call, and drop the `catch` blocks that only chose a code.

## 0.28.0 — 2026-12-18

### Added

- **`SchemorphError.Codes` lists every error code with its kind.** A library caller can enumerate the codes a surface emits
  (the same table as the "Codes" section of the error reference) instead of copying them; `KindOf` reads it, and a code not
  in it is still `internal`.
- **`ApplyOperation.ErrorFor(FailureStage)` gives the error code and `stage` label a failed apply is reported under.** The CLI
  and the MCP tools read it, so a library caller that runs `ApplyOperation` itself can report a failure in the same shape.

## 0.27.2 — 2026-12-12

### Fixed

- **`status --migrations` carries the pending migrations in its plan, and its `planHash` is the one `diff` gives.** The plan in
  the `status` envelope (and the MCP `status` tool) was computed without the migrations directory, so `migrations[]` was
  empty and `planHash` differed from `diff`'s for the same directories — an `apply --expect-plan` given that hash was refused
  (`plan_mismatch`). The text output lists the pending files once, with the plan.
- **The `schemorph` tool starts on a newer major .NET runtime.** The tool targets .NET 10 and declared no roll-forward, so
  on a machine with only a newer runtime (e.g. an SDK 11 container image) it stopped with "framework 10.0.0 not found". It
  now rolls forward to the next major runtime when 10 is absent.

## 0.27.1 — 2026-12-12

### Fixed

- **A pre-stage script the engine refuses during `diff` (or `status`) carries `engine`.** The error envelope named the engine's
  code (`engine.code`, `engine.translated`) on every other stage, but a failing `--pre` script during a diff was reported as
  `invalid_desired_state` without it, so a caller branching on the engine's code could not.

### Changed

- Microsoft.Extensions.Hosting and System.Security.Cryptography.Pkcs references move from 10.0.14 to 10.0.16.

### Documentation

- `errors.md` matches the envelopes the code writes: a translated engine error follows the engine's message in `message`
  (only a failure with no hint of its own carries it as `hint`), and the untranslated marker follows the message rather than
  ending it; the engine example is the shape a diff actually writes; `committed` always has `pre`, which counts what committed
  (zero under `transactional`); `pre` and `online` are stages that leave work behind; `not_implemented` is a provider declining
  an option, not an unimplemented verb; `invalid_arguments` also covers an unknown option or a value the verb does not take;
  an unknown verb exits 1 with the usage text rather than an envelope.

## 0.27.0 — 2026-12-07

### Added

- **PostgreSQL: several overloads of one function or procedure name can be declared** — one file each. Since 0.26.0 an
  overload no file declares is dropped, which left a schema with `to_label(integer)` beside `to_label(text)` able to keep only
  one. Two routine files with one name are now two overloads; each is named by its argument types in the plan and the history
  (`to_label(int4)`), and a name declared once keeps its bare name. Two files that declare one overload are refused
  (`SCHEMORPH004`), whether the types are spelled alike or only the engine can tell they are the same.
- **PostgreSQL: `inspect` writes views, functions, procedures and triggers.** It wrote the tables only, so adopting an existing
  database with `inspect` and then `apply` planned every view and routine as a drop. Each object is now written as the engine
  reconstructs it (`pg_get_viewdef`, `pg_get_functiondef`, `pg_get_triggerdef`), under `views/`, `functions/`, `procedures/` and
  `triggers/`, one file per overload (`functions/{schema}.{name}({arguments}).sql` when a name has several); an extension's
  members and materialized views are left out, as the comparison leaves them alone. The desired-state format is `1.1`.
- **PostgreSQL: a plan says when a change locks a busy table for as long as its rows take** (`SCHEMORPH110`, a warning). A
  statement that holds ACCESS EXCLUSIVE (or SHARE / SHARE ROW EXCLUSIVE) on a table that already exists while it rewrites, scans
  or indexes the rows — a column type change, `SET NOT NULL`, an added CHECK or foreign key, a stored generated column, a column
  added with a volatile default (`gen_random_uuid()`, `clock_timestamp()`) or as an identity, an index built inside the transaction — makes readers or writers wait until it ends. The plan named what each change does to the data,
  not this. One warning per table names the statement and the lock, says whether `--online` moves the work after the commit,
  and points at `--lock-timeout`. Catalog-only changes and new tables say nothing.

### Fixed

- **PostgreSQL: a table that calls a declared function applies to a database that does not hold the function yet.** A CHECK,
  a column default, a generated column or an index expression calling a function from `functions/` failed with `42883` — first
  in the comparison, which built the table without the function, and then in apply, where functions are defined after the
  tables. The comparison now creates the declared functions before the tables, and apply creates a function a table statement
  calls, when the database does not hold it with those argument types, right before that statement — together with the
  declared functions its body calls. It is created with bodies unchecked, so it may read a table the same plan creates; the
  definition stage then defines it again from the same file, checked, as before. In the plan this creation is part of the
  calling table's statements; the function's own action is unchanged.
- **SQL Server: a computed column the engine rewrites is no longer re-created on every apply.** SQL Server stores its own
  spelling of a computed column (`CAST(x AS decimal(8,2))` as `CONVERT([decimal](8,2),x)`, `YEAR(d)` as `datepart(year,d)`) and
  makes a persisted column whose expression cannot be NULL `NOT NULL`; compared as written, each read as a changed column, and
  every apply dropped it, added it again and rebuilt its indexes. Before comparing, each desired table that has a computed column
  the live table also has is created once as a temporary table in the same session, and a column the engine stores exactly as
  it stores the live one is compared in the live form. A changed expression is still a change. A column that carries a
  constraint or a collation is compared as written.
- **The hint for a NOT NULL violation (SQL Server 515, PostgreSQL 23502) covers a computed column.** It said to backfill the
  column first, which cannot be done for a computed or generated column; it now says its expression gives NULL for an existing
  row, and to change the expression or the data, or leave the column nullable.
- **PostgreSQL: declarative partitioning is refused instead of being turned into a schema nobody declared.** The catalog read
  ordinary tables only, so a partitioned table was invisible and each partition read as a standalone table: a declared
  partitioned table was never created and its partition was created on its own; a live partitioned table the files did not
  mention was planned as a drop of the partition holding its rows (behind the destructive gate); `inspect` wrote the partition
  without its parent. A desired state with `PARTITION BY`, `PARTITION OF` or attaching/detaching a partition, and a target schema
  that holds a partitioned table or a partition, now fail with `not_implemented` naming the file or the tables, before anything
  is planned or run.

### Documentation

- **`plan-format.md` says what the plan JSON actually holds.** The Shape example showed format `1.9` (it is `1.12`) and left
  out `excluded`, `migrations`, `pre` and `online`, which every plan carries; `messages[].objectName` is written as `null`, not
  left out, on a message about no one object; PostgreSQL names an object within its target schema (`orders`), not
  `schema.object`; `diff` exits `2` for a pending migration or pre-stage script too, not only when `hasChanges` is true; on
  SQL Server a plan with pending pre-stage scripts is those scripts alone (`SCHEMORPH014`); `status --format json` embeds the
  same plan; and `SCHEMORPH011`, `SCHEMORPH012` and `SCHEMORPH015` name their object as well. No output changed.
- **`limitations.md` names `BETWEEN`, not `!=` or redundant parentheses, as the other CHECK spelling that never converges on
  SQL Server.** Measured: `!=` and extra parentheses read back as the same constraint; `BETWEEN`, stored as `>=` and `<=`,
  reads as changed after every apply, like `IN`.

## 0.26.0 — 2026-11-28

### Fixed

- **PostgreSQL: a function whose arguments change no longer leaves the old overload behind.** A routine file declares one
  signature, but routines were matched to the database by name: when a file changed `f(x integer)` to `f(x integer, y integer)`,
  apply created the new overload beside the old one, and every later `diff` reported no change while `f(integer)` stayed live. An
  overload of a declared name whose argument types differ from the file's is now planned as a drop under its own signature
  (`Drop f(x integer)`), and a declared view that calls it is dropped ahead of it and re-created. Types are compared by the
  engine, so a type spelled another way (`int`, `int4`, `integer`) is the same type; a procedure's `OUT` arguments count, as they
  do in its identity. A declared routine whose file is unchanged but whose signature is missing live is re-created, where before
  any overload of its name counted as present. When an argument type cannot be settled before apply — `%TYPE`, or a type the same
  change creates — no overload of that name is dropped. An old overload that something other than a view still uses (a CHECK
  constraint, a default, an index expression, a trigger, …) is kept and named in a new warning, `SCHEMORPH018`, rather than
  planned as a drop the apply would fail on. A declared view whose file still calls the old signature now fails the apply, which
  rolls back whole — that desired state does not apply to an empty database either; before, the old overload kept it working.

### Documentation

- **PostgreSQL: `inspect` writes the tables, not the views, functions, procedures and triggers.** The limitations page said
  adopting an existing database starts with `inspect`, which writes every programmable object out as a file, and the README said
  Schemorph inspects all of them. Neither was true: an adoption that relied on it planned every view and routine as a drop on the
  first `diff`. Both now say what `inspect` writes, and how to write the rest before the first `apply`.

### Changed

- **PostgreSQL: an overload no file declares is dropped even when its name is declared.** Undeclared routines were already
  dropped, but only when no file declared their name — an overload added by hand beside a declared routine survived every
  apply. It is now planned as a drop like any other undeclared object. A file declares one signature, and one name is declared by
  one file (`SCHEMORPH004`), so two overloads of the same name cannot both be declared yet; keep such a routine under its own name.

## 0.25.1 — 2026-11-28

### Fixed

- **PostgreSQL: a view changed to call a function the same plan creates is planned and applied.** When a view's file was changed
  to call a new function — or the same function with other arguments — and the call named the schema (`public.f_new(…)`), `diff`
  stopped with `SCHEMORPH013` (`42883: function … does not exist`), although the same desired state applied to an empty database:
  the view was checked against the target schema, where the function did not exist yet. A call to a function the desired state
  declares now resolves to the declared one during the check, however it is qualified; any other function still resolves in the
  target schema. When the old function's file was deleted, the plan now drops the view ahead of that function and re-creates it
  afterwards, instead of failing the apply on `2BP01`.
- **PostgreSQL: a column of a type an extension installed converges.** A column such as `v vector` (pgvector), `citext`, or any
  type from the target schema that no file declares, was read back as `vector` from the database and as `public.vector` from
  the desired state, so every `diff` planned the same `ALTER COLUMN … TYPE` again — and an index on it (an `hnsw` index, an
  operator class) was dropped and re-created by every apply. Written with the schema (`public.vector`), the comparison failed with
  `42704`. Both spellings now compare equal to the live column, and `diff` after `apply` reports no change.

## 0.25.0 — 2026-11-26

### Added

- **A newer release is announced to a person at a terminal.** After `diff`, `inspect`, `apply` and `status`, one line on stderr says a
  later release is out and how to update (`dotnet tool update -g schemorph`). The registry is asked at most once a day with a
  two-second limit and the answer is cached; a failed lookup says nothing and is tried again next time. It is silent when stderr is
  redirected (scripts, CI, agents reading the structured output), never writes to stdout and never changes the exit code, and a
  pre-release is never offered. `SCHEMORPH_NO_UPDATE_CHECK` turns it off. A host that runs `schemorph` offline pays nothing for it.

### Fixed

- **PostgreSQL: a partial index whose predicate is a varchar `IN` list no longer re-plans on every run.** PostgreSQL stores such a
  predicate as `= ANY ((ARRAY[…])::text[])` when it first parses it, and with a cast on each element when that text is parsed again —
  which is what the database holds after `apply`. The desired side was compared in the first form, so every `diff` planned a drop and
  re-create of the index. Partial indexes now take the same normalising pass CHECK constraints already took, and `diff` after `apply`
  is empty.

## 0.24.0 — 2026-11-22

### Fixed

- **PostgreSQL: tables that reference each other no longer stop `diff` and `apply`.** A department that points at its head and an
  employee that points at the department could not be compared: the scratch schema the desired state is built in needs one of
  the two tables first, and the run ended in `compare_failed` with advice to write the keys as separate `ALTER TABLE`
  statements - advice a model generator's output does not follow. The keys that close a cycle are now added after both tables
  exist, in the scratch schema only; the desired state is applied as you wrote it, an unnamed key gets the engine's own name
  and a named key keeps its name, and the next run finds nothing to change. Keys already written as separate `ALTER TABLE`
  statements in the desired state worked before and still do. SQL Server compares through the engine's own deployment model and
  already handled the shape; a test now keeps it that way.


### Changed

- **Breaking: the directory option is `--desired`, not `--schema`** (`diff`, `apply`, `status`), and the MCP server reads the directory
  from `SCHEMORPH_DESIRED_DIR`, not `SCHEMORPH_SCHEMA_DIR`. The directory holds the desired-state `.sql` files; on PostgreSQL the
  word "schema" also names the namespace the run targets (chosen by the connection string's `Search Path`), and the old name was read
  as that namespace more than once. There is no alias: the old option is refused as an unknown option with a hint that names the new
  one, and the MCP resource `schemorph://plan` answers a set `SCHEMORPH_SCHEMA_DIR` with the same pointer instead of ignoring it.
  **To migrate:** replace `--schema` with `--desired` in scripts and CI, and rename the environment variable on the MCP server entry.
  The CLI manifest (`schemorph schema`) lists the new flag; error codes are unchanged (`schema_dir_not_found` keeps its name, as
  error codes are part of the machine contract).

## 0.23.0 — 2026-11-15

### Added

- **PostgreSQL: an opt-in `online` stage for `apply`** - `schemorph diff --online` and `schemorph apply --online`
  (MCP: `online`). Builds an index with `CREATE INDEX CONCURRENTLY` and validates a CHECK or FOREIGN KEY added
  `NOT VALID`, *after* the apply's transaction has committed, each statement on its own - so a large table is not
  held under the strong lock the in-transaction forms take. It applies to tables that already exist; anything
  on a table the apply creates, PRIMARY KEY / UNIQUE / EXCLUDE constraints, and a unique index a foreign key added
  by the same plan points at stay in the transaction. The plan lists the statements in a new `online[]`
  ([plan format 1.12](docs/plan-format.md)); `planHash` covers them, so a plan reviewed without the option does
  not open an apply given it. The review document (`diff --format sql`) shows them as a last stage marked as
  not atomic. A statement that fails leaves stages 1-3 committed and is reported as `online_execution_failed`
  (stage `online`, with how many completed); it leaves an invalid index or a `NOT VALID` constraint that the next
  plan sees, so re-running the same apply converges. `--lock-timeout` applies to each online statement. Off by
  default - without the option the plan and the apply are exactly what they were - and refused with
  `not_implemented` on a provider without the stage (SQL Server). See
  [failure-semantics.md](docs/failure-semantics.md#the-online-stage-runs-after-the-commit) for what it moves and
  what it does not guarantee, and [limitations.md](docs/limitations.md) for the cases it does not cover.

- **PostgreSQL: an opt-in lock timeout for `apply`** — `schemorph apply --lock-timeout 30s` (and the MCP tool's
  `lockTimeout` argument; `500ms`, `30s` or `2m`). A PostgreSQL apply is one transaction, so a statement that has to
  wait for a lock another session holds used to wait for as long as that session held on, with the whole apply
  stalled behind it. With the option, a statement that waits longer fails with the engine's `55P03`, the apply rolls
  back and nothing is applied, and the error says so and names where to look for the lock holder. Re-running the same
  `apply` once the other session is done is the recovery, as for every apply failure. The option is off by default
  — an apply without it behaves exactly as before — and a provider whose apply is not one transaction (SQL Server)
  refuses it with `not_implemented` rather than ignoring it. The timeout bounds the statements of the apply's
  transaction; the ledger's own set-up runs on separate connections before it and is not covered.

### Fixed

- **PostgreSQL: an index a failed `CREATE INDEX CONCURRENTLY` left invalid was reported as in sync.** Such a build
  leaves its index behind with the right definition but marked invalid in the catalog: the engine does not use it for
  queries and, for a unique index, does not enforce it. The comparison read only the definition, so a desired state
  that declared the index showed no difference, and no apply ever repaired it. The inspector now reads the index's
  validity; an invalid index is dropped and created again by the next `apply` (a build that fails again — duplicate
  data under a unique index — fails the apply as any statement failure does, with nothing changed). `inspect`
  marks such an index with a comment instead of presenting it as a good one.
- **PostgreSQL: a constraint added `NOT VALID` and never validated is validated in place.** The live definition ends in
  `NOT VALID`, so the comparison already saw a difference; the plan dropped the constraint and added it again. When the
  declared constraint is otherwise identical, the plan is now `ALTER TABLE … VALIDATE CONSTRAINT`, which checks the
  existing rows under a weaker lock and keeps the constraint where it stands.

## 0.22.0 — 2026-11-09

### Changed

- **MCP: a failed tool call is marked `isError`, and the SDK's generic failure is gone.** Every error envelope
  (`schema_dir_not_found`, `plan_mismatch`, `compare_failed`, …) used to come back as an ordinary result whose body
  happened to hold `{"error": …}`; it now carries `isError: true` with the same body, so a client that parses the
  body for `error` should branch on `isError` first. A tool call that leaves out a required argument used to fail with
  the SDK's "An error occurred invoking
  '<tool>'." and nothing else; it now returns the `invalid_arguments` envelope naming the missing arguments.
- **A PostgreSQL connection string under the default provider now says what to do.** The first failure of a
  PostgreSQL user who has not set `SCHEMORPH_PROVIDER` was the SQL Server driver's own `Keyword not supported:
  'host'.`. The error now carries a hint naming `SCHEMORPH_PROVIDER=postgres` (CLI, MCP tools and MCP resources).
  The provider is still chosen only by the variable, never from the connection string. The hint also reaches the
  failure that comes first when the desired-state files are PostgreSQL SQL — the SQL Server provider refuses them
  before it opens a connection, with an error that never mentions the connection string — by checking whether the SQL
  Server driver can read the connection string in use.
- **Dependencies:** `Microsoft.Extensions.Hosting` and `System.Security.Cryptography.Pkcs` 10.0.13 → 10.0.14,
  `ModelContextProtocol` 2.2.0 → 2.4.0 (the `mcp` verb's server library; the tool and resource listing now follows
  registration order). No change in the CLI's verbs, options, exit codes or plan format.
- **SQL Server: a column drop that the destructive gate withholds no longer withholds the rest.**
  Without `--allow-destructive`, a column the desired state no longer declares used to hold back
  the whole change to its table - a column added beside it, and (`SCHEMORPH015`) any new table
  whose foreign key references the table - because the engine publishes a difference whole. The
  comparison is now made against the desired state with that column put back, together with what
  hangs on it (its default, checks and indexes) and what its definition reads that the desired state
  no longer declares (an alias type, a sequence a default draws from, a function a computed column
  calls - the engine will not drop those while the column uses them, so their drops are held back
  with the column's and listed beside it in `excluded[]`): the engine never writes the drop, the table's other
  changes and what depends on the table run, and the plan says what was held back - `SCHEMORPH001`,
  the statement in `excluded[]`, and `SCHEMORPH012` beside an added column, as on PostgreSQL. When the
  column cannot be put back faithfully the old behaviour stands and `SCHEMORPH017` says why.
  Enabling destructive changes drops the column and what hangs on it in the same apply, as before.
  A plan this changes hashes differently than under 0.21.0: its update script no longer carries the
  drop, so a `planHash` captured then fails closed.

### Fixed

- **PostgreSQL 18 virtual generated columns are read as generated columns, not as a `DEFAULT`.** PostgreSQL 18 made
  `GENERATED ALWAYS AS (expr)` virtual unless it says `STORED`, and marks such a column `attgenerated = 'v'`. The catalog
  reader recognised only `'s'`, so a virtual column's expression came out as `DEFAULT (expr)` — SQL the engine rejects
  when the expression names another column — in `inspect` output and in any `CREATE TABLE` / `ADD COLUMN` the plan
  renders from it. The column now keeps its kind (stored or virtual), the rendered form always spells it out, and a
  column whose only change is the kind is dropped and added back like one whose expression changed (there is no in-place
  conversion). Checked against a PostgreSQL 18.0 server: before the change `inspect` wrote `DEFAULT (a * 2)` and applying
  that output failed with `0A000 cannot use column reference in DEFAULT expression`; now the output spells the column
  `VIRTUAL`, applies, and reads back identically. Also covered by tests of the routing, rendering and synthesis.
- **PostgreSQL 18 NOT NULL constraints are not read back as table constraints.** PostgreSQL 18 stores a column's NOT NULL
  in `pg_constraint` as well as in `attnotnull`. The constraint query read every row, so on 18 each NOT NULL column would
  have come back twice — flagged on the column and as a constraint of its own. The query now leaves not-null constraints
  out; the column's flag is what the schema model carries. A no-op before 18, where a table's NOT NULL has no
  `pg_constraint` row. Checked against a PostgreSQL 18.0 server: before the change `inspect` listed each NOT NULL column
  twice, once on the column and once as an `ADD CONSTRAINT … NOT NULL` of its own; now once. Two limits remain: the name
  of a named NOT NULL constraint is not kept, and a NOT NULL declared `NOT VALID` reads back as a plain NOT NULL.
- **A commit that does not confirm is reported as an `execution` error.** An `apply` whose stages all ran and only the
  session's own commit failed to confirm came back with `commit_failed` and kind `internal` — the kind for "a code not
  yet classified" — although `docs/errors.md` lists it as `execution`, and a client that branches on `kind` treated it as
  a Schemorph bug instead of a failure to inspect and retry. `commit_failed` now maps to `execution`.
- **SQL Server: a function a table calls could stop the first apply.** A computed column, a
  default or a check that calls a function needs the function to exist when the table is
  created, so the function is created on the way to the table. The re-definition pass that
  follows then ran the function's definition again, and the engine refuses to alter a function
  something is built on (`Msg 3729`) - so applying such a state to an empty database failed. The
  pass now leaves an object alone when the database already holds exactly what its file says,
  and records that instead; the apply settles and a second pass has nothing to do.

## 0.21.0 — 2026-10-18

### Fixed

- **SQL Server: a destructive change withheld from the plan could still run.** When a
  foreign key added in the same plan referenced a table whose column drop was gated out
  (no `--allow-destructive`), the drop ran anyway: the engine leaves a change out only
  together with what depends on it, declined to leave the table's change out while the new
  key was in, and that refusal went unread. The plan, the apply result (`excluded[]`) and the
  history ledger all reported the drop as not executed while the column was gone. Now a change
  that depends on a withheld change is withheld with it, and says so — `SCHEMORPH015` names
  the change it waits for, and the object appears in `excluded[]` with that reason. Both run
  once the withheld change is in the plan. The dependency is found where the engine cannot report
  it too (a table that an unchanged view also reads). Independently of the plan, the apply now checks
  the engine's answer for every change it leaves out and publishes nothing if one would still run —
  the apply fails (`apply_failed`, `SCHEMORPH016`) and the history ledger records the refused publish.
  A plan this affects hashes differently than under 0.20.0, so a `planHash` captured then
  fails closed.

### Changed

- **A re-defined view is read once before its new definition commits.** A view can compile
  and still fail on the rows already there — a cast the values overflow, a division by zero,
  a conversion a value refuses — and until now the apply reported success and every query
  that read the view failed afterwards. The re-definition now reads every column of every
  row inside its own transaction; when that fails, the apply fails at that view
  (`redefine_execution_failed`, stage `redefine`) and the previous definition stays: on SQL
  Server the view's own transaction rolls back (`partial` — earlier stages stay committed),
  on PostgreSQL the whole apply does (`transactional`). The engine's error comes through as
  it is; an overflowing conversion gains a hint (SQL Server `8115`, PostgreSQL `22003`), which
  also covers a numeric column narrowed below its values. A division by zero stays the
  database's own message, as before. Only views whose definition is re-applied are read — an unchanged
  view is still skipped by its checksum — so the cost is one read of each changed view. The
  plan's explanation for a view redefine says so; its `sql` is unchanged (the read changes
  nothing).

## 0.20.0 — 2026-10-15

### Changed

- **SQL Server engine errors are translated for the failures a schema change actually hits.**
  They were all marked `untranslated engine error`. The curated numbers follow the same classes
  as PostgreSQL's SQLSTATE hints — a constraint added against rows that violate it (`515`,
  `547`, `1505`, `2601`, `2627`), a missing or duplicate object (`207`, `208`, `1913`, `2714`),
  a dependent object (`3729`, `4922`, `5074`), authentication and a missing or read-only
  database (`18456`, `4060`, `3906`), permissions (`229`, `262`), contention and timeouts
  (`1205`, `1222`, `3960`, the client timeout `-2`) — plus SQL Server's own refusals of a
  second cascade path (`1785`) and of narrowing a column below its data (`2628`, `8152`).
  `engine.translated` is `true` for these and the message carries the hint; any other number
  is marked untranslated as before. PostgreSQL gains the matching truncation hint (`22001`).
- **A server error relayed by a failed publish reads as the server's own text.** The message
  no longer carries the publish's framing around it (the data provider's name and the
  severity, state and line of a script the reader never sees); `engine.code` was already the
  server's `Msg N`.

## 0.19.1 — 2026-10-15

### Security

- **The tool no longer carries a `System.Security.Cryptography.Pkcs` with a known denial-of-service
  vulnerability** (CVE-2026-84008, published 2026-10-13). The SQL Server provider's DacFx brings it in through
  `Microsoft.Data.SqlClient` at 9.0.11; it is now raised to 10.0.13, a fixed release, until DacFx carries one.
  0.19.0 and earlier bundle the affected version. Nothing else changes.

### Changed

- Dependencies: `Microsoft.Extensions.Hosting` 10.0.13.

## 0.19.0 — 2026-10-11

### Changed

- **The PostgreSQL provider reads desired-state SQL with the PostgreSQL 18 grammar** (was 17): the
  bundled parser (`pgsqlparser`) moves from 1.0.0 to 2.1.0, built on libpg_query 18. Syntax
  PostgreSQL 18 added now parses; what parsed before parses the same, and the shadow rewrite still
  keeps identifier quoting. The parser is still pinned to an exact version and moves only after the
  live-database suites pass on the new one.

### Fixed

- **A temporary workspace that cannot be created names the variable this platform reads.** The
  `temp_workspace_unavailable` message and hint (CLI and MCP) said to set `TMP` (or `TEMP`) everywhere;
  on Linux and macOS the temp location comes from `TMPDIR`, so the advice pointed at a variable nothing
  there reads. They now name `TMPDIR` off Windows and `TMP` (or `TEMP`) on it. Code and kind are unchanged.

## 0.18.0 — 2026-10-04

### Added

- **Pre-stage scripts — the run-once contract of versioned migrations, before the declarative
  stage.** The library's runner serves both stages (`VersionedStage.Migration`, `VersionedStage.Pre`):
  ordered `V<n>__slug.sql`, checksummed, recorded once in the history ledger — pre-stage scripts
  under their own kind `pre`, which `status` now counts. A plan carries the pending ones as `pre[]`
  (file name and checksum, plan format **1.11**) and `planHash` binds them, tagged by stage; the
  text and review renderings name them. A plan with none hashes as before.
- **The core operations run them on PostgreSQL.** `DiffOperation.RunAsync(…, preDir)` runs the pending
  pre-stage scripts in a transaction the provider never commits (`BeginSimulationAsync`), plans through
  it, and discards it — still read-only: nothing is recorded and nothing is kept. `ApplyOperation`
  (`Request.PreDir`) runs them first in its one session, records each under the ledger kind `pre`, and
  plans the declarative and re-definition stages as of after them; a failing one stops the apply with
  `pre_stage_execution_failed` (stage `pre`), and the error envelope's `committed` counts them as `pre`.
  A plan-hash mismatch rolls the scripts back with the session.
- **On SQL Server the same work takes two runs.** The engine compares on a connection of its own, so it
  cannot see a script before it commits. With pre-stage scripts pending, the plan is the pre-stage alone
  (`SCHEMORPH014`); its gated apply runs them — each committed with its ledger row — and reports the
  apply `Deferred`. The next diff sees them done and plans the rest; re-running the same apply converges.

- **`--pre <dir>` on `diff`, `apply` and `status`** (MCP: `preDir` on `schemorph_diff`, `schemorph_apply`,
  `schemorph_status`). A missing directory is `pre_dir_not_found`. `apply` output carries `pre` (what ran)
  and `deferred`; a deferred apply exits **`2`** — work is pending, run it again (CLI manifest **1.8**).
  `status` plans its drift as of after the pending pre-stage scripts and counts them as pending work.

### Changed

- 🔴 **An option a verb does not take is refused** (`invalid_arguments`, exit `1`, nothing runs), naming the
  nearest one it does take — `Unknown option '--migration' for diff. Did you mean --migrations?`. It used to
  be ignored, so a misspelled flag, or a flag only a newer release knows, ran the command as if it had not
  been given. A verb's options are exactly what `schemorph schema` lists for it.
- `pre_dir_not_found` is a `usage` error, like `migrations_dir_not_found`.
- 🔴 **`diff` exits `2` when an apply would run anything** — a pending migration (with `--migrations`) or
  pre-stage script included, not only a schema change. Before, a plan whose only work was a pending
  migration exited `0`, "no changes pending", for an apply that would execute it. `hasChanges` in the plan
  format is unchanged (it still counts changes); the library's `Plan.HasPendingWork` is the new test.
- **Live reads can go through a session.** `CompareRequest.Session`, and a `session` parameter on
  `RefineProgrammablesAsync`, `FilterExistingLiveAsync` and `FilterMatchingLiveDefinitionsAsync`: a read
  given one sees what that session has executed. The PostgreSQL provider's apply now compares through its
  own session — the same committed state when the session has run nothing, which is every apply without
  pre-stage scripts. Provider implementers: the new parameters are optional and may be ignored by a
  provider whose `BeginSimulationAsync` returns null (the default).

## 0.17.0 — 2026-10-04

### Changed

- **`apply --expect-plan` now covers the migrations the apply runs.** A reviewed plan gated
  the declarative and re-definition stages, but the same apply also ran pending versioned
  migrations, which were outside the fingerprint: a migration edited or added after review ran
  under a hash that had never seen it. `diff` (and MCP `schemorph_diff`) now takes
  `--migrations <dir>` (`migrationsDir`); the pending migrations join the plan as
  `migrations[]` — file name and checksum — and `planHash` binds them. The review document
  (`--format sql`) lists them in its header. The apply runs the migration snapshot it gated,
  not a re-reading of the directory. Plan format **1.10**.
- 🔴 **An apply that runs pending migrations must be gated on a hash from a `diff` given the
  same migrations directory.** A hash from a `diff` without `--migrations` no longer matches such
  an apply and is refused with `plan_mismatch` — it fails closed, nothing runs. A plan with no
  pending migrations hashes as before.

## 0.16.0 — 2026-10-01

### Fixed

- **PostgreSQL: a view that calls an extension's function can be diffed and changed.** Before re-defining a
  view that already exists, `diff` builds the new definition in a scratch schema to compare columns. That
  schema held only what the desired state declares, so a function an extension installed in the target
  schema (`digest()` from `pgcrypto`, say) was not found there: every `diff` and `apply` failed with `42883`
  once such a view existed. The scratch schema now falls back to the target schema for names the desired
  state does not declare — the same place `apply` looks — while declared tables, views and functions still
  resolve to their desired shape.

- **PostgreSQL: a view file that cannot be built names itself (`SCHEMORPH013`).** When a view already in the
  database has a desired definition that does not build — a typo, a column or function the desired state
  does not declare — `diff` and `apply` failed as `compare_failed` with only the engine's message, which
  says what is missing but not in which file. They now fail as `invalid_desired_state` with `SCHEMORPH013`:
  the view, its file, then the engine's code and message. The envelope's `engine` field still carries the
  engine's code and whether it was translated — a plan message that reports an engine error now carries it
  wherever the error surfaces, on `diff`, `status` and `apply` and their MCP tools. Every other view is still
  checked.

### Changed

- **PostgreSQL: a refused drop (`2BP01`) also names the functions, triggers and policies that block it.**
  0.15.1 listed views and foreign keys. Three more kinds of object hold a normal dependency that stops a
  drop: a function whose SQL-standard body (`BEGIN ATOMIC` or `RETURN`) reads the relation or column —
  `function "reports"."FirstName"(fallback text) (on "Doc"."Name")`; a trigger that fires on updates of the
  column; a row-level security policy whose expression reads it — `policy "NamedOnly" on "Doc" (on
  "Doc"."Name")`. A PL/pgSQL body is not tracked by the engine and blocks nothing. Code, message and
  envelope shape are unchanged.

## 0.15.1 — 2026-09-28

### Changed

- **PostgreSQL: a drop the engine refuses (`2BP01`) names what still depends on it.** The engine lists
  the dependents only in the error's detail, which Schemorph does not request (for other errors it holds
  row values). The provider now asks the catalog for the views and foreign keys that depend on the
  relations the apply was changing, and appends them to the hint — e.g. `view "reports"."DocNames" (on
  "Doc"."Name")`, `foreign key "FK_Line_Doc" on "sales"."Line" (references "Doc")`. The code, the
  message and the error envelope's shape are unchanged; a failed lookup leaves the hint as before.

## 0.15.0 — 2026-09-28

### Fixed

- **PostgreSQL: a view, function, procedure or trigger whose file is deleted is dropped.**
  Deleting a programmable object's file is how the desired state says to remove it — what
  the SQL Server provider already did through its engine. The PostgreSQL comparison read
  tables only, so the object stayed: `diff` and `status` never mentioned it, and a table it
  read could not be dropped — an approved plan failed at apply time with SQLSTATE `2BP01`.
  Undeclared objects in the target schema are now `Drop` actions (`warning` — no data lives
  in them), dropped before any table statement, a view that reads another ahead of the one
  it reads, and each routine overload by its own signature. Objects that belong to an
  extension, and materialized views, are never dropped this way. The redefine history
  records each drop.
- **PostgreSQL: a desired state with no table files compares instead of failing.** The
  shadow schema sent an empty command.
- **PostgreSQL: changing a view and dropping or retyping the column it read applies in one
  run.** The declarative stage runs before re-definition, so the view still read the old
  column when its `DROP COLUMN` or type change ran, and an approved plan failed at apply
  time (SQLSTATE `2BP01`, or `0A000` for a type change under an unchanged view). A declared
  view reading a column, table or undeclared view that the change removes or retypes is now
  dropped at the start of the declarative script — with any declared view reading it — and
  re-created by the redefine stage from its file; the plan's re-definition says so and is
  `warning` (direct grants do not survive a drop). Views reading only unaffected columns
  are left alone.
- **PostgreSQL: a view that has to be dropped and created again takes its declared readers
  with it instead of refusing.** When a view's new column list is one `CREATE OR REPLACE VIEW`
  cannot express — including a column type changing underneath an unchanged view — any
  other view reading it made `diff` and `apply` refuse (`SCHEMORPH010`) and ask for the
  readers to be dropped by hand, even when every one of them was declared and nothing about
  them had changed. The declared readers are now dropped first and re-created from their
  files after it, in the same transaction. `SCHEMORPH010` remains for an object outside the
  desired state (another schema's view, a rule, a routine body) and now names it.
- **PostgreSQL: a view that reads another view, or calls a declared function, no longer
  breaks every later `diff`.** The comparison checks each live view's file against the
  desired tables in a scratch schema, which held tables only, so such a view could not be
  created there: once applied, `diff` and `apply` failed with SQLSTATE `42P01` or `42883`
  even with nothing changed. The declared views, functions and procedures are now created
  in the scratch schema first, in dependency order. `42883` gains a hint.
- **An engine error reads the same whichever stage raised it.** A PostgreSQL error hit
  during a re-definition, a migration or a comparison used to reach the output as the raw
  exception text — the SQLSTATE hints applied to the declarative publish only, and a
  comparison's message ended in the statement offset (`POSITION: 94`) of SQL the reader
  never sees. Every stage now shows the SQLSTATE, the engine's message, and the hint where
  one is curated. `2BP01` (another object still depends on what a statement drops) gains a
  hint.
- **A failed publish no longer lists Schemorph's own history table.** The engine's notice
  that the history table would be dropped — excluded from every plan — appeared among the
  failure's messages; a successful apply already hid it.
- **Exit code `2` is documented for `status` too.** `status` exits `2` when there is drift
  or a migration waiting to run; `docs/errors.md` and the CLI manifest's top-level table
  described `2` as `diff` only.
- Three relative links in the documentation pointed at files that do not exist.

### Changed

- **PostgreSQL: a gated column drop withholds only itself.** A column the desired state
  no longer declares is dropped by an `ALTER` of its table, and the destructive gate used
  to answer for the whole table — so one removed column held back every other change to
  it, a column added beside it included. The desired state's additive half stayed
  unapplied, and a re-diff reported "No applicable changes" with exit code 0 while the
  columns it declared were missing. The plan now carries the table's change without the
  `DROP COLUMN` statements: the action is `warning`, its `sql` is what runs, and
  `SCHEMORPH001` still names the withheld drop. With `--allow-destructive` nothing
  changes. SQL Server still gates the whole table (the engine publishes a difference
  whole); its `SCHEMORPH001` now says how many other statements were held back with the
  drop.
- **Plan format 1.9: `excluded[].statements`.** When only part of an object's change is
  withheld, the object appears both among `changes` and in `excluded`, so its name no
  longer says which statements do not run — this field quotes them, and the review
  document lists them under *NOT EXECUTED*. Null when the whole object is excluded.
  Additive; `planHash` changes only for plans that now withhold part of a change instead
  of all of it — they execute something different.

### Added

- **Error envelope: `engine`.** When a failure is an error the database engine raised, the
  envelope carries `engine: {code, translated}` — the engine's own code (a PostgreSQL
  SQLSTATE, or `Msg <number>` for SQL Server) and whether Schemorph translated it into a
  next step. A translated one has the translation as the envelope's `hint` (or in the
  message, on an apply stage whose hint reports what committed); an untranslated one is
  marked `untranslated engine error` in the message, so the database's words are never
  passed off as the tool's. SQL Server has no curated translations yet; a failed publish
  now names the server's error number instead of the publish framing around it. Absent
  when the failure was not the engine's.
- **`SCHEMORPH012` — a column added beside a withheld column drop may be a rename.** The
  column analogue of `SCHEMORPH011`: with the drop withheld, the addition applies alone,
  leaving a new empty column beside the old one that still holds the values. That is the
  first step of an expand/contract migration if it was meant; if the new column is the old
  one renamed, rename it in the database first, then diff again — or copy the values
  across before enabling the drop.

### Dependencies

- `Microsoft.SqlServer.DacFx` 170.5.96, `Microsoft.Extensions.Hosting` 10.0.12.

## 0.14.4 — 2026-09-24

### Added

- **`SCHEMORPH011` — a plan that creates a table while dropping one that holds data now
  says that this is what a rename looks like.** Desired state carries names, not
  identities, so a renamed table reaches the plan as a `CREATE TABLE` beside a gated
  `DROP TABLE`; the create applies on its own and leaves an empty table beside the full
  one. The warning names the dropped table and every table being created, and says what
  to do if one of them is the rename: rename it in the database first (and any constraint
  named after it), then diff again. It changes nothing in the plan and asserts nothing —
  an unrelated create and drop in the same change set get the same message, which is why
  it is a warning and not a rename. See `docs/limitations.md` (*A rename is planned as a
  drop and a create*).

## 0.14.3 — 2026-09-13

### Fixed

- **A PostgreSQL view whose body names its schema explicitly (`FROM public.t`) is now
  compared inside the shadow schema too, so a table and a view that change in the same
  plan converge in one `apply`.** `0.14.2`'s column comparison creates the file's query
  under a throwaway name inside the shadow schema, where the desired tables already have
  their new shape — but it only renamed the view's own target, so a schema-qualified
  table reference in the body resolved past the shadow to the live table, which at `diff`
  time does not yet have the column the desired view selects. `diff` and `apply` then
  failed up front with `SQLSTATE 42703` (`column b.c does not exist`), and the only way
  through was applying the table change in a separate earlier run. Body references to the
  connection's schema are now retargeted into the shadow with the same parse-tree rewrite
  the tables themselves go through; references to some other schema pass through untouched,
  as they do for tables. Bare references (`FROM t`) were unaffected and still are.
- **A programmable object that has disappeared from the database is re-created even when
  its file did not change — `status` no longer reports "No drift" for an object that is
  not there.** The re-definition plan compared the file's checksum with the ledger and
  nothing else, so a view, function, procedure, or trigger dropped after it was recorded
  (by hand, by a `CASCADE`, by a partial restore) kept a matching checksum: `diff` and
  `status` saw no change and `apply` did nothing, indefinitely, while tables in the same
  situation were correctly re-planned. Objects the checksum would skip are now also
  checked for existence in the live catalog (by name and kind, both providers); one that
  is absent is planned as a redefine with the explanation "the object no longer exists in
  the database" and re-created by the same idempotent script. This adds one catalog query
  per `diff`/`apply`/`status` when the desired state has programmable objects. Rationale
  and the exact rule: [docs/adr/0002](docs/adr/0002-hybrid-object-strategy-model.md).
- **A failed PostgreSQL `apply` no longer reports rolled-back work as committed.** Under
  `atomicity: "transactional"` a `redefine` or `migration` stage failure rolls the whole
  session back, but the error envelope still said "Committed before the failure: 1
  declarative change(s), …" with matching `committed` counts — the one claim that was not
  true, and one a reader acted on. The envelope's `committed` is now what the database is
  known to hold: all zero after a rollback, with the hint reading "The session was rolled
  back — nothing was committed" and naming what ran and was undone. If the rollback
  itself fails to confirm, the hint says the outcome is unknown and points at `status`,
  exactly as a commit-acknowledgement failure already did. `partial` atomicity (SQL
  Server) is unchanged. Details: [docs/errors.md](docs/errors.md#a-failed-apply-stage-and-committed).
- **A view that does not exist live yet no longer carries the `CREATE OR REPLACE VIEW`
  column-list warning on its plan action.** Creating it is a plain `CREATE` with nothing to
  compare against, so the plan reports it as safe instead of asking the reviewer to check a
  column list that has no live counterpart.

## 0.14.2 — 2026-09-10

### Fixed

- **A PostgreSQL view whose column list changes anywhere but the end now redefines
  successfully instead of failing `apply` at `SQLSTATE 42P16`.** `CREATE OR REPLACE VIEW`
  can only append output columns, so a rename, reorder, retype, or removal used to reach
  `apply` (reported `risk: "warning"` since `0.14.1`, but still executed as `CREATE OR
  REPLACE VIEW`) and fail there, sometimes leaving the database partially updated. The
  provider now detects the incompatible case ahead of time — by actually creating the
  file's query under a throwaway name and comparing its columns against the live
  definition — and plans a `DROP VIEW` + `CREATE VIEW` instead when nothing depends on the
  view. When something does depend on it, `apply`/`diff` now refuse up front
  (`SCHEMORPH010`, see [docs/errors.md](docs/errors.md)) rather than attempting an
  automatic `CASCADE`, which is not implemented. A view whose columns still fit the
  append-only shape `CREATE OR REPLACE VIEW` allows no longer carries the blanket warning
  either — only a view that actually needs the fallback does.

## 0.14.1 — 2026-09-09

### Fixed

- **PostgreSQL view redefinitions no longer report `risk: "safe"` unconditionally.** `CREATE OR
  REPLACE VIEW` can only append output columns — PostgreSQL rejects renaming, reordering, or
  retyping an existing one at apply time (`SQLSTATE 42P16`), so a redefinition plan for a view
  whose column list changed anywhere but the end was previously shown as safe and then failed on
  `apply`, sometimes leaving the database partially updated (the table's column added, the view
  still on its old definition). The plan now reports `risk: "warning"` for a PostgreSQL view
  redefinition and explains why in the plan's `explanation` field, so the failure is visible
  before `apply` runs it, not after. SQL Server's `CREATE OR ALTER VIEW`, and every other
  programmable object type on both engines, is unaffected — this dialect's `CREATE OR REPLACE
  VIEW` restriction has no equivalent there.

## 0.14.0 — 2026-08-31

### Added

- **Plan format `1.8`: `changes[].statementCount`.** `changes.Count` is an object count, not a
  size — several statements against one object (e.g. three `CREATE INDEX` on the same table)
  fold into a single `alter` entry, so summing plan size from `changes.Count` alone always
  undercounts. The new field says how many statements each entry's `sql` runs; present exactly
  when `sql` is, and excluded from `planHash` (it describes `sql`, not a different execution) —
  a hash captured under `1.7` still matches. See [docs/plan-format.md](docs/plan-format.md).

## 0.13.0 — 2026-08-28

### Added

- **PostgreSQL apply failures now carry a curated, actionable hint alongside the raw SQLSTATE
  code and engine message.** A curated (not exhaustive) mapping covers the SQLSTATE codes an
  apply can plausibly hit in practice — constraint violations, auth/connection/permission
  failures, object-existence races, timeouts — appended to the existing message. An
  unrecognized code passes through unchanged, same as before.

## 0.12.1 — 2026-08-28

### Fixed

- **SQL Server desired-state rendering is now order-deterministic.** `TSqlModel.GetObjects`'
  enumeration order is undocumented by DacFx, unlike the PostgreSQL provider's catalog
  queries (which already carry an explicit `ORDER BY`). Every object list is now sorted by
  full name before rendering, so desired-state output is reproducible across runs and
  independent of the order objects were added to the model — closing the "Known gap"
  recorded in 0.12.0 for the SQL Server side (the PostgreSQL side turned out to already be
  ordered; that gap note was itself inaccurate).

### Changed

- **`ModelContextProtocol` upgraded `1.4.0` → `2.2.0`.** No API-visible change — `schemorph
  mcp` uses stdio transport only, which the SDK's 2.0 breaking changes (session headers,
  SSE) do not touch.

## 0.12.0 — 2026-08-24

### Added

- **The desired-state SQL rendering contract (`inspect`, `schemorph://schema`) is now versioned.**
  `desiredStateFormatVersion` (currently `1.0`) is a new field on the CLI manifest
  (`manifestVersion` 1.5 → 1.6), independent of `planFormatVersion`. It versions the file-tree
  contract itself — directory layout, filename rules, statement shape — the same way
  `planFormatVersion` already versions plan output. A consumer running an ORM alongside
  Schemorph and diffing `inspect` output against its own stored copy can now tell "the schema
  drifted" apart from "the rendering rules changed across an upgrade". Documented in the new
  [`docs/desired-state-format.md`](docs/desired-state-format.md), with a companion recipe at
  [`docs/recipes/orm-schema-drift-check.md`](docs/recipes/orm-schema-drift-check.md) for the
  actual consumption pattern this enables.

  **Known gap, recorded rather than fixed here**: neither provider's catalog query declares an
  explicit deterministic order (no `ORDER BY` in the PostgreSQL provider; DacFx's `TSqlModel`
  enumeration order is undocumented for SQL Server). `schemorph diff` compares parsed models
  rather than raw file text, so this has no effect on diffing today, but the "round-trip stable"
  half of the contract is not yet literally true at the byte level — see
  `docs/desired-state-format.md`'s Stability section.

## 0.11.1 — 2026-08-23

### Fixed

- **The release pipeline's own test step ran without the live SQL Server / PostgreSQL service
  containers CI already provides**, so any test gated on those environment variables silently
  skipped there — a contract regression that only a live database can catch could have passed
  release verification. The release workflow now reuses CI's service-container and
  restricted-role setup verbatim, so release gating is at least as strong as CI.
- **A session commit that throws is no longer left uncaught under `atomicity: transactional`.**
  If the connection drops between the last statement and the commit acknowledgement, `apply`
  now attempts a best-effort rollback and returns a structured outcome
  (`FailureStage.Commit`) instead of letting the exception escape. The CLI and MCP surfaces
  render it through the same "what ran" envelope as the other post-publish failure stages,
  worded as "ran" rather than "committed" — that is the one fact a commit-acknowledgement
  failure cannot know. This path is exercised at the unit level (a fake session throwing from
  `CommitAsync`); reproducing a dropped connection at the exact acknowledgement instant needs
  fault injection and is recorded as a live coverage gap in
  [limitations.md](docs/limitations.md) rather than built out.

## 0.11.0 — 2026-08-21

### Added

- **PostgreSQL: views, functions, procedures and triggers (P3).** `SCHEMORPH_PROVIDER=postgres`
  now diffs and applies programmable objects the same way SQL Server does — idempotent
  re-definition (ADR-0002 strategy 2) rather than structural diffing — using PostgreSQL's own
  native `CREATE OR REPLACE` form for all four kinds. Unlike the SQL Server provider, which
  rewrites `CREATE` to the differently-spelled `CREATE OR ALTER` with a regex, the PostgreSQL
  redefinition script is built by setting one AST flag on the parsed statement and re-rendering
  it — never by pattern-matching the keyword. A view (or a SQL-standard `BEGIN ATOMIC … END`
  function body) that references a table whose column later changes shape is redefined
  automatically even when the object's own file did not change, closing the same staleness gap
  the SQL Server provider already closes. The declared capability list grows to `views`,
  `functions`, `triggers`, `procedures`; only `migrations` remains outside it. See
  [limitations.md](docs/limitations.md) for the two PostgreSQL-specific edges this slice does not
  round out yet: a redefinition whose new shape `OR REPLACE` cannot accept fails loudly rather
  than falling back to a drop and a create, and a programmable object already matching on a
  brownfield database is redefined once on adoption rather than reconciled by a text match (PG's
  `pg_get_viewdef` and its siblings do not preserve deployed text verbatim, unlike SQL Server's
  `sys.sql_modules`).
- **PostgreSQL: versioned migrations (P4).** `SCHEMORPH_PROVIDER=postgres` now runs versioned
  migration scripts (`V<n>__description.sql`) through the same checksummed, run-once ledger
  strategy 3 already provides for SQL Server (ADR-0002) — the provider only supplies execution
  and a dialect safety lint; discovery, ordering, tamper detection and ledger bookkeeping were
  already provider-agnostic. The lint judges the parsed statement tree, never regex-over-text,
  and flags the same constructs the SQL Server provider does: `TRUNCATE TABLE`, an `UPDATE` or
  `DELETE` with no `WHERE` clause, and `GRANT`/`REVOKE` riding a migration (PostgreSQL has no
  `DENY`, the one T-SQL-only construct the SQL Server lint also checks). With this, the
  PostgreSQL provider's declared capability list reaches the full vocabulary — the same range
  SQL Server declares (parity is equal range, not equal limitations; see
  [limitations.md](docs/limitations.md)).

- **PostgreSQL: `atomicity` reads `transactional` — the whole apply is one transaction.**
  `SCHEMORPH_PROVIDER=postgres` now opens a single provider-owned session
  (`IApplySession`) before the pipeline's first stage and threads it through every
  execution call one apply makes — the declarative publish, every redefine, every
  migration, and their ledger rows — committing once at the end or rolling every stage
  back together the first time one fails. This earns the claim the "Fixed" entry below
  walked back: `partial` is no longer this provider's declaration, `transactional` is,
  this time across the whole pipeline rather than the declarative stage alone (see
  [ADR-0004's addendum](docs/adr/0004-failure-semantics-and-resume.md) and
  [ADR-0007's addendum](docs/adr/0007-postgres-engine-selection.md)). SQL Server is
  unaffected and continues to declare `partial`. A migration containing a construct that
  cannot run inside a transaction (`CREATE INDEX CONCURRENTLY` and kin) is now a fatal
  `MigrationException` rather than the `SCHEMORPH109` warning a `partial` provider gets
  — the same constraint `PgDesiredState` already enforces for declarative files, extended
  to migrations now that they run inside the same session.

### Fixed

- **PostgreSQL: `atomicity` corrected from `transactional` to `partial`.** ADR-0007 declared
  `transactional` from what a bare declarative apply could hold, but never checked that claim
  against the redefine and migration stages the same slice work above went on to add — each
  runs through its own connection, with no transaction spanning the three stages, exactly SQL
  Server's shape. The declarative stage itself is still one tool-owned transaction, unchanged;
  only the whole-pipeline claim was wrong. Caught before release — no version ever shipped the
  overclaim. See [ADR-0007's addendum](docs/adr/0007-postgres-engine-selection.md) for the full
  correction and what reclaiming `transactional` for real would need.

## 0.10.1 — 2026-08-18

### Fixed

- **`diff`/`inspect` on PostgreSQL could silently write to the target instead of the comparison
  sandbox, then misreport no changes.** The shadow-schema comparison retargets desired-state DDL
  onto a scratch schema before executing it. If a statement's own target — the table a `CREATE
  TABLE` declares, a `CREATE INDEX` is built `ON`, an `ALTER TABLE` modifies — was schema-qualified
  to something other than the schema the connection resolves (via `search_path`, default
  `public`), the statement passed through unretargeted and executed for real against that schema
  instead of the shadow. Because the shadow then read back empty and the real target now matched
  the desired state, the two sides compared equal and `diff` reported `hasChanges: false` — while
  the desired state's objects were actually created outside the shadow's own cleanup. A second run
  against the same target then failed with a duplicate-object error from the engine, since the
  objects it was about to (re-)create already existed. Fixed by refusing the statement instead:
  when a statement's own target disagrees with the connection's resolved schema, `diff`/`inspect`
  now fail loudly (`compare_failed`) naming both schemas, rather than writing outside the sandbox.
  A statement that merely *references* a table in another schema (a foreign key target, for
  example) is unaffected — that was already a supported cross-schema reference and stays
  pass-through.

## 0.10.0 — 2026-08-18

### Changed

- **Plan format 1.7 — `messages[].objectName`.** A plan-level warning about a specific
  change (`SCHEMORPH001`, `SCHEMORPH101`–`103`, `SCHEMORPH107`, `SCHEMORPH108`) already
  named that change in its prose; there was no structured way to ask "which entry in
  `changes[]` does this message belong to" without parsing English. The field matches a
  `changes[].objectName` for these, and stays absent on messages that are not about one
  object (an engine-level diagnostic, a desired-state file problem). **`planHash` does
  not change** — messages were never a hash input, so a hash captured under ≤1.6 still
  matches. See [docs/plan-format.md](docs/plan-format.md).

- **CLI manifest 1.5 — `provider.vocabulary`.** `provider.capabilities` says what the
  active provider declares; nothing said what the *full* capability line set is, so a
  capability's absence read as "not supported" and "not a capability this tool models at
  all" the same way. `vocabulary` is that full set — today identical to the SQL Server
  provider's own declaration, which is the parity yardstick a second provider grows
  toward. A consumer computes what a provider refuses as `vocabulary` minus
  `capabilities`, without hand-maintaining another provider's declared list to diff
  against.

## 0.9.0 — 2026-08-11

### Fixed

- **Removing a column from the desired state is a destructive change, and is gated
  like one.** A plan is built per object, so a column the files stop declaring
  arrives as an `ALTER` of the table that holds it — the same shape as adding a
  default or widening a type. Risk was classified from that shape alone, so the
  most common way to lose data got the ordinary alter's `warning`, was included in
  every plan by default, and a plain `apply` carried it out. Every row of that
  column was gone, with `--allow-destructive` never asked for and no
  `SCHEMORPH1xx` fired. The gate stood only in front of a `DROP` of a whole
  object, which is the rarer half of the same hazard.

  The criterion has always been the loss rather than the syntax; what was missing
  is that a change's *object and operation* cannot express it. Providers now
  report whether a change removes a column, and the classification reads that
  alongside the operation. A column that is **re-created** is deliberately not
  gated — its new values are the new definition's output, so they are replaced
  rather than lost, and `SCHEMORPH107` describes it as before. The line is
  recoverability.

  **Read this before upgrading.** A change that applied on 0.8.0 can now be
  refused: `diff` reports no actions, `hasDestructiveChanges` stays `false`
  because nothing destructive is *in* the plan, and `SCHEMORPH001` says what was
  held back and why. The change is in `excluded[]` and in the review script.
  Passing `--allow-destructive` restores exactly the previous behaviour, now with
  `risk: "destructive"` and `SCHEMORPH103` on the entry. Gating is per object, so
  a safe change to the same table waits with the unsafe one rather than applying
  beside it — the plan and the apply must contain the same thing.

  **Both providers.** The signal is a dialect judgment and each provider proves it
  from its own comparison rather than from the generated text — PostgreSQL from the
  compared model, SQL Server from the comparison tree, where a removal arrives as a
  `Delete` on the column beneath a change to its table. Reading the script instead
  would make the classification depend on how a generator worded a statement, which
  is not what decides whether rows survive. Both exclude a column dropped and
  re-added under the same name, and neither gates a redefinition: the line is
  recoverability, and it is drawn once.

### Added

- **[limitations.md](docs/limitations.md) states what a rename becomes.** Objects are
  matched by name, so a renamed one is planned as a drop beside a create and no rename
  statement is emitted — true on both engines since the first release, and the one entry
  that page was missing. What makes it worth a section is that the shape arrives while
  the values do not: the row survives and the column carries the requested name holding
  nothing, so every check short of reading a value agrees the rename worked.

  The column gate above is what keeps it from being quiet, and it is why the two
  entries are worth reading together: a rename is the easiest way to reach a column
  removal by accident, since it does not look like removing anything. Both engines now
  refuse it and say so. Also documented: why inferring the rename from shape would be
  worse than refusing to — a wrong guess lands data in a column it does not belong to,
  which nothing downstream reports — and the order of operations that keeps the values
  (`RenameTests`, both providers).

- **`SCHEMORPH108` — a plan says when it drops an index the desired state does not
  declare.** Since 0.7.0 an undeclared index is planned away, and correctly so:
  the files are the whole truth about a table's indexes. It is also correctly
  **not** gated — an index holds no data of its own, which 0.7.0 measured on both
  engines. But the lint band said nothing either, and that silence is read. A
  reviewer who has learned that this band speaks up when something is at stake
  sees no warning and concludes there is nothing to lose, while the queries that
  index answered fall back to a scan.

  Saying it required widening what the band is about, from *data that does not
  survive* to **cost the apply changes** — data loss being the most expensive kind
  rather than the only one. Nothing about gating moved: what fires here and what
  the destructive gate stops remain separate questions, and this fires on a change
  that runs by default. Upgraders gating CI on the `SCHEMORPH1xx` band (the shape
  the [plan-comment recipe](docs/recipes/github-actions-plan-comment.md) suggests)
  can fail on a plan that passed before, without the plan itself having changed.

### Changed

- **`planHash` moves for any plan containing a change that removes a column, on
  either engine.** Risk is part of what the fingerprint binds, and that change's
  risk is now `destructive`. A hash captured under 0.8.0 no longer matches and the
  apply refuses rather than running unreviewed DDL — fail-closed, the designed
  direction. No plan property changed and the format version is unchanged: this
  is a classification correction, not a contract addition.

## 0.8.0 — 2026-08-03

### Fixed

- **The review document now says which of its statements do not run.** The document is
  the engine's own update script, reproduced exactly so that what a person reviews and
  what an apply executes are one artifact. That fidelity has a consequence nobody was
  told about: the engine writes the script over the whole comparison, so it can contain
  DDL for objects the plan drops — and reading a review document, a statement means
  "this runs".

  Two kinds of object land there. Schemorph's history ledger is compared like any other
  table and is not part of the desired state, so every run against a target that already
  has one — that is, every target after the first apply — produced a `DROP TABLE` for it
  in the reviewed text. It was never executed, and the plan, the change count and the
  messages all stayed silent about it, because the ledger is deliberately invisible in
  user-facing output. Destructive changes gated out of a plan are the same shape: warned
  about, dropped from execution, still present in the script.

  A reviewer had no way to tell any of that from the text they were signing. The header
  now names those objects above the script, with why each one does not execute, and
  bounds itself explicitly — anything not listed does run. Naming them matters more than
  the false stop it prevents: an operator who learns that a `DROP` here is inert will
  wave through the one that is not.

### Changed

- **Plan format 1.6 — `excluded[]`.** The same fact on the machine path: automation
  reading `changes` and `hasDestructiveChanges` could not see those statements either,
  since both describe what executes. The field is always present and empty when a plan
  runs everything its script contains. **`planHash` does not change** — it is derived
  from the actions and script the hash already binds, and a plan's identity must not
  move because it started explaining itself better, so a hash captured under 1.5 still
  matches. See [docs/plan-format.md](docs/plan-format.md).

## 0.7.0 — 2026-07-30

### Added

- **Indexes are declared state on PostgreSQL.** The provider plans and applies index
  additions, removals and redefinitions, and `indexes` joins its declared capability
  list; an index difference no longer refuses. An index change is reported as a change
  to the table it is on, which is how the SQL Server provider has always reported it —
  the two plans read the same. Because the desired state is now the whole truth about a
  table's indexes, **an index the files do not declare is dropped**, and appears as a
  `DROP INDEX` in the review script like any other planned statement. Indexes a
  constraint owns stay out of it: they belong to the constraint that creates them.

  **That drop is not gated by `--allow-destructive`**, on either engine — measured, not
  assumed. An index holds no data of its own, so removing one classifies as an ordinary
  alter, the same classification the SQL Server provider has always given it. Read the
  consequence before the first apply: a repository that was *refused* on 0.6.0 because
  the live database carried an index the files never mentioned now plans that index
  away, and the default `apply` will carry it out. `diff --format sql` shows the
  `DROP INDEX` before anything runs, and that review script is the place to catch it.
  No `SCHEMORPH1xx` fires — the band is about data that does not survive, and this is
  query time rather than rows.

  Foreign keys are the case worth naming, because PostgreSQL creates no index for one on
  its own. A foreign-key column without a supporting index is a table scan on every
  lookup through that key, and until now the provider could not be asked to fix it.

### Fixed

- **An index whose definition drifted could be reported as no change at all**
  (PostgreSQL). The comparison identified an index by a projection over its columns,
  built from `pg_get_indexdef(oid, n, …)` — and that rendering carries only the bare
  column or expression. Sort direction, `NULLS FIRST`/`LAST`, operator class and
  collation are all absent from it, whatever the pretty flag says. Two indexes differing
  only there were therefore equal to the tool: `diff` printed no changes, `status` came
  clean, and the difference stayed in the database with nothing left to plan it away. It
  is not a cosmetic set: an index is a set of columns *under an ordering*, and the four
  aspects decide which queries the index can answer. The comparison now takes the
  engine's whole `CREATE INDEX` rendering, exactly as constraint definitions are taken,
  with the one qualifier that differs between two schemas removed from its `ON` clause.
  Pinned by live tests that seed each aspect on one side only and require the plan to
  see it and then converge.

### Changed

- **`CREATE INDEX CONCURRENTLY` in a desired state is refused** (PostgreSQL,
  `not_implemented`) rather than silently serialized. A concurrent build cannot run
  inside a transaction, and a PostgreSQL apply is one transaction the tool owns — the
  guarantee it declares as `transactional`. Honoring the keyword would drop one of the
  two without saying which, and both are the caller's to trade. See
  [limitations.md](docs/limitations.md) for the two ways through it, and
  [ADR-0007](docs/adr/0007-postgres-engine-selection.md)'s 2026-07-30 addendum for why
  marking the plan is not yet an option.

## 0.6.0 — 2026-07-30

### Fixed

- **Removing a column's generation expression no longer discards its values**
  (PostgreSQL). Both directions of a generation-expression change were synthesized the
  same way — drop the column, add it back — on the reasoning that a generated column's
  contents are derived and therefore reproducible. That reasoning inverts at exactly the
  point this change is made: once the desired state removes the expression, the values
  become ordinary data, and the expression that could recompute them is the thing being
  removed. So an apply that was asked to *keep* a column and stop computing it returned
  every row of it as `NULL`, with no warning, on a change whose plan reads as an ordinary
  in-place alter. Dropping an expression is now `ALTER COLUMN … DROP EXPRESSION`, which the
  engine performs in place and losslessly, and a type, default or `NOT NULL` difference on
  the same column still gets its own statement. The other direction is unchanged and
  remains a rebuild — there is no in-place form for it on the supported baseline, and the
  new values are the expression's output by definition. Pinned by a live test that loads
  rows, converts, and asserts both the retained values and an empty re-diff.

- **Adding a column to an existing table no longer drifts forever on PostgreSQL.**
  The engine appends a new column whatever order the desired state lists it in, so a
  file that places it ahead of trailing audit columns can never match the live table
  positionally — and the comparison was treating ordinal position as state. Every
  `diff` after the `apply` re-proposed the same table: the plan never emptied, `status`
  never came clean, and any convergence gate built on them stayed red on a database
  that was in fact correct. Column order is now excluded from the comparison, which is
  the policy the project has stated since 0.3.0 — *Schemorph diffs state, not ordinal
  position* — and which the SQL Server provider already implemented; the second
  provider had not inherited it. Documented in [limitations.md](docs/limitations.md),
  including what to do when column position is material to an application.
- **A PostgreSQL `apply` no longer reports changes it did not execute.** The applied
  list was computed from the comparison before any DDL was synthesized and returned
  regardless of whether a statement existed, so a change the synthesizer could not
  express was reported as applied — and recorded in the history ledger as a success
  row, for work that never happened. The provider now checks its own two halves
  against each other: every synthesized statement carries the table it belongs to, and
  a change no statement carries fails the operation with **`SCHEMORPH009`**, naming
  the change. Nothing is applied and no plan is emitted, so a caller cannot mistake it
  for convergence. The check is per object rather than a count, so a gap beside a
  change that *did* synthesize is caught too. Deliberately provider-local: on SQL
  Server the update script is a review artifact and the publish is the execution path,
  so a missing script there does not mean nothing ran.
- **`diff --format sql` no longer blames a diagnostic that cannot have fired.** Its
  refusal asserted `SCHEMORPH002` — a code only the SQL Server provider emits — so on
  another provider it named a script-generation failure that never occurred while
  hiding the real cause. The refusal now quotes the diagnostic codes the plan actually
  carries, and says plainly when the plan carries none. Which diagnostic explains a
  missing script is the provider's to report; the core no longer asserts one (the same
  correction `SCHEMORPH008` needed in 0.3.1).

### Added

- **PostgreSQL plans explain themselves, and the safety lint has something to read.**
  `changes[].sql` was reserved as `null` on this provider, so a plan named the objects
  it would change without showing the DDL for any of them — and the two lint rules that
  read those slices (`SCHEMORPH101`, `SCHEMORPH102`) could never fire, including on the
  real hazard of adding a `NOT NULL` column with no default to a table that already
  holds rows. The provider now attributes every synthesized statement to the object it
  belongs to as it emits it, so attribution is exact rather than recovered by parsing
  the script back. The `NOT NULL`-without-default judgment is made on the model, not on
  the emitted text: it fires only for a table that already exists, and never for
  identity or generated columns, where the engine supplies the value. A table rebuild
  is never claimed — this provider alters in place and has no rebuild path.
- **`SCHEMORPH107` — a plan says when a column is re-created rather than altered.** A
  change is planned per object, so a table entry reads as one in-place alter even when
  carrying out the request means dropping a column and adding it back; the table and its
  other columns survive, that column's values do not, and nothing in the plan said so.
  The new lint code says it, in the same warning band and on the same terms as the rest:
  judged on the model rather than on the emitted text, so it fires only where it is
  proven, and it never changes the exit code. On PostgreSQL one shape reaches it — a
  column that gains a generation expression or changes the one it has, which has no
  in-place form on the supported baseline. Losing an expression is performed in place and
  keeps every value, so it deliberately does not warn. Providers that never re-create a
  column leave the signal off, exactly as `SCHEMORPH102`'s table rebuild is off where
  there is no rebuild path. Worth stating for upgraders: a plan can carry this warning
  where it previously carried none, so a pipeline gating on the `SCHEMORPH1xx` band —
  the shape the [plan-comment recipe](docs/recipes/github-actions-plan-comment.md)
  suggests — can fail on a change that passed before. That is the warning doing its job,
  but it arrives without the plan itself having changed.
- **Plan format 1.5** — `changes[].sql` populated on every provider (additive; the field
  has existed since 1.0). Two consequences are documented in
  [plan-format.md](docs/plan-format.md): a plan can now carry lint warnings it did not
  carry before, and every plan hashes to a new value (the slice is bound by `planHash`
  since 1.4, and the fingerprint's delimiters changed — see below). Earlier hashes
  fail closed.

### Changed

- **The apply gate's fingerprint can no longer have its boundaries moved by the content
  it hashes.** `planHash` is a SHA-256 over the plan's shape and the executed script, and
  the parts were joined with a pipe between an action's members and a newline between
  actions — two characters SQL text holds routinely, since a change's DDL slice is
  multi-line and may contain any printable character. Where a delimiter can occur inside
  the data, it is the content that decides where one field ends and the next begins, so
  two materially different plans can in principle reach the same input string and
  therefore the same hash — and this hash exists precisely so that a reviewer's signature
  cannot be transferred to a different apply. The boundary between the shape and the
  script was already delimited by a character neither input can contain; the same
  treatment now applies inside the shape (`US` between an action's members, `RS` between
  actions), so every boundary comes from the encoding rather than from the data. Pinned by
  tests that construct two plans whose old encodings collided. No plan property changed,
  but the same plan hashes to a different value than it did in 0.5.2 — a hash captured
  earlier fails closed, which is the designed direction.

- **[plan-format.md](docs/plan-format.md) no longer understates what `planHash` covers.**
  It described `changes[].sql` as "excluded from `planHash`", which stopped being true in
  0.5.2 when the fingerprint began binding the executed script. A consumer reading it
  would have believed an attributed slice could change without invalidating a signed
  hash — the exact false assurance the fingerprint exists to remove. The field row and
  the `planHash` row now both state that every change's `sql` is bound, whatever its kind.
- **A refusal no longer points at a label the reader cannot look up.** Two PostgreSQL
  refusals ended with an internal development-plan label — *index changes (…) — slice P2*,
  *programmable objects (…) — slice P3* — which named nothing a user of the released tool
  can find, in the one message whose whole job is to say what is and is not handled. The
  refusals now name the unhandled work and stop there; what *is* handled still arrives
  with them, from the declared-capability hint that has always accompanied them. The same
  sweep removed internal-only references from source comments and test names throughout,
  so what ships explains itself from what ships.
- **[limitations.md](docs/limitations.md) describes two providers instead of one.** It
  still said SQL Server was the only engine and PostgreSQL a plan, which stopped being
  true at 0.5.0. It now states the declared PostgreSQL scope, that everything outside
  it is refused rather than half-planned, and that parity means an identical contract —
  not identical limitations.

## 0.5.2 — 2026-07-24

### Fixed

- **The apply gate now binds what executes, not just an object-level summary of it.**
  `planHash` hashed each change's name, type, operation and risk — but a change is
  planned per object, so two plans that alter the same objects with the same operation
  and risk but **different DDL** (a column added vs. only a constraint re-added) shared a
  hash. A reviewer could sign one plan's hash and `apply --expect-plan` would pass a
  materially different apply. The fingerprint now also covers the executed script — the
  declarative update script and each re-definition's SQL. The exposure was widest on the
  Postgres provider (its per-change `sql` is null), but the collision was
  provider-agnostic; both are fixed.
- **Plan format 1.4** — `planHash` now includes the executed script text (additive: no
  JSON field changed, but the same plan hashes to a new value). A hash captured under an
  earlier format no longer matches and the apply refuses rather than running unreviewed
  DDL — it fails closed. The script text itself is not embedded in the plan JSON;
  reviewers read it through the review script / `diff --format sql`.
- **The apply now populates the executed script for both providers, and the two
  operations generate it the same way.** The SQL Server provider previously handed the
  apply gate no script (only the object-level shape); it now generates the script and
  its per-change attribution the same way `diff` does, so the gate compares like for like.
- **The migration ledger table is created after the comparison, not before it** (SQL
  Server). With `planHash` binding the script, a ledger table present in the target but
  absent from the desired state made the generated script carry a spurious `DROP`,
  diverging from the pristine target `diff` compared and tripping the gate on an
  unchanged plan. Initializing it after the comparison keeps apply's target identical to
  diff's; ledger recording is unaffected (the table exists before any row is written).

## 0.5.1 — 2026-07-23

### Fixed

- **Postgres `CHECK (col IN (...))` on a `varchar` column no longer drifts forever.**
  The catalog re-renders such a constraint into a cast chain that reaches its fixed point
  only in the second generation; the shadow pipeline read the desired side one generation
  short, so every `diff` after an `apply` re-proposed the same constraint and `status`
  never came clean. The shadow now normalizes CHECK constraints to the engine's fixed
  point, so declarative loops with enum-style CHECKs converge. (`text` columns were never
  affected — the cast chain is varchar-only.)

## 0.5.0 — 2026-07-22

### Added

- **PostgreSQL provider — first slice: the table core.** `SCHEMORPH_PROVIDER=postgres`
  selects it (default stays `sqlserver`; existing consumers are unaffected). Declared
  capabilities: `inspect`, `tables`, `columns`, `constraints`, `schemas` — inspect,
  diff and apply over those, with the declarative apply running as **one tool-owned
  transaction** (applied entirely or not at all). Everything outside the declared list
  is refused with an explicit error naming what the provider does support, rather than
  half-planned. Comparison is native `pg_catalog` with shadow-schema normalization
  (ADR-0007); the migration ledger lives inside the target schema. A database-owner
  role with `CREATE SCHEMA` suffices — no superuser, no `CREATEDB`, no extensions.
- **Plan format 1.3** — a plan now declares its `atomicity` (`transactional` |
  `partial`; additive, excluded from `planHash`). **CLI manifest 1.4** — a `provider`
  block carries the active provider's name and capability list.
- CI runs the Postgres provider tests against a live `postgres:16` container under a
  deliberately restricted role (`NOSUPERUSER NOCREATEDB`), so the permission baseline
  above is exercised on every commit, not assumed.

### Changed

- Self-contained binaries grow by the Postgres stack: win-x64 measured
  188,877,831 bytes vs 181,835,572 in 0.4.0 (+7.0 MB, +3.9%; Npgsql + the pinned
  `pgsqlparser` native used for shadow rewriting).

## 0.4.0 — 2026-07-21

### Added

- **`diff --format sql`** — the whole plan as one review document a person can read and
  sign, in execution order, with the `planHash` in its header. The declarative stage is
  the engine's own update script verbatim and re-definitions follow each verbatim, so the
  text reviewed is the text executed rather than a reassembly. Read-only by design: the
  header points at `apply --expect-plan <hash>`, because running the file with a SQL
  client would skip the history ledger, the re-definition ordering and the migration
  run-once contract. Migrations are deliberately not included — they are run-once files
  reviewed in the repository, not regenerated per plan. New recipe:
  [human approval gate](docs/recipes/human-approval-gate.md).
- **A failed `apply` reports where it stopped** — the error envelope carries `stage` and
  `committed{declarative, redefines, migrations}`. Apply runs three strategies in order
  and does not roll back across them, so "where it stopped" is the difference between a
  database that changed and one that did not. Counts rather than names: the ledger
  remains the per-object record, and this exists so a caller need not query it to learn
  whether anything changed at all.
- New error codes: `redefine_execution_failed`, `migration_execution_failed` (a script
  failing against the database — distinct from the same-named `invalid_state` codes,
  which are desired-state problems found before those stages run anything),
  `review_script_unavailable`, and `temp_workspace_unavailable`. CLI manifest 1.3.

### Fixed

- **Failure hints no longer guess.** Several verbs paired `catch (Exception)` with a
  fixed hint, so an `inspect` failure blamed "the connection string and output
  directory" when neither was the cause. Hints now follow the exception, and where no
  cause has been established the hint is **absent** rather than confidently wrong.
- **`--format json` writes exactly one JSON object to stderr on failure**, as
  [docs/errors.md](docs/errors.md) always claimed. The failure paths were echoing
  `[Error] …` lines ahead of the envelope, and the hint "See messages above" pointed at
  messages the JSON did not contain. Applies to `apply`, `diff` and `status`.
- **Intermediate files are the tool's own responsibility.** Schemorph keeps working
  files under `<temp>/schemorph`, creates that directory before use, and reports a
  failure to create it as `temp_workspace_unavailable` — naming the directory and the
  `TMP`/`TEMP` variable rather than an internal `.dacpac` filename the caller never
  asked for. Cleanup can no longer throw over the failure it is cleaning up after
  (`File.Delete` raises when the directory is gone, which is exactly when something has
  already gone wrong).
- **`--format sql` is refused where it means nothing.** Only `diff` produces a review
  document; the other verbs used to accept the flag and quietly render text, which is the
  tool advertising an output it cannot produce.
- **Every MCP tool answers a failure with the same envelope.** `schemorph_diff` and
  `schemorph_inspect` had no error handling at all, so their failures surfaced in the
  MCP framework's shape instead of Schemorph's; `schemorph_status` and `schemorph_apply`
  mapped only some exception types. All four are uniform now.

## 0.3.1 — 2026-07-21

### Fixed

- **`SCHEMORPH008` fires on the effect, not a guessed cause.** It was keyed on the
  engine reporting a missing server-scope `VIEW ANY DEFINITION`, so it fired on every
  least-privilege connection this project's own guidance recommends — including ones
  that read the target completely. Four logins against one database refuted both the
  premise and the two fixes proposed for it: a `db_owner` without the server grant reads
  everything, and a login *granted* `VIEW DEFINITION` at database scope but denied on the
  changed object comes back empty, so keying on that permission would have traded a false
  positive for a false negative in a safety warning. The engine does not omit silently
  either — it reports an error in exactly the incomplete cases — so that error is the
  trigger, and the message echoes the engine's own reason instead of asserting one.

### Added

- **[docs/failure-semantics.md](docs/failure-semantics.md)** — what the database looks
  like when an apply fails partway, why re-running is the only safe resume, and how to
  read the ledger. Ledger rows mean different things per kind: `declarative` rows are
  written in one batch *after* the publish commits, so a plan with 8 declarative changes
  shows 8 rows or 0, never 3. Reachable from `apply --help`, the `schema` manifest and
  the README.

### Changed

- A top-level `comparisonIncomplete` plan flag was built and then removed as unreachable:
  an incomplete comparison never becomes a plan, because `diff` fails and `apply`
  refuses. Plan format stays **1.2**.
- The integration suite is deterministic: its own parallelism was the load the engine was
  buckling under.

## 0.3.0 — 2026-07-14

### Changed

- **Security principals are outside the declarative model**
  ([ADR-0006](docs/adr/0006-security-principals-out-of-declarative-model.md)) — a
  code-generated desired state never emits users, logins, roles or permissions, so
  comparing them proposed dropping live principals for being "absent". They are excluded
  from the comparison instead.
- **Column order is not compared** — Schemorph diffs state, not ordinal position, so
  adding a column mid-table stays an in-place `ALTER ADD` rather than reading as a full
  table rebuild.

### Added

- `SCHEMORPH008`: a restricted comparison is surfaced rather than silently returning a
  partial result that reads as "in sync".

## 0.2.0 — 2026-07-12

### Added

- **Agent-native surface**: plan format 1.0 → 1.2 (`changes[].actions`, `planHash`,
  per-change explanations and attributed SQL), fingerprint-gated apply (`--expect-plan`),
  an MCP server (`schemorph mcp`) with tools and schema/plan resources, the `status`
  verb, the `SCHEMORPH1xx` safety-lint band, an Agent Skill, and a GitHub Actions recipe
  that posts the plan on schema pull requests.
- **Brownfield adoption**: existing databases and SSDT trees are consumed as-is —
  non-model files are classified out with warnings, and history-less programmable objects
  matching their live definitions are reconciled (recorded, nothing executed) rather than
  re-applied.

## 0.1.0 — 2026-07-12

First public release. `inspect` / `diff` / `apply` / `status` against SQL Server, with
the three-strategy model ([ADR-0002](docs/adr/0002-hybrid-object-strategy-model.md)): structural
changes are diffed, programmable objects are re-applied idempotently via
`CREATE OR ALTER`, and data changes are versioned run-once migrations tracked in a
history ledger. Destructive-change gating, semantic exit codes, a typed error envelope,
and password redaction at every output sink.
