# Limitations

What Schemorph does not do, and what to do instead. Everything here is measured —
each entry is pinned by a test, so if an engine upgrade changes the behavior we
find out rather than assume.

## Expressions that do not round-trip converge the database but not the plan

A declarative tool's core promise is convergence: apply the desired state, diff
again, and the plan is empty. Schemorph pins that invariant across the
expression-bearing shapes — column defaults (literal and function), CHECK
constraints, computed columns, filtered indexes, keys and references
(`ConvergenceTests`).

One shape breaks it. SQL Server does not store a CHECK constraint's text; it
stores a parsed expression and re-emits it in its own form. `IN (...)` comes back
as an OR chain:

```sql
-- what you wrote
CHECK (Status IN ('A', 'B', 'C'))
-- what the database returns
CHECK ([Status]='C' OR [Status]='B' OR [Status]='A')
```

DacFx compares the two expressions as text, so the desired state and the database
it just produced read as different — **forever**. The effects are all the ones
that matter:

- `diff` never empties; `status` always reports drift
- `apply` succeeds, changes nothing, and leaves the same plan behind
- the `--expect-plan` fingerprint is the same non-empty plan's on every run — it never
  becomes the empty plan's, so a CI plan-comment gate never goes quiet

The database itself is correct — the constraint is there and enforced. Only the
comparison disagrees.

**How to spot it:** the plan names the culprit. A change that will not converge
carries the slice of SQL the engine keeps re-issuing, so the churning constraint is
right there in `changes[].sql`:

```json
{ "objectName": "dbo.Orders", "actions": ["alter"],
  "sql": "ALTER TABLE [dbo].[Orders] DROP CONSTRAINT [CK_Orders_Status];" }
```

If the same object and the same constraint come back after a successful `apply`,
this is what you are looking at — not drift, and not a failed apply.

**What to do:** write the expression in the form the engine stores. The tool will
tell you what that is — `schemorph inspect` renders the live database as
desired-state SQL, so applying once and inspecting gives you the canonical text to
paste back:

```bash
schemorph inspect --url "$SCHEMORPH_URL" --out ./inspected
```

This is not specific to `IN`: `BETWEEN`, which the engine stores as `>=` and `<=`,
behaves the same way. A difference of punctuation alone does not — `!=` for `<>` and
redundant parentheses converge. `inspect` is the general remedy.

**Why it is not just fixed:** converging it would mean re-emitting arbitrary
expressions exactly the way SQL Server persists them — reimplementing the engine's
own normalizer, in the consumer of that engine. The cure is worse than the disease,
and a blunt alternative (ignoring check constraints in the comparison) would hide
real changes, which [Design Principles §4](design-principles.md) forbids.

## Column order is not compared

Schemorph diffs state, not ordinal position. A column's physical position is
neither declared in a model nor reachable by an `ALTER`: a column added to an
existing table lands last, whatever order the desired state lists it in, and a
generated file typically lists it ahead of trailing audit columns. Both providers
therefore exclude ordinal position from the comparison — SQL Server through
`IgnoreColumnOrder`, PostgreSQL by comparing columns by name.

The alternative is worse in a different way on each engine. On SQL Server,
honoring the difference makes the engine rebuild the whole table (new table, copy
rows, drop, rename) to re-seat a column, turning an additive change into full data
motion. On PostgreSQL there is no rebuild path at all, so the difference becomes a
change no statement can carry out: the plan never empties and the apply has nothing
to run.

**What this means for you:** if column position is material to your application —
a positional `INSERT`, a `SELECT *` whose column order is consumed — name the
columns explicitly. Schemorph will not reorder a table to match a file, and does
not report the difference as drift.

## A rename is planned as a drop and a create

Objects are matched by name, so one that changed its name is not one object seen
twice — it is one that stopped being declared and another that started. Both
providers plan it that way: a column rename becomes an `ADD COLUMN` beside a
`DROP COLUMN`, a table rename a `CREATE TABLE` beside a `DROP TABLE`. No rename
statement is ever emitted — measured on both engines (`RenameTests`).

**The shape arrives and the values do not.** The row survives, the column has the
name the files asked for, and it holds nothing. Every check short of reading a
value agrees that the rename worked, which is why this is worth stating rather
than leaving to the plan to imply.

What stands between that and a plain `apply` is the destructive gate, on both
engines: the drop half is classified destructive, `SCHEMORPH001` names what was
held back, and the old column is untouched. Renaming costs you a refusal you have
to read — which is the intended price, since a rename is the easiest way to reach a
column removal by accident. It does not look like removing anything.

Both engines withhold only the `DROP COLUMN`: the added column loses nothing, so it
applies, and what is left is a new empty column beside the old one that still holds
the values — the first step of an expand/contract migration. `SCHEMORPH012` says so.
They get there differently. PostgreSQL separates the drop statement from the rest of
the table's change. **SQL Server** publishes a difference whole, so it compares
against the desired state with the column put back — the live definition of the
column, the defaults, checks and indexes that hang on it, and the type, sequence or
function its definition reads that the desired state dropped — and the engine never
writes the drop; the plan names the withheld statements in `excluded[]`. When the
column cannot be put back faithfully, `SCHEMORPH017` says why and the table's whole
change is withheld, with everything that depends on the table (`SCHEMORPH015`). One
case that way by design: a column of a system-versioned table, whose history table is
not a table the desired state declares and so cannot be given the column back.

At table granularity both engines behave like PostgreSQL does for columns: the
create is safe on its own and applies while the drop is withheld. What is left is
an empty table beside the full one, and the next diff still reports the drop.

That combination — a table created while a table is dropped — is the one shape a
rename can take that the plan can point at without guessing, so it does:
`SCHEMORPH011` names the dropped table and every table being created, and says what
to do *if* one of them is the rename. It asserts nothing and changes nothing in the
plan; a create and a drop that are unrelated get the same message.

**Why it is not just fixed:** the two snapshots carry nothing that separates a
rename from a removal plus an unrelated addition — the identity a rename asserts
exists only in the author's head, and never reached the files. A tool could guess
from shape (same type, one name in, one name out) and then execute the guess; the
failure mode of a wrong guess is data landing in a column it does not belong to,
which is worse than losing it visibly, because nothing downstream reports it. An
out-of-band hint would instead move the assertion outside the desired state, where
the plan can no longer check it against anything.

**What this means for you:** state the rename where the tool can see it — a
**pre-stage script** — and update the desired state to the new name in the same
change. Pre-stage scripts (`--pre <dir>`, `V####__description.sql`) run once, before
the declarative stage, and are recorded in the history ledger; the plan is computed
as of after them, so it shows no drop and no create, and the values stay where they
were. The rename is the engine's own statement (`ALTER TABLE … RENAME …`,
`sp_rename`), carrying the identity the files cannot. On PostgreSQL one run does it
all: `diff` runs the pending scripts in a transaction it rolls back, and `apply` runs
them in its session. On SQL Server the comparison cannot see a script before it
commits, so it takes two runs — the first plan is the pre-stage alone
(`SCHEMORPH014`), its apply runs it and exits `2`, and the next `diff` and `apply`
plan the rest.

Without a pre-stage script, rename in the database first and then diff — the same
end, outside the tool. Do it the other way round and the plan offers to drop the
column instead — and on PostgreSQL an apply of that plan adds the new column empty.
From there, copy the values across and then enable the drop, or drop the empty
column and rename.

## Ordering across strategies is documented, not automatic

Schemorph runs the declarative publish, then re-definitions, then versioned
migrations ([ADR-0002](adr/0002-hybrid-object-strategy-model.md)). It does not
interleave them, so a migration that must run *between* two structural changes has
to be expressed as two applies. See
[ADR-0004 §6](adr/0004-failure-semantics-and-resume.md).

## Rollback restores shape, not data

There is no down-migration verb. Rolling back a structural change means putting the
SQL files back and applying them — the desired state *is* the rollback target
([ADR-0005](adr/0005-rollback-semantics.md)):

```bash
git revert <commit>            # or: git checkout <good-ref> -- schema/
schemorph diff  --url "$SCHEMORPH_URL" --desired ./schema   # read the plan first
schemorph apply --url "$SCHEMORPH_URL" --desired ./schema --expect-plan <planHash>
```

Two things this does not do. It **cannot bring back data**: a reverse structural diff
restores the shape, not the rows a destructive change removed — recovery from that is
a backup, not a plan. And it does not undo **versioned migrations**: those are events
in the ledger, run once and never un-run. To reverse a data migration, write a new
migration that does the reversing.

Reverting a structural change is usually destructive in the other direction (a column
that was added is now dropped), so the plan comes back gated — expect to pass
`--allow-destructive` once you have read it.

## Security principals are outside the declarative model

Users, logins, roles, role membership, and permissions are excluded from the
comparison ([ADR-0006](adr/0006-security-principals-out-of-declarative-model.md)):
a generated desired state never emits them, so treating their absence as "delete
them" would destroy live principals. Manage them through a separate operational
path.

## A concurrent index build cannot join the declarative transaction

`CREATE INDEX CONCURRENTLY` exists to build an index without holding a write lock,
and PostgreSQL charges a fixed price for that: the statement refuses to run inside
a transaction. PostgreSQL's declarative stage here *is* one transaction the tool
owns — every table, column, constraint and index in that stage lands together or
not at all, regardless of what the provider's overall `atomicity` declares (see
[failure-semantics.md](failure-semantics.md) — `atomicity` describes the whole
apply's three stages, not stage 1 alone; PostgreSQL declares `transactional` there).

The two cannot both hold, and which one to give up is a decision about your
database, not about this tool. So a desired state containing `CONCURRENTLY` is
refused (`not_implemented`) rather than quietly stripped of the keyword or quietly
stripped of the guarantee. Declare the index without `CONCURRENTLY` to let Schemorph
build it inside the apply — or give up the guarantee for that one apply, explicitly:
`apply --online` (MCP: `online`) builds the index after the transaction has committed,
with `CONCURRENTLY`, and validates a CHECK or FOREIGN KEY it added `NOT VALID` the same
way. The stage is opt-in per apply, never chosen from the table's size, and it is **not
atomic** — see [failure-semantics.md](failure-semantics.md#the-online-stage-runs-after-the-commit)
for what it moves, what it leaves when a statement fails, and why re-running converges.
The declared index never carries the keyword: how an index is built is a property of the
apply, not of the state.

What the option does not cover: **a partitioned table's foreign keys** (before PostgreSQL 18
the engine has no `NOT VALID` form for them; they are added in the transaction on every
version, and `SCHEMORPH110` says which lock they hold), **PRIMARY KEY,
UNIQUE and EXCLUDE constraints** (no `NOT VALID` form, so they are added in the
transaction as before), and **SQL Server**, whose online options are a separate decision
(the option is refused there with `not_implemented`; the check of existing rows against a new CHECK or FOREIGN KEY runs
in this stage without it - see [failure-semantics.md](failure-semantics.md#the-online-stage-runs-after-the-commit)). A migration that needs an index the
online stage builds cannot use it in the same apply - migrations run before the stage.

## A PostgreSQL table cannot be repartitioned by a desired state

A partitioned table and each of its partitions are tables of their own: `inspect` writes a
file for each, and each is created, changed and dropped as its file says. What the engine has
no statement for is refused with `not_implemented`, naming each table, before anything runs:
another partition key, an ordinary table that becomes partitioned or a partition (and the
other way round), a partition that moves to another parent, and a changed generation expression
of a partition's own. Each of these takes a new table and the rows moved over — do it in the
database or in a migration, and bring the files in line.

- A changed bound detaches the partition and attaches it with the new one in the same
  transaction. Its rows stay; the engine reads them all to check them against the new bound,
  and one that does not fit fails the apply. So does a row in another table whose foreign key
  points into the partition: the engine does not detach it then.
- A partition no file declares is dropped with its rows, behind the same gate as any table
  (`SCHEMORPH001`). To keep the rows, detach the partition in a migration and declare it as a
  table.
- Adding a partition next to a default one fails when the default partition holds rows that
  belong to the new one; `SCHEMORPH111` says so in the plan. Move them in a pre-stage script.
- A partition's file holds only what is its own. The columns, constraints and indexes it has
  because its parent has them belong to the parent's file; a default, a generation expression
  or a `NOT NULL` the partition has and the parent does not is in the partition's column list.
- Declare a partition with `CREATE TABLE … PARTITION OF`. `ALTER TABLE … ATTACH` / `DETACH
  PARTITION` in a desired-state file is refused: it is a step, not a state. A partition that
  was attached in the database reads the same as one created in place.
- Refused wherever they are met: a partition that is a foreign table, a partition whose
  parent is in another schema, and (before PostgreSQL 17) a partition with an identity column
  of its own.
- An index of a partition's own that fits an index of its parent is taken over by the parent's
  when that one is built later: the file still matches. The engine does not compare the sort
  direction when it decides that an index fits. With `--online` only an index with the same
  definition is taken over.
- An index `--online` builds for a partitioned table has parts named
  `<partition>_<index>_<hash>`, cut to the engine's 63 bytes. The names belong to no file, like
  the ones the engine gives.
- A partition no file declares, whose drop is held back, gets its part of a new parent index as
  well, though the plan lists only the declared partitions.
- Table inheritance that is not partitioning (`INHERITS`) is refused as well, in a file and in
  the target schema: `not_implemented`, naming the file or the tables.

## What a PostgreSQL table file does not carry

A table's columns (type, collation, nullability, default, identity, generation expression), its constraints, its indexes with
their storage parameters, its partitioning and whether it is `UNLOGGED` are read, compared and written. The rest of what
PostgreSQL keeps about a table is not, and `diff` does not report a difference in it:

| Setting | In a table file |
|---|---|
| Storage parameters of the table (`WITH (…)`, `SET (…)`), `TABLESPACE`, access method, `STORAGE`, `COMPRESSION`, `STATISTICS`, column options, `CLUSTER ON`, `REPLICA IDENTITY`, `OWNER TO`, the parameters or tablespace of a constraint's index, `UNLOGGED` on a partitioned table | Warning `SCHEMORPH020` names each; the rest of the file is the desired state as usual |
| `ENABLE` / `FORCE ROW LEVEL SECURITY`, switching a trigger or a rule on or off, `TEMPORARY` | Refused, `not_implemented`: without it the table would let through what the file says it does not |
| Policies, rules, comments, `GRANT` | Not table statements: a file that contains one is skipped (`SCHEMORPH006`) |

Set them in a migration. Row-level security and its policies are access control, which stays out of the
declarative model with roles and grants ([ADR-0006](adr/0006-security-principals-out-of-declarative-model.md)). `diff` does not
tell you that a table lost its policies: check `pg_class.relrowsecurity` and `pg_policy` where you depend on them.

A declared trigger is on, and a declared foreign key is kept. When `ALTER TABLE … DISABLE TRIGGER` turned either off, `apply`
puts it back: the trigger is defined again, and the foreign key is dropped and added, which checks the rows that came in
meanwhile. A trigger in the `REPLICA` or `ALWAYS` mode counts as on, and defining it again returns it to the ordinary mode;
no file can declare those modes.

## A PostgreSQL function/procedure/trigger that changes shape fails loudly, not gracefully

`CREATE OR REPLACE FUNCTION`/`PROCEDURE`/`TRIGGER` is PostgreSQL's own
idempotent form (a `CONSTRAINT TRIGGER` has none, so it is dropped and created), and Schemorph's
redefinition of a programmable object is exactly that statement, re-run whenever the file's checksum changes
(`PostgresProgrammablesTests`, `PostgresProgrammablesLoopTests`). The engine itself refuses
`OR REPLACE` when the new definition is not shape-compatible with the old one
— a function whose parameter list or return type changed, most commonly — and
Schemorph does not catch that refusal and retry as a drop and a create (unlike
views, see below). The apply stops where it is, and rolls back: the
declarative stage that already succeeded and any redefinitions before the
failing one in this run all roll back together with the failing statement —
one provider-owned session
([ADR-0004's 2026-08-20 addendum](adr/0004-failure-semantics-and-resume.md#addendum-2026-08-20-postgresql-earns-transactional))
covers the whole apply — and the engine's own error (its SQLSTATE and message)
is what you see. **What to do:** change the file to something shape-compatible
— other argument types make a new overload, which `OR REPLACE` creates while the
old one is dropped ([below](#a-postgresql-programmable-object-the-files-do-not-declare-is-dropped)),
so it is a changed return type or parameter name on the same argument types that
is refused — or, if the shape change is genuinely wanted, drop
the object yourself first (`DROP FUNCTION "f"(...);`) so `OR REPLACE` lands as
a fresh create next time. Either way, the fix is: change the file (and the
live object, if you took the drop route) and re-run `apply` — the same
recovery as any other rolled-back failure
([failure-semantics.md](failure-semantics.md)). Nothing from the failed
attempt is left partially committed to reconcile by hand.

**On SQL Server this is not a gap to compare against**: `CREATE OR ALTER` runs
through DacFx's own declarative model, which the SQL Server provider already
uses for structural comparison, so a shape-incompatible redefinition there can
be planned as a rebuild rather than simply failing. PostgreSQL's programmable
objects are handled as idempotent text, not diffed structurally, so there is no
equivalent rebuild path yet for functions/procedures/triggers — a real
difference between the providers, not merely an unfinished mirror of one.

**Views are the one exception**: before
planning a `CREATE OR REPLACE VIEW`, the provider creates the file's query
under a throwaway name and compares its columns against the live definition.
When they are not append-compatible (a rename, reorder, retype, or removal —
the shape `CREATE OR REPLACE VIEW` cannot express, SQLSTATE 42P16), the plan
becomes a `DROP VIEW` + `CREATE VIEW` instead — automatically, with no file
change needed. The views in the target schema that read it go with it: a declared
one is dropped first and re-created from its own file right after, and one no file
declares is dropped by the plan anyway. Only an object outside the desired state —
another schema's view, a rule, a routine body — makes `diff`/`apply` refuse up front
(`SCHEMORPH010`, [docs/errors.md](errors.md)) rather than attempt an automatic
`CASCADE`, which is not implemented: drop that object yourself first, or restructure
to avoid the incompatible change, then re-run.

A declared view that reads a column the declarative stage drops, or whose type
it changes — or a table it drops, or a view no file declares any more — would
block that statement (SQLSTATE 2BP01 / 0A000) for as long as it exists, and
re-definition only runs after the declarative stage. So the declarative script
drops such a view first (and any declared view reading it), and the redefine
stage re-creates it from its file, in the same transaction. The plan lists it as
a re-definition that says so. Privileges granted directly on the view do not
survive; re-grant them after apply. A view reading only columns that stay as
they are is not touched. A dependent outside the target schema still blocks the
statement — it is not the desired state's to drop.

## A PostgreSQL programmable object the files do not declare is dropped

The target schema is the desired state's to describe, programmable objects included: a
view, function, procedure or trigger no file declares is planned as a `Drop` — as the
SQL Server provider's engine does for every object not in source. Adopting an existing
database therefore needs a file for every one of them to keep — `inspect` writes one for
each view, function, procedure and trigger, as the engine itself reconstructs it. Read the
first `diff` before the first `apply` all the same: every programmable object it lists as a
`Drop` is one no file declares.
Two kinds are left alone rather than guessed at: objects that belong to an extension
(they are the extension's, not the files'), and materialized views, which hold rows.
A routine file declares one signature — its name and argument types — so a live overload of that name
with other argument types is planned as a drop under its own signature (`f(x integer)`), which is
what changing a function's arguments leaves behind. The argument types are compared by the engine
(`to_regtype` on the target schema's search path, the same lookup the redefinition uses), so
`int` and `integer` are the same type. Where a type cannot be settled before apply — an argument
written as `table.column%TYPE`, or a type the same change creates — the comparison cannot tell
which overload the file means, and keeps every overload of that name; for a type the change
creates, the `diff` after that apply plans the old overload's drop. An old overload that something
other than a view in the target schema still uses (a CHECK constraint, a default, an index
expression, a trigger, …) is kept too and named in a warning (`SCHEMORPH018`): its drop would be
refused. A declared view whose file still calls the old signature is a desired state that does not
apply to an empty database either: the apply fails on that view and rolls back whole, leaving the
old overload and the view as they were — change the view's call, then apply. One file declares one
signature, so declaring two overloads of a name takes two files; each is then named by its argument
types in the plan and the history (`to_label(int4)`, `to_label(text)` — the parser's spelling of the
type, so `int` and `integer` are one), and a name declared by one file keeps its bare name. Two files
that turn out to declare one overload are refused (`SCHEMORPH004`) — by the parser when the types are
spelled alike, by `diff` when only the engine can tell (a type with and without its schema). An
overloaded name whose file writes an argument as `%TYPE` is refused too: the overloads cannot be told
apart before apply. Adding a second file for a name renames the first one's object, so that routine
is redefined once (the same `CREATE OR REPLACE`, which changes nothing).

## A PostgreSQL programmable object is always redefined once on adoption

Bringing Schemorph to a database that already has a matching view or function
always re-runs its `CREATE OR REPLACE` once, even when the live definition
already agrees with the file. SQL Server's provider can skip this: it reads
`sys.sql_modules`, which stores the deployed text verbatim, and matches it
against the file before deciding to redefine. PostgreSQL has no such
verbatim store — `pg_get_viewdef` and its siblings return the engine's
re-rendered canonical form, so a textual comparison would almost never match
even when the definitions genuinely agree, and a false match would be worse
than a redundant redefinition: it would silently adopt a definition that
actually differs. `CREATE OR REPLACE` is idempotent by construction, so the
one-time redefinition changes nothing beyond what the file already says; the
ledger records it and every apply after that is a real no-op, same as SQL
Server.

## SQL Server: a function a computed column, default or check calls is not changed in place

The engine refuses `ALTER FUNCTION` on a function that a computed column, a default
constraint or a check constraint calls (`Msg 3729`). `diff` plans a change to such a
function's body as a re-definition like any other, and `apply` stops at the
re-definition stage with `redefine_execution_failed`; the apply rolls back, so the
function and everything else stay as they were. Dropping and re-adding the dependents
around the change is not implemented: re-adding a check re-validates the table's rows,
and re-creating a computed column moves it in the column order, so it is a decision
with costs rather than a mechanical step.

To change such a function, take the three steps yourself: take the dependents out of
the desired state and apply, change the function and apply, declare the dependents
again and apply. A default or check constraint comes out alone - the column and its
values stay; a computed column holds no data but its removal is a column drop, so that
step needs the destructive switch. Creating the function together with the tables that
call it on an empty database works - the function is created first and is not re-run.

## A connection lost right at commit acknowledgement is not reproduced live

`FailureStage.Commit` covers the moment the provider's session has sent the
commit and the connection drops before the acknowledgement returns — the apply
cannot tell whether the database actually committed. This path is exercised at
the unit level, where a fake session throws from `CommitAsync`, but there is no
integration test that drops a real connection at that exact instant against a
live database: reproducing it deterministically needs fault injection (holding
a proxy connection open and severing it right after the commit statement is
sent), and a test built on that kind of timing is prone to flake in ways that
would cost more reliability than the coverage buys back. The stage is
documented, and the outcome it reports —
[failure-semantics.md](failure-semantics.md) — is what a caller should act on;
whether it is exercised live is a coverage gap, not a behavior gap.

## Two database engines, at equal capability range

SQL Server is complete. PostgreSQL now declares the **same capability range** —
tables, columns, constraints, indexes, the target schema, views, functions,
procedures, triggers, and versioned migrations ([ADR-0003](adr/0003-postgres-as-second-provider.md),
[ADR-0007](adr/0007-postgres-engine-selection.md)). What remains outside the
declaration — non-transactional DDL such as `CREATE INDEX CONCURRENTLY` written into
a desired state, which cannot join the one transaction the declarative stage owns (the
opt-in `--online` stage covers the two cases it can plan; see above) — is **refused with an
error naming what the provider does support**, never half-planned.

The refusal is the contract, not a bug: a plan that cannot see a difference must
not claim a sync. Ask the provider what it covers with `schemorph schema` — the
capability list is part of the machine-readable manifest.

Parity means identical contract and equal capability range — deliberately **not**
identical limitations. The expression-comparison defect above is SQL-Server-specific:
the PostgreSQL comparison normalizes both sides through the engine's own renderings,
so enum-style CHECK constraints converge there.

The destructive gate is **not** one of the places they differ. Removing a column the
desired state no longer declares is classified destructive on both, each provider
proving it from its own comparison rather than from the generated text — the same
criterion, twice, because whether rows survive is a fact about the change and not
about how a generator worded it. A column dropped and re-added under the same name
is excluded on both for the same reason: its values are the new definition's output,
so they are replaced rather than lost.

The rule underneath is worth stating, because it is what keeps parity meaningful
while the providers grow at different rates: a provider that **cannot** prove a
distinction reports nothing and keeps the coarser object-level classification. It
under-claims rather than guessing. So an engine gaining a signal narrows what gets
refused by making the refusal more accurate — never by asking you to trust a
judgment the tool could not make.
