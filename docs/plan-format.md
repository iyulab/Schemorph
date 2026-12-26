# The plan format

The machine-readable plan is Schemorph's primary contract with everything that
consumes it — scripts, CI jobs, agents (design principle §3: the text rendering
derives from it, never the reverse). The
single source of truth in code is `PlanRenderer.ToJsonModel`
(`src/Schemorph.Core/Planning/PlanRenderer.cs`); keep this document and that
method in sync. Every surface that embeds a plan — `diff --format json` output,
the `plan` property of the `apply --format json` and `status --format json` envelopes
(and of the MCP tools that mirror them) — serializes this exact shape.

## Versioning

`formatVersion` follows Terraform's machine-readable-format convention, and is
independent of the product version:

- **Minor** increments (`1.1`, `1.2`, ...) are backward-compatible additions.
  Consumers MUST ignore object properties they do not recognize.
- **Major** increments are breaking changes to existing properties. These are
  rare and deliberate.

Current version: **`1.13`**.

| Version | Change |
|---|---|
| `1.13` | Adds `rowChecks` (additive) — the rows that break each CHECK and FOREIGN KEY the plan adds to a table that already exists, counted when the plan was computed. `null` unless the counting was asked for (`diff --check-rows`, MCP `checkRows`). **`planHash` is unchanged**: the counts describe the data, not what the apply executes |
| `1.12` | Adds `online[]` (additive) — the statements of the **online stage**, which an apply run with the online option executes **after** the transactional stages have committed, each on its own and outside any transaction: each has `objectName` and `sql`, in the order they run. Empty unless the plan was computed with the option. The statements also appear, last, in their object's `changes[].sql`; `online[]` is what marks them as not part of the atomic apply. **`planHash` binds them** (tagged `online`); a plan computed without the option hashes exactly as under 1.11, and a hash from a `diff` given the option only gates an apply given it too |
| `1.11` | Adds `pre[]` (additive) — the pre-stage scripts the apply would run **before** the declarative stage, by `fileName` and `checksum`, in run order. The plan's changes are computed as of after them where the provider can (PostgreSQL); where it cannot (SQL Server — the engine compares on a connection of its own), the plan is the pre-stage alone, with no changes and `SCHEMORPH014`, and the next `diff` plans the rest. **`planHash` binds them** (tagged by stage: the same file as a pre-stage script and as a migration hashes differently). A plan with none hashes exactly as under 1.10 |
| `1.10` | Adds `migrations[]` (additive) — the versioned migrations the apply would run after the declarative stage, by `fileName` and `checksum` (SHA-256 of the file text with LF line ends, the value the history ledger records). Present when `diff` or `apply` is given a migrations directory; empty otherwise and when none is pending. **`planHash` binds them**: a migration edited or added after review moves the hash, so `apply --expect-plan` refuses it (`plan_mismatch`) instead of running unreviewed SQL. A plan with no pending migrations hashes exactly as under 1.9, so a hash captured then still matches. An apply that runs migrations must be gated on a hash from a `diff` given the same directory |
| `1.9` | Adds `excluded[].statements` (additive). A provider that can separate a change's data-losing statements from the rest (PostgreSQL: a column the desired state no longer declares) now withholds only those when destructive changes are not enabled — the object then appears in `changes` (a `warning` action whose `sql` is what runs) **and** in `excluded`, and this field quotes the withheld statements. Null when the whole object is excluded, as before. `planHash` is computed as before; it moves only for a plan that now withholds part of a change instead of all of it, because that plan executes something different |
| `1.8` | Adds `changes[].statementCount` (additive). `changes.Count` is an object count, not a size — several statements against one object (e.g. three `CREATE INDEX` on the same table) fold into a single `alter` entry, so a consumer summing plan size from `changes.Count` alone always undercounts. `statementCount` says how many statements that entry's `sql` runs. Computed by the provider that attributed `sql` — mirrors its nullability exactly (present iff `sql` is). **`planHash` is unchanged** — it describes the same executed text `sql` already binds, not a different execution; a hash captured under ≤1.7 still matches |
| `1.0` | Initial stable shape: `changes[]` with per-change `actions` lists |
| `1.1` | Added `planHash` (additive) — the apply-gate fingerprint |
| `1.2` | `explanation` populated on every change; `sql` populated on `redefine` changes (the exact idempotent script) and on declarative changes whose slice of the update script is attributable (additive — both fields were reserved as `null` since 1.0) |
| `1.3` | Added `atomicity` (additive) — the apply guarantee the provider declares ([ADR-0004 addendum](adr/0004-failure-semantics-and-resume.md)). Excluded from `planHash`, so a hash reviewed under 1.2 still gates a 1.3 apply |
| `1.4` | `planHash` now binds the **executed script text** — the declarative update script the apply runs, plus each change's `sql` — in addition to the action shape. Bugfix: the action tuples are an object-level summary, so two plans that touch the same objects with the same operations but different DDL (a column added vs. only a constraint re-added) used to share a hash; the gate now tells them apart. No JSON field changed — the plan document is byte-identical to 1.3 — but the same plan hashes to a new value, so a hash captured under ≤1.3 no longer matches (it fails closed: the apply refuses rather than running unreviewed DDL). The update-script text itself is not embedded in the JSON; reviewers read it via the review script / `diff --format sql` |
| `1.5` | `changes[].sql` is populated on **every** provider's declarative changes (additive — the field was reserved as `null` since 1.0 and stayed null wherever a provider had no attribution). Two consequences worth stating: the safety lint that reads those slices (`SCHEMORPH101`, `SCHEMORPH102`) now has something to read on plans where it previously had nothing, so a plan can carry warnings it did not carry before; and **every** plan hashes to a new value — partly because `planHash` binds each change's `sql` (since 1.4) and the field went from `null` to text, and partly because the fingerprint's own parts are now delimited by characters its inputs cannot contain, where before two of the delimiters (a pipe, a newline) were characters SQL text can hold. A hash captured earlier fails closed — the apply refuses rather than running unreviewed DDL. No JSON field changed either way: `planHash` is opaque to consumers, who compare it and pass it back rather than recompute it |
| `1.6` | Adds `excluded[]` — objects the engine's update script contains statements for that the plan does not execute (Schemorph's own history ledger, and destructive changes gated out of the plan). Purely additive: the field is always present, empty when the plan runs everything its script contains, and **`planHash` is unchanged** — it is derived from the actions and script the hash already binds, and a plan's identity must not move because it started explaining itself better. A hash captured under 1.5 still matches. Consumers that treated a script statement as proof of execution should read this field: the review document now names the same objects above the script |
| `1.7` | Adds `messages[].objectName` (additive — the field was reserved as absent/`null` before). A plan-level warning about a specific change (`SCHEMORPH001`, `SCHEMORPH011`, `SCHEMORPH012`, `SCHEMORPH015`, `SCHEMORPH101`–`103`, `SCHEMORPH107`, `SCHEMORPH108`) already named that change in its prose; a consumer could not previously ask "which entry in `changes[]` does this message belong to" without parsing English. `objectName` matches a `changes[].objectName` for these, and is `null` on messages that are not about one object (an engine-level diagnostic, a desired-state file problem). **`planHash` is unchanged** — `messages` was never a hash input (§ Fields, `planHash`); a hash captured under ≤1.6 still matches |

## Shape

```json
{
  "formatVersion": "1.13",
  "planHash": "bd270dd7f6ba…(64 hex)",
  "atomicity": "partial",
  "hasChanges": true,
  "hasDestructiveChanges": false,
  "changes": [
    {
      "objectName": "dbo.Category",
      "objectType": "Table",
      "actions": ["alter"],
      "risk": "warning",
      "sql": "ALTER TABLE [dbo].[Category]\n    ADD [Slug] NVARCHAR (100) NULL;",
      "statementCount": 1,
      "explanation": "The live definition differs from the desired state; altered in place by the declarative publish."
    },
    {
      "objectName": "dbo.CategoryFullView",
      "objectType": "View",
      "actions": ["redefine"],
      "risk": "safe",
      "sql": "CREATE OR ALTER VIEW dbo.CategoryFullView AS …",
      "statementCount": 1,
      "explanation": "The file's checksum differs from the last applied definition; re-defined idempotently — see sql for the exact statement."
    }
  ],
  "messages": [
    { "severity": "Warning", "code": "SCHEMORPH005", "text": "Skipped ...", "objectName": null },
    { "severity": "Warning", "code": "SCHEMORPH102", "text": "dbo.Category: this change rebuilds the table ...", "objectName": "dbo.Category" }
  ],
  "excluded": [],
  "migrations": [],
  "pre": [],
  "online": [],
  "rowChecks": null
}
```

## Fields

| Field | Type | Meaning |
|---|---|---|
| `formatVersion` | string | Format version (see Versioning above) |
| `planHash` | string | SHA-256 fingerprint of exactly what would execute: each change's name, type, actions and risk in plan order, **plus the executed script** — the declarative update script and each change's `sql`, whatever its kind (since 1.4). Messages, `explanation` and `atomicity` are excluded (they describe a plan, they are not what it runs). Pass to `apply --expect-plan <hash>` (or MCP `schemorph_apply.expectedPlanHash`) to guarantee the apply runs the reviewed plan or refuses (`plan_mismatch`) |
| `atomicity` | string | What an apply of this plan guarantees on partial failure: `partial` (stages commit independently; a failure leaves earlier stages applied — SQL Server's mode) or `transactional` (the apply lands whole or not at all; only claimed where the tool owns the transaction boundary). See [failure-semantics.md](failure-semantics.md). Excluded from `planHash` |
| `hasChanges` | bool | `true` when `changes` is non-empty. Not the same as `diff`'s exit code 2, which also counts a pending migration or pre-stage script (§ Relationship to exit codes) |
| `hasDestructiveChanges` | bool | `true` when any change carries `risk: "destructive"`. It reports what the plan still holds, not what the diff found — so a plan whose destructive change was **gated out** reads `false`, because gating is what removed it from `changes`. A caller that stops on this field alone therefore does not stop on the one plan it most needs to read: the refusal. Gate on `messages[]` carrying `SCHEMORPH001`, or on a non-empty `excluded[]` (since 1.6); this field answers the narrower question of whether a destructive change is about to execute — which is why it pairs with `--allow-destructive`, not with review |
| `changes` | array | One entry per planned change, in plan order (redefines last — they execute after the declarative publish) |
| `changes[].objectName` | string | The object's name as the provider reports it: schema-qualified on SQL Server (`dbo.Orders`); on PostgreSQL, which works in one target schema, the name within it (`orders`) |
| `changes[].objectType` | string | Provider-raw object type (`Table`, `View`, `Procedure`, ...) |
| `changes[].actions` | string[] | What will be done, in order. Today always one verb; composite operations (e.g. a rebuild = `["drop", "create"]`) become expressible without a breaking change |
| `changes[].risk` | string | `safe` \| `warning` \| `destructive` (design principle §4: destructive = the change loses data that cannot be recomputed — a DROP of an object that holds data, or an ALTER that removes a column the desired state no longer declares) |
| `changes[].sql` | string? | The SQL this change will execute. On `redefine` changes: the exact idempotent script, verbatim. On declarative changes: this change's slice of the update script. How the slice is obtained is the provider's business and differs by engine — where the script comes from a generator it is attributed from that generator's own per-object markers (or, when the work is announced under a dependent object the generator names in its own right — a check, default, or foreign-key constraint — from the table the segment's `ALTER TABLE` statements target); where the provider synthesizes the script itself, each statement records the object it belongs to as it is emitted, so attribution is exact. `null` whenever attribution is not certain: an unreadable segment, statements spanning more than one object, or a target the comparison did not report. A missing slice is honest, a wrong one is not. What executes on the declarative path is always the whole publish, not these slices — but they are **bound by `planHash`** (since 1.4), so a slice that changes invalidates a reviewed hash |
| `changes[].statementCount` | int? | How many statements `sql` executes (since 1.8). Present exactly when `sql` is (`null` on the same unattributed cases). One `alter` entry can fold several statements against the same object — e.g. three `CREATE INDEX` on one table — so `changes.Count` alone always undercounts a plan's real size; sum this field instead. Excluded from `planHash`: it describes `sql`, it is not a different execution |
| `changes[].explanation` | string? | Deterministic rationale for the change: why it is planned and how it will be performed (e.g. checksum-difference reasoning on redefines, data-loss statement on destructive drops). Descriptive only: excluded from `planHash` |
| `messages` | array | Diagnostics attached to the plan (gated-out destructive changes, skipped non-model files, engine warnings) — see [errors.md § Provider messages](errors.md#provider-messages) |
| `messages[].objectName` | string? | The `changes[].objectName` this message is about, when it is about one (since 1.7). `null` on messages that are not about a single object — an engine-level diagnostic, or a desired-state file problem raised before a plan exists. Excluded from `planHash` (messages always are) |
| `excluded` | array | Objects the update script has statements for that this plan will **not** execute (since 1.6). Distinct from an apply's excluded changes: those are changes the plan held and the run left out, whereas these never became actions. Present and empty when there are none, so "nothing excluded" is distinguishable from "this version does not report it". Excluded from `planHash` |
| `migrations` | array | Pending versioned migrations the apply would run, in run order (since 1.10). Empty when no migrations directory was given or nothing is pending. **Bound by `planHash`** |
| `migrations[].fileName` | string | The migration's file name (`V####__description.sql`) |
| `migrations[].checksum` | string | SHA-256 of the file text (UTF-8, no byte order mark, CRLF read as LF, so a Windows and a Linux checkout agree) — what the history ledger records once it runs. The text itself is reviewed as a file in the repository; the checksum ties the apply to that file |
| `pre` | array | Pending pre-stage scripts the apply would run before the declarative stage, in run order (since 1.11). Same shape as `migrations[]`. Empty when no pre-stage directory was given or nothing is pending. **Bound by `planHash`** |
| `online` | array | The online stage's statements, in run order (since 1.12): statements an apply run with the online option executes after the transactional stages have committed, each on its own — a concurrent index build, the validation of a constraint the transactional script added `NOT VALID`. On SQL Server, whose engine has no other form, the check of the rows already in a table against a CHECK or FOREIGN KEY is listed here without the option; the other statements are there only when the plan was computed with it. **Not atomic**: if one fails, the earlier stages stay committed. **Bound by `planHash`** |
| `online[].objectName` | string | The object whose change the statement is part of (a `changes[].objectName`) |
| `online[].sql` | string | The statement, exactly as it runs. One entry can be a short transaction of its own (`BEGIN; … COMMIT;`, several statements): the one that makes a partitioned table's index and attaches the indexes built before it |
| `rowChecks` | array? | The rows that break the rules this plan adds (since 1.13). `null` when nobody asked for them to be counted; empty when someone did and the plan adds no CHECK or FOREIGN KEY to a table that already exists. One entry per rule the engine will check against rows already there — also one an earlier apply added and left unchecked. A constraint declared unchecked (`NOT VALID`, `WITH NOCHECK`) has none. The rows are those of that moment: after the pending `pre` scripts on PostgreSQL, before the `migrations`. Excluded from `planHash` |
| `rowChecks[].objectName` | string | The table (a `changes[].objectName`) |
| `rowChecks[].constraint` | string? | The constraint's name; `null` when the file does not name it (SQL Server) |
| `rowChecks[].kind` | string | `check` \| `foreignKey` |
| `rowChecks[].violations` | int? | How many rows break the rule. `null` when they could not be counted — not the same as `0` |
| `rowChecks[].sql` | string? | The query that counted them. Replace the `COUNT` with columns to see the rows |
| `rowChecks[].reason` | string? | Why they could not be counted: most often the rule reads a column this plan adds, which is not there yet. `null` when they were |
| `excluded[].objectName` | string | The object's name, as in `changes[].objectName` |
| `excluded[].reason` | string | Why it does not execute, in the reviewer's terms — what the tool does with the object, not which branch dropped it |
| `excluded[].statements` | string? | The withheld statements, when only part of the object's change is withheld (since 1.9). The object is then usually also in `changes`, so its name alone no longer says which of its statements do not run. A provider that keeps a dropped column out of the comparison (SQL Server) reports the drop here too: the update script is that of the comparison with the column kept, so the statement is in no other field, and the object is in `changes` only if something else in it changes. It can hold more than one statement: what only the kept column uses (its alias type, the sequence a default draws from, the function a computed column calls) cannot be dropped while the column stays, so their drops are reported with the column's. `null` when the whole object is excluded |

## Action verbs

| Verb | Meaning |
|---|---|
| `create` | Object will be created (declarative path) |
| `alter` | Object will be altered in place (declarative path) |
| `drop` | Object will be dropped (declarative path; data-holding drops are gated behind `--allow-destructive`) |
| `redefine` | Programmable object will be idempotently re-defined, in the provider's own native idempotent form (SQL Server: `CREATE OR ALTER`; PostgreSQL: `CREATE OR REPLACE` — see `sql` for the exact statement; ADR-0002 strategy 2) |

New verbs may appear in minor versions; consumers should treat an unknown verb as
"a change they cannot classify", not an error.

## Relationship to exit codes

`diff` exits `2` when an apply would run something — `hasChanges` is true, or
`migrations` or `pre` is not empty — `0` when it would run nothing, `1` on error (see
[errors.md](errors.md)). Agents can branch on the exit code without parsing, or
parse the plan for the detail.
