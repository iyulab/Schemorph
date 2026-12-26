# What happens when an apply fails

The question this answers: *the plan had 31 changes and something went wrong at the
17th — what does the database look like now, and what do I do?*

Short answer: **re-run it.** The longer answer is below, because "re-run it" is only
safe if you know why, and because the state you are left in depends on which stage
failed.

## An apply runs in three stages

They always run in this order, and each has its own failure behaviour. When `--pre` is
given and pre-stage scripts are pending, they run first (stage 0, below the table). When
`--online` is given on PostgreSQL, or a SQL Server plan has existing rows to check against a constraint, a
fourth stage runs after the three have committed ([below](#the-online-stage-runs-after-the-commit)).

| # | Stage | What it does | If it fails |
|---|---|---|---|
| 0 | **Pre-stage** (`--pre`) | Run-once scripts for what the desired state cannot express — a rename — before anything is planned | `pre_stage_execution_failed`, stage `pre`. Stops at the first failure: on SQL Server earlier scripts stay applied (like migrations); on PostgreSQL the session rolls everything back |
| 1 | **Declarative publish** | Every structural change — tables, columns, indexes, constraints — as one publish | **All of it rolls back.** No change from this stage survives |
| 2 | **Redefinitions** | Each programmable object (view, procedure, function, trigger) re-defined idempotently; a view is then read once over the rows already there, in the same transaction, so a definition those rows break fails here | Stops at the first failure. Objects before it stay re-defined; that one and the rest do not |
| 3 | **Migrations** | Versioned run-once data scripts, in order | Stops at the first failure. That script rolls back whole; earlier ones stay applied |

Stage 1 is atomic because the publish is wrapped in a transaction
([ADR-0004 §3](adr/0004-failure-semantics-and-resume.md)). So for a 31-change plan
where 8 are column alters and 23 are view redefinitions, "it failed at the 17th"
resolves to:

- **Failed during the 8 alters** → *none* of them applied. The schema is untouched.
- **Failed during the 23 redefinitions** → all 8 alters are committed, and the views
  up to the failing one are re-defined. The database is part-way, on purpose.

(This walkthrough is `partial`-specific — SQL Server, from here on. A PostgreSQL apply,
which declares `transactional`, does not have a "part-way, on purpose" outcome at all:
whichever stage fails rolls back everything the apply had done, including stages that
had already succeeded on their own terms, and only the ADR-0004 failure row survives.
The error envelope says so: its `committed` counts are all zero and the hint reads
"The session was rolled back — nothing was committed", naming what ran and was undone.
Only if that rollback itself fails to confirm does the envelope fall back to "it is not
known whether the database kept it" — the same wording as a commit-acknowledgement
failure below, for the same reason.)

**There is no rollback across stages.** Stage 2 failing does not undo stage 1. That
is deliberate: undoing a committed structural change is itself a destructive
operation, and the tool does not perform destructive operations you did not ask for.

**Which of these behaviours applies to the run in front of you is declared in the
plan itself**: the `atomicity` field ([plan format 1.3](plan-format.md)). Everything
on this page describes `atomicity: "partial"` — stages commit independently — and
that is what SQL Server declares. A provider that owns the whole transaction boundary
declares `transactional` instead: the apply lands whole or not at all, and "part-way,
on purpose" cannot happen. Read the field, not the engine name
([ADR-0004 addendum](adr/0004-failure-semantics-and-resume.md)). PostgreSQL is that
provider, from the release that ships the `IApplySession` pipeline-wide session
described in [ADR-0004's 2026-08-20 addendum](adr/0004-failure-semantics-and-resume.md#addendum-2026-08-20-postgresql-earns-transactional)
(see `CHANGELOG.md`) onward.

Stage 3's atomicity is per script, and the run-once record commits *in the same
transaction as the script itself*, so a crash can never leave a migration applied but
unrecorded — the case that would silently run it twice.

## Commit-acknowledgement failures

The three stages above cover every failure that happens *while* something is
running. There is one more, narrower than any of them: under
`atomicity: "transactional"` (PostgreSQL), stages 1–3 share a single session, and
that session's own commit can itself fail to confirm — most plausibly the
connection drops in the gap between the last statement succeeding and the commit
acknowledgement arriving.

This is not the same as a stage failing. Every stage already ran; the database
may well have the work durably, or the transaction may have rolled back at the
server end — from the client side these are indistinguishable. Reporting this as
`redefine_execution_failed` or `migration_execution_failed` would claim work
*didn't* happen when it may well have; reporting it as an ordinary `apply_failed`
would claim nothing happened at all, which is equally unjustified. So it gets its
own stage, `commit`, and its own code, `commit_failed`
([errors.md](errors.md#a-failed-apply-stage-and-committed)) — `committed` on this
one response means "ran", not "confirmed persisted".

**Recovery is the same re-run as everything else on this page** — every stage
converges whether or not the prior attempt actually landed:

- If the commit *did* land, the re-run's comparison sees the work already done
  and applies an empty (or smaller) plan.
- If it did *not* land, the re-run redoes it fresh.

Run `status` (or `diff`) first if you want to know which case you are in before
re-running — the point of convergence is that you do not have to.

## Recovery: re-run the same command

There is no `schemorph repair`, and that is not an omission. Every stage is written
so that running it again converges:

- The declarative publish re-compares against the live database. Changes that already
  applied are simply not in the new plan.
- Redefinitions are the provider's own idempotent re-definition (SQL Server:
  `CREATE OR ALTER`; PostgreSQL: `CREATE OR REPLACE`) against a checksum. Objects
  already matching their file are skipped; the one that failed is retried.
- Migrations are run-once by checksum. Applied ones are not re-run; the failed one is.

So the safe recovery is: **fix what caused the failure, then run the same `apply`
again.** If you use `--expect-plan`, re-run `diff` first — the plan legitimately
changed, because part of it is now applied.

What is *not* safe is hand-editing the database to "finish" the apply, or deleting
ledger rows to force a re-run. Both put the ledger and the database out of step, and
the ledger is what makes the run-once guarantee work.

## The failure itself tells you where it stopped

Reading the ledger is the audit path, not the first step. A failed `apply` reports
the stage it stopped in and how much of each stage had committed, so the common
question is answered without querying anything:

```json
{ "error": { "code": "migration_execution_failed", "stage": "migration",
             "committed": { "declarative": 8, "redefines": 23, "migrations": 0 } } }
```

In text mode the same counts appear in the hint. `stage` is absent on failures that
never reached the database (see the last section). The full contract is in
[errors.md](errors.md#a-failed-apply-stage-and-committed).

## Reading the ledger after a failure

The ledger is Schemorph's audit trail, and this is the part most likely to be
misread: **a row means something different depending on its kind.**

| Kind | When rows are written | So a row means |
|---|---|---|
| `declarative` | **In one batch, after the publish has committed** | The publish succeeded and this is the record of it |
| `redefine` | One at a time, in the same transaction as each object's script | This object is done; the ones without rows are not |
| `migration` | One at a time, in the same transaction as each script | This script is done; the ones without rows are not |

Only the last two are a progress log. `declarative` rows are written *after the fact*,
all together — so a plan with 8 declarative changes shows either 8 rows or 0, never 3.

This matters because the rows look alike: same table, same success flag, same
per-object shape. Reading `declarative` rows as a progress log leads to "it stopped
half-way through the alters", which cannot happen — stage 1 is all-or-nothing.

A failed publish records one row with `Succeeded = false` on the name `(publish)`,
best-effort. Redefine and migration failures likewise record a failure row for the
object or script that failed before the error propagates.

## Failures before anything runs

Not every failure leaves the database in a partial state — most do not touch it at all:

| Failure | Database |
|---|---|
| Desired-state files invalid or unparseable | Untouched — files are validated first |
| Programmable-object analysis fails (e.g. a dependency cycle) | Untouched |
| `--expect-plan` mismatch | Untouched — the gate runs before execution |
| The comparison could not read the target | Untouched — apply refuses ([errors.md](errors.md#an-incomplete-comparison-is-a-failure-not-a-partial-answer)) |

The first three leave no trace: the ledger table does not exist yet at that point, so on a
database Schemorph has not applied to there is no table and no failure row - the error is
the only record. (One exception on PostgreSQL: a target schema that does not exist is
created, empty, before the comparison, so a refused `--expect-plan` can leave it behind.)
A comparison that could not read the target is recorded like a failed publish, as one
`(publish)` row, when the login may write the ledger.

The ledger table is created once the comparison is done and the gate has passed. It is
excluded from comparison, so it never shows up in a plan.

## The online stage runs after the commit

To see beforehand which rows a new CHECK or FOREIGN KEY will stop on, run `diff --check-rows` (MCP: `checkRows`): it counts
the rows that break each rule, all rules at once, where an apply reports only the first. The counts are of the rows as they
are now. On SQL Server, and on PostgreSQL with `--online`, a migration in the same apply still runs before the check and can
correct them; otherwise correct them in an earlier apply or a pre-stage script.

`apply --online` (MCP: `online`; PostgreSQL only) moves the statements that cannot join the apply's
transaction out of it and runs them afterwards. Two kinds of work move, only for tables that already
exist:

- an index the plan builds or rebuilds is built `CREATE INDEX CONCURRENTLY` (a rebuilt one is dropped
  `DROP INDEX CONCURRENTLY` right before), so the table is not held under the strong lock the plain
  forms take. A partitioned table's index, for which the engine has no concurrent form, is built
  `CONCURRENTLY` on each partition first; one short transaction then makes the parent's index and attaches
  them. It reads no rows, but it waits for, and for that moment holds off, writers of the table - and readers
  too when it replaces an index;
- a CHECK or FOREIGN KEY the plan adds is added `NOT VALID` inside the transaction - enforced for new
  rows at once, a change that touches no existing row - and validated afterwards by `VALIDATE CONSTRAINT`,
  which scans under a weaker lock. A constraint left `NOT VALID` by an earlier run is validated the same way.

On **SQL Server** the stage takes no option and holds one kind of statement. The engine's publish adds a CHECK or
FOREIGN KEY `WITH NOCHECK` - it holds for new rows at once - and the rows already in the table are checked by
`ALTER TABLE … WITH CHECK CHECK CONSTRAINT …` after the publish has committed; there is no form of the publish
that does it inside. The statement is one per table and comes last, so a migration in the same apply can correct the rows
first. A row that breaks the rule fails this statement alone: the change stays, the constraint stays enabled and
unchecked (`is_not_trusted`), and every later plan lists the check until it passes. A declared constraint left unchecked
by anything else - a bulk load, a hand-written `NOCHECK` - is listed the same way. To leave the rows
alone, add the constraint `WITH NOCHECK` in the desired state; `inspect` writes the clause for a named constraint the
database has not checked. Constraints of a table the plan creates are checked with the publish: the table is empty.

On PostgreSQL everything else stays in the transaction: anything on a table the apply creates (it is empty), PRIMARY KEY,
UNIQUE and EXCLUDE constraints (they have no `NOT VALID` form), a unique index that a foreign key added by
the same plan points at (the key needs it to exist when it is added), and the drop of an index the desired
state no longer declares.

**The stage is not atomic, and says so.** Each statement runs on a connection of its own, outside any
transaction, and commits by itself (the transaction that attaches a partitioned table's indexes is one step). The plan lists them in `online[]` ([plan format 1.12](plan-format.md)),
after the transactional script, and the review document renders them as the last stage, marked "NOT atomic".
`planHash` covers them: a plan reviewed without `--online` does not open an apply given it, and the other way
round.

**If a statement fails**, stages 1-3 stay committed - the error says so (`Durability` is *committed*, never
*rolled back*) - and reports `online_execution_failed`, stage `online`, with how many online statements
completed. What the failure leaves is exactly what the next plan sees, which is why re-running the same
apply converges:

| A statement that failed | What it leaves | The next plan |
|---|---|---|
| `CREATE INDEX CONCURRENTLY` (duplicate data under a unique index, an interrupted build) | an **invalid** index of the declared definition | drops it and builds it again, concurrently |
| the same on one partition of a partitioned table | the indexes of the partitions before it, and the invalid one; the parent has no index yet, or still the old one | keeps the finished ones, builds that one again and goes on |
| `VALIDATE CONSTRAINT` (rows that violate it) | the constraint, `NOT VALID` | the validation alone |
| `WITH CHECK CHECK CONSTRAINT` (SQL Server, rows that violate it) | the constraint, enabled and not trusted | the check alone |
| `DROP INDEX CONCURRENTLY`, before a rebuild | no index | builds it |
| a table lock another session holds, with `--lock-timeout` | nothing of that statement | the statement again |
| `CREATE INDEX CONCURRENTLY` waiting for another session's open transaction that wrote to the table, with `--lock-timeout` | an **invalid** index: the build makes the index first, then waits | drops it and builds it again, concurrently |

Two things about this stage are different from the three above and worth knowing before using it:

- **An index that is rebuilt is missing between its drop and the end of its build** (not on a partitioned
  table, where the old one stays until the new one is complete), and stays missing if the
  build fails (the failed build leaves an invalid one, which the engine does not use). The stage trades the
  strong lock for that window; if the window matters, build the replacement under a new name first and drop the
  old one in a later apply.
- **There is no client-side time limit** on an online statement: building an index over a large table takes as
  long as it takes. What bounds waiting is `--lock-timeout`, which applies to each online statement alone (a
  statement that cannot get its lock fails with `55P03` and can be re-run) - it is not a limit on the build.

A run cancelled while the stage is under way (Ctrl+C, a dropped MCP call) leaves the statements already
committed as they are and writes no ledger rows for them; re-running the same apply plans what is left. A
migration in the same apply cannot depend on an index the online stage builds - the stage runs after migrations.

## Two applies at the same time

One apply works on a target at a time: a database on SQL Server, a schema on PostgreSQL. An apply takes a lock before it
reads the history and keeps it until its last stage is over, the online stage included. A second one - an overlapping
pipeline, several instances of an application that apply as they start - waits, then plans against what the first one left,
so a migration or a pre-stage script runs once. With `--expect-plan`, the second one fails with `plan_mismatch` if the
first one changed what there is to do.

It waits for as long as the first one runs, and the CLI says so on stderr in text mode. On PostgreSQL `--lock-timeout`
bounds this wait too: the second apply then fails with `apply_in_progress`, having applied nothing. The lock is an advisory
one (`sp_getapplock`, `pg_try_advisory_xact_lock`) on a connection of its own. It stops nothing but another apply, and it
ends with the process, so an apply that is killed leaves nothing to clean up. `diff` and `status` do not take it.

A version of Schemorph without this lock does not wait for one that has it. While both are in use on one database, do not
let their applies overlap.

## A lock another session holds

On PostgreSQL the apply is one transaction, so a statement that needs a lock another session
holds waits for it — and the whole apply waits behind that statement, for as long as the other
session keeps the lock. Nothing is applied while it waits, and nothing is wrong; it is only slow
in a way you may not want in a deploy.

`apply --lock-timeout <duration>` (MCP: `lockTimeout`; `500ms`, `30s`, `2m`) puts a bound on it.
A statement that waits longer fails with the engine's `55P03`, the apply rolls back and
**nothing is applied**, and the hint says so. Recovery is the same
re-run as everywhere on this page: find the session holding the lock (`pg_locks`,
`pg_stat_activity`), let it finish, run the same `apply` again.

The option is off by default, which leaves the server's own setting in force (PostgreSQL's is no
timeout). It bounds the statements of the apply's transaction; the ledger's set-up runs on
separate connections before that transaction opens and is not covered. The wait for [another apply](#two-applies-at-the-same-time) is. A provider whose apply
is not one transaction (SQL Server) refuses the option with `not_implemented`. With `--online`
the same bound applies to each statement of the [online stage](#the-online-stage-runs-after-the-commit),
which fails alone and leaves the rest committed.

## A statement that takes long

The statements an apply runs - migrations, pre-stage scripts, re-definitions, schema changes - have no client-side time
limit: a backfill or an index on a large table takes as long as it takes. `Command Timeout=<seconds>` in the connection
string sets one, for each statement. A statement that exceeds it fails like any other, and the message names the timeout; on
PostgreSQL it was the client that gave up, so the error envelope has no `engine`. The server's own limits, such as
PostgreSQL's `statement_timeout`, apply as they are set.

On SQL Server the comparison is outside this: DacFx reads the catalog with a limit of 60 seconds for each query, which
cannot be set. A server slow enough to exceed it fails the comparison with `Execution Timeout Expired`, before anything
is applied.

## See also

- [ADR-0004](adr/0004-failure-semantics-and-resume.md) — the decisions behind this, and why resume is convergent re-run rather than a repair command
- [ADR-0002](adr/0002-hybrid-object-strategy-model.md) — why the three stages exist and what routes to each
- [errors.md](errors.md) — error codes and the message vocabulary
