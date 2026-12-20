# upgrade-authority

**Evidence-based dependency-upgrade orchestration for .NET/NuGet estates — plan the upgrade, verify the edits, open the PRs. Humans merge.**

`upgrade-authority` (the `ua` CLI) answers the question existing tooling leaves open: *a new version of a package exists — who has to move, in what order, and what exactly changes?* It builds an impact plan from real repo scans (via [tracemap](https://github.com/joefeser/tracemap)), orders the work into waves that respect producer/consumer relationships, generates the exact file edits as verified patches, and opens pull requests for the waves that carry edits (one repo checkout per push run). It never merges, never guesses, and never claims a fact it cannot trace to evidence.

```
ua scan-estate            # ONE command: freshness-check repos → cached tracemap scans →
                           #   bootstrap sidecars → ingest → plan → report
   (or, step by step:)
   tracemap scan ×N repos
   → ua ownership init      # generate ownership.v0 from the scan set (scan-estate does this for
                           #   you on first run — the standalone command is for the piecewise path)
   → ua ingest              # scans → planner inputs (multi-repo, estate-scale via --scans-root)
   → ua plan                # impact plan: who's affected, in what order, with uncertainty visible
   → ua report              # human-readable markdown
   → ua apply               # evidence-verified edit sites → git-apply-compatible patches
   → ua push                # branch + gated commit per edit-bearing wave; optional PR (--pr) — a human merges
```

Two execution notes: **push acts per repo checkout** (a plan whose edits span multiple repos is
currently split by running ingest/push per repo — per-repo plan filtering is not yet a command),
and **only waves containing edits** produce branches/PRs (a producer-only "republish" wave is
plan-level information — the PR body carries it, but there is nothing to commit in that repo).

## Why it exists

Version-bump bots solve *one repo at a time*. Real estates are graphs: one repo produces packages that other repos consume, and a single library upgrade ripples through producers before consumers. Doing that by hand across many repos is spreadsheet-driven and error-prone; doing it with per-repo bots produces a flood of uncoordinated PRs with no ordering, no cross-repo view, and no proof the bump is even applicable.

`upgrade-authority` treats the estate as the unit of work:

- **Waves, not floods** — producers republish before consumers bump, prerequisites stated explicitly ("stated, not verified live"), gated waves carry their conditions into the PR body.
- **Evidence or silence** — every fact in a plan traces to an input you control: scan facts, lockfile rows, or a declared sidecar. Absence of evidence is `unknown`, never `safe`. Nothing is inferred from names or conventions.
- **Verified edits — no verified checkout, no edit** — a site is an edit only when a checkout bound to the repository and revision the evidence names establishes it; every site is then re-checked against the actual file (package id + attribute + old version, exactly once). The same rule holds for `ua apply`, `ua update`, `ua push` and the task packet: without a verified checkout the candidate sites are named as advisory with the reason, and drifted evidence refuses rather than overwrites (contract §26).
- **The site a project resolves a package through — read from the checkout, or refused by name** — the edit lands on the element that sets the version in effect, read in MSBuild's own evaluation order: never on an `Update` that a `VersionOverride` outranks, a declaration in whichever imported file sorts last, or a root pin a nested one overrides. What cannot be read that way — a conditional reference, a package declared or pinned twice, an element that names several packages, a removed or `Target`-scoped declaration, an unknown SDK, an import ua cannot follow, a reference the scan states is not a modification — is refused with the file, the line and the reason, and the repository's other sites are still edited (contract §27).
- **Offline by default** — zero NuGet packages, no telemetry, no network. The only network path is the explicit `--pr` flag.

## Quick start

```bash
git clone https://github.com/joefeser/upgrade-authority
cd upgrade-authority
dotnet build src/UpgradeAuthority        # ~5 s; no package restore beyond the SDK

# full self-check: 130+ cases incl. real committed scan data (offline)
dotnet run --project src/UpgradeAuthority -- selftest

# try it on the committed demo estate (real tracemap scans, sanitized)
dotnet run --project src/UpgradeAuthority -- ingest \
  --scans-root testdata-ingest/tracemap-rich/scans \
  --producer testdata-ingest/tracemap-rich/sidecars/producer-evidence.v0.json \
  --ownership testdata-ingest/tracemap-rich/sidecars/ownership.v0.json \
  --delta testdata-ingest/tracemap-rich/sidecars/delta.json \
  --out /tmp/demo
dotnet run --project src/UpgradeAuthority -- report /tmp/demo
```

Requires the .NET 10 SDK. Everything else is self-contained.

## From zero on your estate

There are two ways to drive ua, and the choice belongs up front:

- **One shot — `ua scan-estate`.** One command from a folder of repo checkouts to a plan: it
  fetches every origin to prove each repo is at its trunk tip before reusing anything, scans
  only what moved, bootstraps the sidecars you'd otherwise hand-create, and runs
  ingest → plan → report. That freshness guarantee is exactly what a **real estate run** wants —
  and the wrong cost for testing, because every invocation re-pays the fetch.
- **One command at a time.** `ingest` over scans you already have (seconds, offline, explicit
  sidecars) produces the `fixture` folder; then `plan`, `report`, `registry`, `graph`, `drift`,
  `audit`, and `export-campaign` each read only that fixture — instant, re-runnable, in any order.
  This is the loop for **testing and exploring**: set up once, iterate freely, re-ingest only when a
  sidecar changes, and never re-scan unless you run `scan-estate` again.

The walkthrough below is the one-shot path (it also *creates* the inputs the step-by-step path
consumes — the scans and the sidecars). Already have scans and want the cheap loop? Jump to
[Iterating without re-scanning](#iterating-without-re-scanning-the-cheap-test-loop).

The demo above runs on committed data. On your own repos, the entry point is `ua scan-estate` —
one command takes a folder of repo checkouts to a plan, and **bootstraps every sidecar you need**
on first run (nothing to create by hand):

```powershell
$ua = "run","--project","src/UpgradeAuthority","-c","Release","--"

# 0) prerequisite: the evidence provider — clone + build tracemap once
#      git clone https://github.com/joefeser/tracemap C:\tracemap
#      dotnet build -c Release          # run INSIDE the cloned tracemap repo

# 1) one command: freshness-check every repo → cached tracemap scans → bootstrap → plan → report
dotnet $ua scan-estate --repos-root C:\repos --out C:\ua-estate `
  --tracemap C:\tracemap\bin\Release\net10.0\tracemap.dll `
  --self my-team `
  --delta-package Example.Package --delta-old 1.0.0 --delta-new 2.0.0

# First run CREATES the estate working dir — this is the whole init state:
#   C:\ua-estate\scans\<repo>\              cached tracemap scans (re-runs rescan only movers)
#   C:\ua-estate\ownership.v0.json          BOOTSTRAPPED — every repo this run SCANNED set to my-team;
#                                           hand-edit the real teams (repos that skipped appear when they first scan)
#   C:\ua-estate\producer-evidence.v0.json  BOOTSTRAPPED — externalPackages lists the delta target; extend it
#   C:\ua-estate\delta.json                 BOOTSTRAPPED template — swap in your real delta when ready
#   C:\ua-estate\fixture\                   planner inputs (ingested evidence + copies of the sidecars)
#   C:\ua-estate\plan.json, report.md, scan-estate.v1.json

# 2) hand-edit the two bootstrapped sidecars (ownership teams; known external packages) and/or swap
#    in your real delta.json, then RE-RUN WITHOUT the --delta-* flags (they bootstrap the template
#    only; with a real delta in place, a --delta-package that differs from it is a typed error):
#    dotnet $ua scan-estate --repos-root C:\repos --out C:\ua-estate --tracemap ... --self my-team
#    Existing sidecars are sacred — re-runs never overwrite your edits; ownership only appends
#    repos it hasn't seen (assigned to my-team until you edit them).

# 3) the boundary and the extras (each is optional, each reads the fixture dir; each needs a
#    truth file YOU provide — ua never fetches):
dotnet $ua registry C:\ua-estate\fixture                 # internal / external / unknown boundary (no inputs needed; --out <file> writes registry.v1 to a file, stdout without it)
dotnet $ua graph C:\ua-estate\fixture --out C:\ua-estate\graph.json   # the dependency graph an impact tool reads: typed edges, coverage, unknowns (dependency-graph.v0)
dotnet $ua drift C:\ua-estate\fixture --feed feed-versions.v1.json     # YOU write/export this: the versions your feed serves
dotnet $ua audit C:\ua-estate\fixture --advisories advisory-versions.v1.json   # YOU write/export this: operator rows or an OSV/GHSA export
dotnet $ua export-campaign C:\ua-estate\fixture --out C:\ua-estate\campaign    # per-wave packets + campaign manifest
```

Useful `scan-estate` flags the short form omits: `--update-checkouts` (fetch + fast-forward to
trunk tip first — a behind checkout makes evidence stale twice over; dirty trees are rescued to a
`ua/rescue-*` branch, never dropped), `--worktree` (scan isolated worktrees, never touching your
checkout), `--never-ff-or-pull` (restore that untouched-checkout contract; incompatible with
`--update-checkouts`), `--always-worktree` (every scan runs on a frozen satellite
worktree even when the checkout is clean and at tip — snapshot atomicity: an editor or
agent touching the checkout mid-scan can never mix states into the facts; pulls still
happen, the flag only changes where the scan runs), `--index-deps-json --build`
(closure evidence from build-output `deps.json` — converts "unknown" repos into answers; `--build`
compiles each checkout, which restores from your configured NuGet feeds and **executes the repo's
build scripts with your privileges — only point it at repos you trust**), `--parallel <N>`
(parallel fetches). Repos must be clean and at their origin trunk tip, or they are visibly
skipped — that precondition is the point. One default softens it: a checkout **already on the
trunk branch and clean** scans in place — fast-forwarded first if it is merely behind (`merge
--ff-only`, never a merge commit, never a rebase), silently used as-is when already at tip.
Behind checkouts stop drifting and stop churning satellite worktrees every run; a satellite is
materialized only for repos the gates actually decline (dirty tree, feature branch, detached
HEAD, local commits ahead) — each with a one-line note why. Every pull is recorded in the run
manifest as `checkout fast-forwarded to <trunk> in place`. **The one exposed path, learned live
(2026-11-09): in-place mode without `--worktree` scans YOUR CHECKOUT AS-IS — a local branch ahead
of origin, working-tree edits, experiment changes, all of it. Evidence reads LOCAL HEAD, not
origin** (with `--allow-stale` a behind/dirty checkout is scanned rather than skipped, same rule).
If the checkout carries anything origin doesn't, the registry describes your workbench, not the
estate. `--worktree` (or `--always-worktree`) is the protection: the scan always runs on a
satellite frozen at the origin tip, and local state is invisible by construction. The end of every run reconciles coverage for you: the skip tally is followed by one
line per skipped repo carrying its **full receipt** (tracemap's dying words, redacted), and every
ownership-assigned repo that produced no evidence this run gets an `absent <repo>: <cause>` line —
`SKIPPED this run — <receipt> — re-run to recover` for a scanner failure, `NOT discovered this
run` for an entry whose repo no longer exists under the repos root (stale — prune by hand if
dead; the tool never removes assignments), plus out-of-scope/ignored shapes. A skipped repo and
an "assigned but absent" warning are the same event seen from two sides; the run summary now says
so in one place, so you never join the two lists by hand.

### Scoping a repos root you don't fully control

If the checkouts folder contains repos you don't want in the estate — work repos next to
experiments, or you've already curated a subset for this campaign — don't reorganize the folder.
This is **pre-work**: you know your subset up front, before the first run, so write it down first
and pass `--scope`. The friendly format is a plain text list — one repo folder name per line,
`#` comments and blank lines allowed:

```powershell
# C:\ua-estate\repos.txt — the estate you actually care about
billing-api
checkout-web
# experiments-repo   (left out on purpose)

dotnet $ua scan-estate --repos-root C:\repos --out C:\ua-estate --tracemap C:\tracemap\bin\Release\net10.0\tracemap.dll `
  --self my-team --scope C:\ua-estate\repos.txt
```

A list means *include exactly these*. Already have scans you trust and want the list generated
from them? `Get-ChildItem C:\ua-estate\scans -Directory | Select-Object -ExpandProperty Name | Set-Content C:\ua-estate\repos.txt`.
For *exclude-mode* (easier when the few you removed are simpler to name than the many you kept),
author the JSON form instead:

```json
{ "schemaVersion": "estate-scope.v0", "exclude": [ "repo-x", "repo-y" ] }
```

Either way the run normalizes what you wrote into canonical `scope.v0.json` inside the fixture,
so the evidence stays schema'd no matter which form you authored.

Names are repo **folder names** under `--repos-root`. Out-of-scope repos are never scanned, never
fetched, never added to ownership — they appear in the run manifest (`scan-estate.v1.json`) as
`out-of-scope`, named and counted, never silently dropped, and the scope is copied into the
fixture and echoed in the plan ("Scope: include-mode — 130 repos in scope by config", plus the
out-of-scope names when you used exclude-mode) — so the filter travels with the evidence instead
of living in your head. The two modes cannot be combined, and a list or `include: []` that names
nothing is rejected — a scope that names nothing is a mistake, not an empty estate.

### Iterating without re-scanning (the cheap test loop)

`scan-estate` re-verifies freshness on every run — it fetches every origin to prove each repo
is still at trunk tip before reusing anything. That is the right behavior for a *real* estate
run (stale evidence is wrong twice over), and the wrong cost for *testing* against scans you
already have. Don't pay it twice: the whole chain after scanning reads one folder — the fixture —
and re-runs in seconds, offline, as many times as you like:

```powershell
$ua = "run","--project","src/UpgradeAuthority","-c","Release","--"

# ONE-TIME: turn your existing scans into the fixture (seconds; no network):
#   copy your sidecars next to the scans folder (ownership.v0.json, producer-evidence.v0.json)
#   — a delta.json is OPTIONAL at this step (registry/drift/audit don't need one; see below)
dotnet $ua ingest --scans-root C:\ua-estate\scans `
  --producer C:\ua-estate\producer-evidence.v0.json `
  --ownership C:\ua-estate\ownership.v0.json `
  --out C:\ua-estate\fixture

# THEN iterate freely — every command below reads only the fixture (instant, re-runnable).
# plan/report PRINT to the console by default; --out writes the file:
dotnet $ua plan C:\ua-estate\fixture --out C:\ua-estate\plan.json
dotnet $ua report C:\ua-estate\fixture --out C:\ua-estate\report.md
dotnet $ua registry C:\ua-estate\fixture --out C:\ua-estate\registry.json   # or omit --out to print to stdout
dotnet $ua drift C:\ua-estate\fixture --feed feed-versions.v1.json --out C:\ua-estate\drift.json
dotnet $ua audit C:\ua-estate\fixture --advisories advisory-versions.v1.json --out C:\ua-estate\audit.json
dotnet $ua export-campaign C:\ua-estate\fixture --out C:\ua-estate\campaign
```

Changed a sidecar (edited ownership teams, declared more externals, swapped the delta)? Re-run
the one `ingest` — still seconds. Re-scan only ever happens when you run `scan-estate` again,
and then only for repos that actually moved. The fetch phase can be widened with `--parallel <N>`.

### Where the delta comes from (and when you need one)

The delta is the ONE package upgrade you're planning a campaign around — ua plans one at a time
(V0). You do **not** need one to see your estate: `registry`, `drift`, and `audit` never read it,
and `ingest` builds the fixture without one. You DO need one for `plan`, `report`, `apply`,
`push`, `export-packet`, and `export-campaign` — those refuse with a pointer here when it's
missing. Three ways to get a `delta.json`:

1. **Hand-write it** — it's six lines; `oldVersion`/`newVersion` are the upgrade's endpoints:

   ```json
   {
     "version": "package-delta.v1",
     "sourceRepo": "https://your-vcs/your-org/producer-repo.git",
     "sourceCommitSha": "the commit that introduced the new version (or 40 zeros)",
     "changes": [ {
       "id": "any-short-label",
       "packageName": "Your.Package",
       "ecosystem": "nuget",
       "changeType": "updated",
       "oldVersion": "1.0.0",
       "newVersion": "2.0.0"
     } ]
   }
   ```

2. **Let scan-estate bootstrap the template** — `--delta-package <id> --delta-old <v> --delta-new <v>`
   writes the file on first run (drop the flags on re-runs once your real delta is in place).
3. **Generate candidates from feed truth** — `ua drift <fixture> --feed feed-versions.v1.json
   --emit-deltas <dir>` writes one delta file per distinct behind-version it found; pick one and
   copy it in as `delta.json`.

## The upgrade-plan layer (pegs + the compatibility cache)

Beyond one-delta campaigns, ua carries the **upgrade-plan layer**: TFM-aware blanket updates.
Design: [docs/UPGRADE-PLAN-DESIGN.md](docs/UPGRADE-PLAN-DESIGN.md).

```powershell
# 1) the compatibility cache — probe .nupkg files (lib/** folder names ARE the supported TFMs),
#    then join the estate (usedVersions/usedByRepos/InUse fill from the fixture's live pins):
dotnet $ua discover-max --from-folder C:\nupkg-feed --out C:\ua-estate\compat-cache
dotnet $ua discover-max --join-fixture C:\ua-estate\fixture --out C:\ua-estate\compat-cache

# 2) the estate view — per TFM group × package: pins observed, potentialMax (feed),
#    allowedMax (compat ceiling under pegs), status, license-shift flags. Read-only.
dotnet $ua upgrade-plan C:\ua-estate\fixture --cache C:\ua-estate\compat-cache `
  --pegs pegs-master.v0.json --estate-pegs pegs-estate.v0.json --out C:\ua-estate\upgrade-plan.json

# 3) the daily driver — one repo, every live pin to its allowedMax (cross-major in scope,
#    never a downgrade). --repo takes the repo's FOLDER NAME (leaf form; full fixture keys are
#    matched too — ambiguous names are refused with the candidates). A plan derives edits only
#    from a VERIFIED checkout (contract §26): the repository its origin names, at the revision
#    the evidence was taken, nothing an edit is decided from changed since — otherwise edits are
#    empty and each package row names its candidate sites as advisory, with the reason. Which
#    element is the site is read from that checkout (contract §27); a site that cannot be read
#    is named as refused in the package row, with the file, the line and the reason.
#    --apply binds that checkout, derives the plan from it and writes it in one shot (every file
#    re-checked before the first write; stale/ambiguous refusals are the safety, never a guess);
#    there is no plan-file input. After a sweep has written, commit and rescan before the next:
dotnet $ua update C:\ua-estate\fixture --repo <repo> --cache C:\ua-estate\compat-cache `
  --pegs pegs-master.v0.json --repos-root C:\repos --out update-plan.json     # plan
dotnet $ua update C:\ua-estate\fixture --repo <repo> --cache C:\ua-estate\compat-cache `
  --pegs pegs-master.v0.json --repos-root C:\repos --apply                    # move the pins

# 3b) the batch driver — every repo in the fixture, one plan per repo
#     (<out-dir>/<repo>.update-plan.json), review and apply per repo AT YOUR CADENCE:
#     PER LAYER, PR MERGE, NEW VERSION — the feed is the barrier (a consumer moves only to a
#     version that is PUBLISHED), so sweeping an internal API's consumers waits for the
#     republish + merge. A plan written without a verified checkout is advisory (no edit; the
#     sweep says how many); --apply gives a receipt per repository it could not verify.
#     --all-max and --repo are mutually exclusive:
dotnet $ua update C:\ua-estate\fixture --all-max --cache C:\ua-estate\compat-cache `
  --pegs pegs-master.v0.json --repos-root C:\repos --out C:\ua-estate\sweep          # plans
dotnet $ua update C:\ua-estate\fixture --all-max --cache C:\ua-estate\compat-cache `
  --pegs pegs-master.v0.json --repos-root C:\repos --apply --out C:\ua-estate\sweep  # apply
```

**Pegs** (`pegs.v0`): three bound shapes plus one flag — `exact` ("pegged at this version"),
`maxExclusive` (hard ceiling, `< 4.20`), `forceMax` (a floor — "at least X"), and
`allowPrerelease` (opt a package into prerelease eligibility — the only way a prerelease-only
feed like System.CommandLine.Hosting ever resolves). Master (org-shared) + estate override; the
estate may **tighten** a master peg, never loosen one (the flag OR-merges — either operator
turning it on is a deliberate act). Pegs are the only editable artifact in this layer — reports
are read-only output. A passed-but-missing pegs file is **created as an empty valid document**
(the delta.json bootstrap precedent — the tool scaffolds, you fill).

Copy-paste starter (`pegs-master.v0.json` — the filename is yours; both `--pegs` and
`--estate-pegs` take explicit paths):

```json
{
  "schemaVersion": "pegs.v0",
  "pegs": [
    { "packageName": "Moq", "kind": "maxExclusive", "version": "4.20.0", "note": "no telemetry" },
    { "packageName": "LiteBus", "kind": "forceMax", "version": "9.0.0", "note": "must ride the latest" },
    { "packageName": "Mediator", "kind": "exact", "version": "8.1.0", "note": "went paid — pegged" },
    { "packageName": "System.CommandLine.Hosting", "allowPrerelease": true }
  ]
}
```

**Statuses** you will see: `would-update` / `current` / `pegged` flag / `compat-blocked`
(no version admits the repo's TFM — the row's `note` says whether the package is
**unsupported** on that framework, the framework is **unknown** to the table, or it is
onboarding) / `pin-above-ceiling` (the cache is stale — never downgraded, refresh the cache) /
`floor-violation` (a forceMax floor the TFM cannot reach) / `tfm-unknown` / `unknown-package`
(before the estate join).

`-keep-dot-net` is the only V0 behavior (package pins move, TFMs are never touched);
`--update-dot-net` is a reserved refusal.

**.NET Framework consumers** (`net472`, `net48`, …): the repo's TFM is classified before any
package asset is compared with it. Such a repo moves only to a version carrying a framework
asset at or below its own version (or `netstandard2.0` on 4.6.1+); a .NET 5+-only package is
`compat-blocked` with `allowedMax: null` and no edit — in the per-repo plan, in `--all-max`
and in `upgrade-plan`, csproj and `packages.config` alike. Where support cannot be
established, `compat-blocked` says which kind of "no" it is (unsupported / unknown /
onboarding) and nothing is ever applied. A multi-target repo is held back by its weakest TFM:
the repo-level verdict is the per-repo plan, never one `upgrade-plan` group row. The full rule
for consumers of these reports:
[docs/UPGRADE-PLAN-DESIGN.md — The consumer rule](docs/UPGRADE-PLAN-DESIGN.md).

## The commands

| Command | What it does |
|---|---|
| `ua scan-estate` | One command from a folder of repo checkouts to a report: freshness precondition (every scanned repo at its origin trunk tip, or visibly skipped), SHA-cached tracemap scans (the scans folder IS the cache — re-runs rescan only movers), sidecar bootstrap, then ingest → plan → report. `--scope <file>` declares repos out of scope (visible in the report, never silently dropped); `--exclude <glob>` passes tracemap folder exclusions through. |
| `ua ingest` | Converts tracemap scan output (facts.ndjson + scan-manifest.json) into planner inputs. Multi-repo; `--scans-root <dir>` ingests a whole scans tree in one command; `--scope <file>` filters discovery with a visible scope statement in the plan. Every fact row carries its `eligibility`: `declared`, `corroborated` (a project row beside a resolved direct dependency of the same package), `derived` (a central pin) or `unqualified` — edit-site metadata only, because the current project-file extractor does not say whether a `PackageReference` is an `Include` or an `Update`. An unqualified row never establishes consumption; the repository's coverage says so (graph contract §21). |
| `ua ownership init/update` | Generates and maintains the ownership file (which team owns each repo) from the scan set — the last hand-maintained input. `scan-estate` bootstraps and maintains it for you on first run; the standalone command exists for the piecewise path. |
| `ua drift` | Outdated discovery: compares the estate's installed versions (lockfile rows + exact pins) against feed truth — a `feed-versions.v1` file or a flat folder feed of `*.nupkg` names — and emits a canonical `drift.v1` report (behind / current / ahead / unclassified / unknown-feed) plus single-change delta candidates (`--emit-deltas`). Never fetches live ("stated, not verified live"); classification shares apply's comparer, so drift can never disagree with the upgrade-only policy. |
| `ua registry` | The producer registry: assembles every package the estate produces (with provenance — `project-declared` from scan `PackageProduced` facts, `operator-declared` from the sidecar override layer, `ci-defined` from CI-workflow pack definitions) and cross-references everything the estate consumes against it — canonical `registry.v1` output: `internalPackages` / `externalPackages` / `unknownPackages` (consumed but neither produced nor declared — the honest residue, never defaulted) plus `anomalies.producedAndDeclaredExternal` (both at once — surfaced, never silently resolved). No feed lookups: "not-in-registry = not-ours" is stated, not verified live. Supports `--out <file>` / `-o` to write the canonical `registry.v1` JSON to a file instead of stdout. |
| `ua graph` | The dependency graph: the evidence the planner, registry and drift already read, exported as typed records for an impact tool — `dependencies` (one edge per piece of evidence: `declared`, `proven-direct`, `proven-transitive`, `proven-unclassified`, `unproven`, `pack-dependency` — unknown directness is not direct, an unprovable closure row proves nothing), `buildMembership` (repository / project-reference / central-package-management / solution — unknown where nothing is evidenced), `publication` (operator-declared status plus shared-workflow coordination) and `unknowns`, in separate arrays so one can never be read as another. Read-only: never plans, never mutates; a repo's negative conclusion requires complete closure coverage, anything less is an `unknown`. Two identities per document: `semanticDigest` names the evidence in deterministic semantic order, `digest` + the snapshot block name the raw input bytes. Unknown is a valid answer everywhere — no package is ever inferred independent, coordinated, or unaffected. Contract: [docs/contracts/ua-dependency-graph-v0.md](docs/contracts/ua-dependency-graph-v0.md). `--out <file>` / `-o` writes the canonical `dependency-graph.v0` JSON to a file instead of stdout. |
`ua plan` | The impact plan: three-state repo classification (affected / not-affected / unknown), waves with statuses and prerequisites, findings (evidenced version disagreements inside a repo). Byte-deterministic; `--out <file>` writes canonical bytes directly (PowerShell 5.1-safe). |
| `ua report` | Markdown rendering of the plan — waves, gates, evidence, gaps, findings, scan-health notes. `--out <file>` writes canonical bytes directly. |
| `ua apply` | Derives edit sites from evidence (direct pins, CPM central pins, `VersionOverride`, packages.config), applies the upgrade-only policy (never downgrades), verifies each site against a checkout (bound first, contract §24: the repository its origin names, at the evidence's revision, nothing an edit is decided from changed since — otherwise exit 6 and no edit), emits per-wave unified diffs. Without `--repo` nothing is an edit: each unit names its candidate sites as advisory, with the reason (contract §26). Which element is a project's site is read from the checkout in MSBuild's evaluation order, or refused by name (contract §27). |
| `ua push` | Executes verified patches for one repo checkout per run (edit-bearing waves): the edits are derived from the `--base` commit, bound to the repository its origin names at the evidence's revision (contract §26 — a base at another revision refuses before any branch exists; a dry-run derives exactly what execution commits), then branch per wave, gated commit messages, worktree-based (your checkout never switches branches), rollback on failure, optional PR via GitHub (`--pr`; github.com or `--github-api` for GitHub Enterprise). **Never merges.** |
| `ua audit` | Advisory worst-status report: joins an operator-provided `advisory-versions.v1` truth file (operator-provided rows, or OSV/GHSA exports) against the estate's installed versions — per (repo, version) classification with worst-status arithmetic (`affected` > `unclassified` > `not-affected`), per-advisory reasons preserved, export gaps rendered `unclassified` with a manual-review note, never fabricated clean. |
| `ua export-packet` | Emits one wave as a self-describing [HACP](docs/contracts/hacp/README.md) task packet (digest-bound, RFC 8785 canonical) — the seam an external executor/reviewer consumes; ua's own execution of the same wave (`apply`/`push`) remains the reference path. A packet names no checkout, so nothing in it is an edit: the wave's candidate sites ride `expectedEvidence` as advisory lines (contract §26). |
| `ua export-campaign` | The whole plan as a `campaign-manifest.v1` — every wave's packet id + digest, input/plan content hashes over raw bytes, the complete-estate campaign id — the handoff artifact for coordinating outside ua (review tooling, queues, a human process). |
| `ua selftest` | The full offline deterministic self-check (271 cases, byte-exact on Windows/macOS/Linux). The fixture validator is a separate companion command: `node tools/validate-fixtures.mjs` (43 fixtures — it also re-derives every dependency-graph golden's key order and both digests, and checks the graph contract's worked example). |

## Honesty model (the short version)

- Classification is three-state; `not-affected` requires *positive* evidence (complete coverage + the repo's own lockfile closure), never absence of a match.
- Package-relevant scan problems (unreadable lockfiles, unsupported manifests, unevidenced constraints) are **gaps**; compile/build health (broken C# files, SDK issues) is visible in **Scan notes** but never blocks — a diagnostic about code you're not touching shouldn't strand a repo as "unknown" forever.
- Version disagreements *within* a repo are **findings** ("Worker resolves Newtonsoft.Json to 12.0.3 [delta from-version] while Api resolves to 13.0.1"); disagreements *across* repos are what waves encode.
- Producer evidence from scans is declaration-only ("this project builds a package") — publication status is never invented.
- A reference site is consumer evidence only when something establishes membership. The scanner's project-file extractor does not say whether a `PackageReference` is an `Include` or an `Update`, so a project row with no resolved direct dependency beside it is an **unqualified declaration**: reported in coverage, in the plan's uncertainty, and as a graph unknown — never a consumer, never an edit.

See [docs/FEATURES.md](docs/FEATURES.md) for the full tour and [docs/COMPARISONS.md](docs/COMPARISONS.md) for how this differs from Dependabot, Renovate, Sourcegraph Batch Changes, and Maestro/Darc.

## Documentation

- [Features](docs/FEATURES.md) — the complete capability tour, organized by the pipeline
- [Comparisons](docs/COMPARISONS.md) — us vs the existing tooling landscape
- [Specs](docs/specs/) — every behavior is specified and reviewed before implementation (`SPEC-000`…`SPEC-025`)
- [Fixture corpus](fixtures/MANIFEST.md) — 43 golden fixtures, byte-exact, including data from real scans
- [Review history](docs/reviews/) — every review round, every finding, every disposition

## Status

V0 feature-complete: the full chain above is implemented, specified, and pinned by a 242-case deterministic selftest that runs byte-exact on Windows, macOS, and Linux (checkout line endings are pinned by `.gitattributes`; a selftest guard fails loudly on a CRLF checkout). The fixture corpus includes real tracemap scan output for multi-project estates — central package management, version overrides, multi-TFM lockfiles, legacy `packages.config`, CI-workflow producer definitions, and producer/consumer graphs.

Posture: ua is the deterministic **engine** with published contracts (plan/report/registry/drift/audit, the dependency graph, HACP task packets, campaign manifests) — coordination, queues, and multi-user operation live outside it (the integration contract for a review/coordination product is at [docs/contracts/ua-wits-integration.md](docs/contracts/ua-wits-integration.md)). Sketches not built: the decision-return contract (consumed receipts authorizing execution), typed gates beyond wave conditions.

## License

[Apache-2.0](LICENSE). Contributions are accepted under the same license (a `CONTRIBUTING`/CLA arrangement may be added later; until then, opening a PR implies licensing it Apache-2.0).

## Credits

Built by Joe Feser with a coordinated multi-agent review pipeline (specs are fought over before code exists; every PR goes through adversarial review rounds before merge). Evidence provider: [tracemap](https://github.com/joefeser/tracemap).
