# Schemorph

[![NuGet](https://img.shields.io/nuget/v/Schemorph?logo=nuget)](https://www.nuget.org/packages/Schemorph)
[![CI](https://github.com/iyulab/Schemorph/actions/workflows/ci.yml/badge.svg)](https://github.com/iyulab/Schemorph/actions/workflows/ci.yml)
[![Release](https://github.com/iyulab/Schemorph/actions/workflows/release.yml/badge.svg)](https://github.com/iyulab/Schemorph/releases)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](./LICENSE)

> Declarative, SQL-first schema management: plain SQL in, a reviewable plan out.

Schemorph is a CLI tool and library for managing database schemas as plain SQL files. You write the *desired state* of your database — tables, views, procedures — as ordinary `CREATE` statements. Schemorph computes what needs to change, shows you the plan, and applies exactly that plan.

No ORM. No Visual Studio. No proprietary DSL. Just SQL, a single command, and output that holds up equally in a code review and in a pipeline.

```bash
# Inspect a live database into SQL files
schemorph inspect --url "Server=...;Database=app" --out ./schema

# Preview what would change (never applies anything) — prints the plan and its fingerprint
schemorph diff --url "..." --desired ./schema

# Apply exactly the reviewed plan, or refuse if anything changed since the diff
schemorph apply --url "..." --desired ./schema --expect-plan <hash>

# Drift, ledger summary, pending migrations
schemorph status --url "..." --desired ./schema --migrations ./migrations

# Run as an MCP server (read-only tools + gated apply)
schemorph mcp
```

**Status: early (0.x), under active development.** Released on [NuGet](https://www.nuget.org/packages/Schemorph) and [GitHub releases](https://github.com/iyulab/Schemorph/releases). Two engines ship — SQL Server, and PostgreSQL up to a declared scope ([Database Support](#database-support)). Working today against SQL Server: the full loop (`inspect` / `diff` / `apply` / `status`) with destructive-change gating and semantic exit codes; programmable-object routing via `CREATE OR ALTER`; checksummed run-once migrations; a history ledger; brownfield adoption (existing databases and SSDT trees are consumed as-is — matching objects reconcile instead of re-applying); a versioned machine-readable [plan format](./docs/plan-format.md) with per-change SQL and explanations, an apply gate (`--expect-plan`) and [safety-lint warnings](./docs/errors.md); and an MCP server (`schemorph mcp`) with schema/plan resources. The documents in [`docs/`](./docs) define the project's anchors — [**`docs/` indexes them by question**](./docs/README.md) ("how do I undo an applied change?", "the apply failed at change 17 — now what?"), and [Design Principles](./docs/design-principles.md) says what is fixed and what is open.

---

## Why Schemorph

On SQL Server, one combination of properties does not exist today as free, offline, login-free tooling: a **declarative diff engine** that treats **procedures and functions as first-class**, plus a **versioned data-migration ledger**, plus **a plan you can review and then apply exactly**. Every existing tool gives you some of these; in the documentation we checked, none gives you all of them:

| On SQL Server | Declarative diff | Procedures / functions as first-class | Versioned data migrations | CLI-first, no login | Reviewable plan contract + gated apply | Official agent surface (MCP / skill) |
|---|---|---|---|---|---|---|
| SSDT / SqlPackage | ✅ | ✅ | ⚠️ pre/post-deployment scripts that run on every deploy | ✅ SqlPackage; SDK-style projects build with `dotnet build` (the original project format is Visual Studio-bound) | ⚠️ deploy script + XML deploy report | none found |
| EF Core Migrations | ❌ migration-based | ⚠️ raw SQL inside a migration | ✅ `__EFMigrationsHistory` | ✅ | ⚠️ `migrations script` / `migrations bundle` output | none found |
| Flyway | ⚠️ schema model and state-based deployments are in the paid editions | ⚠️ repeatable scripts | ✅ | — | ⚠️ dry-run script, paid editions | ⚠️ MCP server (Enterprise, preview) |
| Liquibase | ❌ changelog-driven (`diff` compares two databases) | ⚠️ procedure / function / trigger diff is in Liquibase Secure | ✅ `DATABASECHANGELOG` | — | ⚠️ `update-sql` / `status` | ✅ MCP server (AI Changelog Generator) |
| Atlas | ✅ SQL Server: Pro | ⚠️ SQL Server: Pro | ⚠️ versioned migration files; SQL Server: Pro | ❌ the SQL Server driver is Pro and needs a login for every command | ⚠️ `atlas schema plan` with from/to state fingerprints — Pro, login | ✅ agent skills (no MCP server found) |
| Bytebase | ❌ state-based mode covers PostgreSQL and MySQL, not SQL Server | ❌ | ✅ DDL + DML | ⚠️ a server product (self-hosted or cloud) | ⚠️ approval workflow (Enterprise) | ✅ MCP endpoint |
| sqldef | ✅ | ⚠️ views and triggers — no procedures or functions in `mssqldef` | ❌ none documented | ✅ | ⚠️ `--dry-run` | none found |
| **Schemorph** | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ MCP server + agent skill |

<sup>Competitive claims as of 2026-11-01, checked against each vendor's own documentation; "—" means we could not confirm the cell from that documentation, and "none found" means we searched the vendor's documentation and found none. Re-verified periodically as these tools evolve.</sup>

- Atlas's SQL Server driver is Pro-only and needs a login for every command, and its reviewable-plan feature (`atlas schema plan`) is Pro-only too; Bytebase's state-based mode does not cover SQL Server; Flyway's schema model and dry-run script are in the paid editions; sqldef's SQL Server variant cannot manage procedures or functions; SSDT's pre/post-deployment scripts run on every deploy, so a run-once data change needs a guard you write yourself.
- The last two columns are narrow, checkable bars, not slogans. The plan is a **versioned machine contract** ([plan-format.md](./docs/plan-format.md)) that also renders as a review document, and `apply` executes **only** a reviewed plan fingerprint or refuses. Printing a dry-run script is common; binding the apply to the *identity* of the reviewed plan is rare — in the documentation we read, Atlas does it (plan files with a from-state check), behind a login and a paid plan, on a SQL Server driver that is itself Pro-gated. Several of the others now ship an agent surface too; what Schemorph adds is that it is the same plan and the same gate on every surface (CLI, MCP, skill).

Schemorph is that combination: the **declarative diff model** (SSDT, Atlas, sqldef) and the **versioned migration ledger** (Flyway, Liquibase) in one coherent tool, where every change passes through a plan that a person can read and a program can parse — the same plan, not two renderings that can drift apart.

## Core Model

Schemorph treats different kinds of database objects with the strategy that actually fits them, instead of forcing everything through one mechanism:

```
schema/                      ← declarative: desired state, diffed automatically
  tables/
  views/
  procedures/                ← idempotent: CREATE OR ALTER, re-applied on change
  functions/
migrations/                  ← versioned: ordered, checksummed, run once
  V0001__seed_reference_data.sql
  V0002__backfill_legacy_codes.sql
pre/                         ← pre-stage: run once BEFORE the diff is planned (--pre)
  V0001__rename_assets_to_equipment.sql
```

- **Structural objects** (tables, indexes, constraints) are diffed: Schemorph compares your SQL files against the live database and generates the `CREATE` / `ALTER` / `DROP` plan.
- **Programmable objects** (procedures, functions, views, triggers) are re-applied idempotently via `CREATE OR ALTER`. Text-based diffing of procedure bodies is unreliable by nature; re-definition is not. This sidesteps an entire class of bugs that diff-only tools struggle with. A re-defined view is read once over the rows already there before it commits, so a definition the data breaks (an overflowing cast, a division by zero) fails the apply instead of every query after it.
- **Data changes** (seeds, backfills, one-off transformations) are versioned migrations tracked in a checksummed history ledger, Flyway-style. State diffing cannot express these; a ledger can.
- **Renames** cannot be expressed as desired state either — the files carry no identity across a name change. A pre-stage script (`--pre`) states it with the engine's own statement, runs once before the declarative stage, and the plan is computed as of after it — so a renamed table keeps its rows instead of becoming a drop beside an empty create. See [limitations.md](./docs/limitations.md).

See [Architecture](./docs/architecture.md) for the full model.

## The Review Loop

One change goes through the same four steps whether you type them or a pipeline runs them:

1. **Edit** the `.sql` files. `git diff` already tells the story.
2. **`schemorph diff`** — always a dry run, never touches the database. It prints what would change and the plan's fingerprint (`planHash`).
3. **`schemorph diff --format sql`** — the whole plan as *one* review document, in execution order, with the `planHash` in its header. This is the artifact to read, paste into a pull request, and sign off on.
4. **`schemorph apply --expect-plan <hash>`** — executes exactly that plan, or refuses with `plan_mismatch` if anything drifted since the review.

The DDL a person approves is the DDL that runs, and nothing else — that is the whole point of the fingerprint ([human approval gate](./docs/recipes/human-approval-gate.md)). Destructive operations — anything that loses data nothing can recompute, whether that is dropping an object that holds rows or altering a table to remove a column your files no longer declare — stay out of plans entirely unless you enable them, and are marked prominently when you do. Every apply is recorded in a history ledger inside the database: what ran, when, its checksum, its outcome.

There is a [ready-made GitHub Actions recipe](./docs/recipes/github-actions-plan-comment.md) that posts the review document as a comment on every schema pull request.

## Structured Output and Automation

The same commands speak a stable machine contract, so scripts, CI jobs, and AI coding agents drive the loop above without screen-scraping output meant for a terminal:

- **Versioned plan format** ([docs/plan-format.md](./docs/plan-format.md)) — plans as machine contracts, with `--format json` on every command; JSON is the default whenever stdout is redirected (pipelines get JSON, terminals get text)
- Exit codes distinguish "no changes", "changes pending", and "error", and failures carry a typed `{kind, code, message, hint}` envelope — see [Errors and exit codes](./docs/errors.md)
- `schemorph schema` prints a JSON manifest of the whole CLI surface (verbs, options, exit codes), so a caller discovers it without parsing help text
- Credentials come from the `SCHEMORPH_URL` environment variable (preferred over `--url`), and password material is redacted from every output channel — safe to pipe into logs and PR comments
- **`schemorph mcp`** runs the same operations as an MCP server over stdio — read-only tools (`schemorph_diff`, `schemorph_inspect`, `schemorph_status`) plus `schemorph_apply` gated behind a required plan fingerprint; the connection string stays in the server's environment, never in the conversation
- **Schema as context** — the MCP server also exposes *resources*: `schemorph://schema` (the live database as desired-state SQL, or one object via `schemorph://schema/{kind}/{name}`) and `schemorph://plan` (the current plan with its `planHash`, ready for the apply gate; set `SCHEMORPH_DESIRED_DIR` in the server environment), so hosts attach schema state directly instead of round-tripping tool calls
- **Agent Skill** — [`skills/schemorph/SKILL.md`](./skills/schemorph/SKILL.md) packages the procedural knowledge (the edit → diff → review → gated apply → converge loop, error-contract branching, migration immutability) in the [Agent Skills](https://agentskills.io) format; drop it into your agent's skills directory

Nothing here is a separate mode: the JSON, the review document, and the MCP tools are renderings of one plan, so an automated run and a human review never disagree about what will happen.

## Database Support

Schemorph is multi-target by design: one command set, one plan format, one ledger model and one set of safety rules across engines — only the dialect underneath changes ([provider boundary](./docs/architecture.md)). The boundary exists so further engines can follow.

- **SQL Server** — initial target. The diff engine builds on [DacFx](https://github.com/microsoft/DacFx) (Microsoft's schema comparison framework, the same engine behind SSDT), giving full-fidelity handling of T-SQL objects from day one. The first comparison against a database took 9 to 25 seconds longer than the next one when measured, however small the schema: SQL Server compiles one of DacFx's catalog queries anew for every database, and again after a restart. A CI job that creates a database per run pays it each time.
- **PostgreSQL** — released, at full capability parity with SQL Server's declared surface: tables, columns, constraints, indexes, the target schema, views, functions, procedures, triggers, and versioned migrations. Set `SCHEMORPH_PROVIDER=postgres` and Schemorph diffs and applies all of it; `inspect` writes all of it, a file per object (see [limitations.md](./docs/limitations.md) before adopting an existing database). The four programmable-object kinds are re-applied idempotently via `CREATE OR REPLACE`, PostgreSQL's own native idempotent form for all four (a view whose new column list `OR REPLACE` cannot accept is dropped and re-created instead — refused only when other objects depend on it; see [limitations.md](./docs/limitations.md)). The whole apply — declarative changes, redefines and migrations — runs in **one session** and lands entirely or not at all (`atomicity: "transactional"`; a failure in any stage rolls back everything the apply had done, and the error envelope says so — see [failure-semantics.md](./docs/failure-semantics.md)). SQL Server declares `atomicity: "partial"`: its declarative stage is one transaction, but redefines and migrations commit independently. Comparison is native `pg_catalog` with shadow normalization ([ADR-0007](./docs/adr/0007-postgres-engine-selection.md)); a database-owner role with `CREATE SCHEMA` suffices — no superuser, no `CREATEDB`, no extensions. What remains outside the declared capability list — non-transactional DDL such as `CREATE INDEX CONCURRENTLY` — is **refused with an explicit error** rather than half-planned ([ADR-0003](./docs/adr/0003-postgres-as-second-provider.md)). Parity means equal capability range, deliberately not equal limitations — see limitations.md for where the two engines' behavior genuinely differs.

**Which PostgreSQL schema is the target** comes from the connection string's `Search Path`, and defaults to `public` when it is absent. Everything the run touches lands there — the compared objects, the DDL, and the history ledger alike — so several schemas can live on one server and be managed independently, one connection string each:

```bash
schemorph diff --url "Host=...;Database=app;Search Path=tenant_a" --desired ./schema
schemorph diff --url "Host=...;Database=app;Search Path=tenant_b" --desired ./schema
```

`--desired` is the directory of desired-state `.sql` files; the database namespace is chosen by the connection string alone. (Earlier versions called this option `--schema`, which was read as the namespace more than once — it is `--desired` now, and `--schema` is refused with a pointer to the new name.)

## Installation

```bash
dotnet tool install -g Schemorph
```

A person at a terminal is told when a newer release exists: after `diff`, `inspect`, `apply` and `status`, one line on stderr
(`A new version of schemorph is available: 0.24.0 -> 0.25.0`, with `dotnet tool update -g schemorph`). The registry is asked
at most once a day, with a two-second limit, and the answer is cached under the user's local application data; a failure says
nothing. It is silent whenever stderr is redirected — scripts, CI, and agents reading the structured output, which find the
version in `schemorph version` and the manifest — and it never touches stdout or the exit code. Set `SCHEMORPH_NO_UPDATE_CHECK`
to any value to turn it off.

Standalone self-contained binaries (win-x64, linux-x64, osx-arm64) are attached to each
[GitHub release](https://github.com/iyulab/Schemorph/releases) — no .NET runtime required.

## Documentation

- [Design Principles](./docs/design-principles.md) — the project's anchors; read this first
- [Architecture](./docs/architecture.md) — the three-strategy model, ledger, provider boundary
- [The plan format](./docs/plan-format.md) — the machine-readable plan contract and its versioning
- [The desired-state format](./docs/desired-state-format.md) — the versioned `inspect`/`schemorph://schema` file-tree rendering contract, for consumers checking an ORM model against the deployed schema
- [Errors and exit codes](./docs/errors.md) — the typed error envelope callers branch on, and the safety-lint warning band
- [When an apply fails](./docs/failure-semantics.md) — what the database looks like after a partial apply, how to recover, and how to read the ledger
- [Limitations](./docs/limitations.md) — what does not converge or is out of scope, and what to do instead
- [Recipes](./docs/recipes/) — ready-made integrations: [plan-on-PR comment](./docs/recipes/github-actions-plan-comment.md), [human approval gate](./docs/recipes/human-approval-gate.md), [catching ORM/schema drift](./docs/recipes/orm-schema-drift-check.md)
- [Architecture Decision Records](./docs/adr/) — why the foundational choices were made
- [Changelog](./CHANGELOG.md) — what changed per release, and what is unreleased

## Contributing

See [CONTRIBUTING.md](./CONTRIBUTING.md). The project follows ADR-driven governance: significant design decisions are proposed and recorded as ADRs before implementation.

## License

MIT. The core tool is and will remain free and fully functional offline — no accounts, no feature gates, no telemetry required for any local operation.
