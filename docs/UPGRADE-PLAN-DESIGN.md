# The Upgrade Plan — design brief

2026-11-10 design talk, rounds 1–3. This is the agreement before any code. The per-package
engine (delta → plan → report → apply → push) is **unchanged**; everything here is the layer
that drives it at estate scale. Sanitized examples throughout (`UASamples.*` = internal,
coverlet/Newtonsoft/EFCore = public).

## The goal, one line

npm outdated + npm-overrides + npm update for .NET estates, **TFM-aware**: group repos by
target framework (the 8's, the 10's; framework *upgrades* are phase 2 — flags only), discover
per package how far it can go **on that TFM**, show the human, let them peg, then update.

## The two surfaces

1. **`ua <repo> update [-keep-dot-net]`** — the daily driver. Moves every live pin in one repo
   to its **allowedMax** (peg- and compatibility-bounded), whatever major distance: a repo at
   coverlet 6 with a peg allowing 8.x goes to 8.x; Newtonsoft 11 goes to 13. Already-current
   pins never downgrade; prerelease/floating/redacted sites stay unresolved-and-visible (N3,
   unchanged). `-update-dot-net` is a **reserved loud no-op in V0** (TFM-touching moves need
   compat-cache proof plus an explicit hand; defined now so the flag exists).
2. **`ua upgrade-plan`** — the estate view, per TFM group × package: pins observed /
   `potentialMax` / `allowedMax` / status / license-shift flags. The VS nuget dialog,
   blanket. Read-only — the only editable artifact in this whole design is the peg list.

## The artifacts

1. **Compatibility cache** — one JSON file per package, the work-proven format:
   `{ id, versionsInspected, totalVersionsAvailable, fetchedUtc, allVersionsSimple[],
   usedVersions { version: [consumers] }, usedByRepos[], versions[]: { version,
   supportsNetStandard, inUse, isLatestForMajor, targetFrameworks[], supportsNet8,
   supportsNet10, license? } }`. The `usedVersions`/`usedByRepos` back-references ride in the
   same file so depends-lookups never rescan. ~900 lazy-read files parsed into a dictionary
   is proven fast; JSON-first, a DB is a later optimization (WITS-shaped service if it ever
   grows one — ua reads files, always).
   **Probe** = download the .nupkg (it is a zip) and list `lib/**` — the folder names ARE the
   supported TFMs; dependency groups ride in the embedded .nuspec. One download per
   package-version; cache per major. Per-TFM booleans are derived projections of
   `targetFrameworks` + the netstandard rules (netstandard2.0 → every netcoreapp/net5+).
   **Ceiling derivation**: a repo on TFM `t` can take the max version whose TFMs are
   compatible with `t`. The live proof: an internal package shipping 15.0.x (net10.0 only)
   and 13.0.2 (net8.0) caps net8 repos at 13.0.2 while net10 repos take 15.0.4.
   **Probe selection rule (V1, from the work-proven tool)**: probe latest-per-major + every
   in-use version + event-driven versions (patch-day targets); `allVersionsSimple` lists the
   rest cheaply. Per-version records are also the defense against the silent-TFM-bump
   failure: a package that retargets net10 **without bumping its major** (14.0.4 net10-only
   while consumers stay net8) is invisible to net8 repos — the ceiling simply stays at the
   last compatible version, automatically. **V2 backlog: a content hash per cached version**
   (republish detection — when a version's bytes change underneath its number) **and the
   internal level-cascade checks** (packages are layered 1–5; the plan flags level
   misalignment — "level 3 pinned 15.0.2 while its dependency moved to 15.0.4" — and treats
   pegs on internal packages as a smell: the policy is trust the cascade, don't pin APIs to
   lower levels). **Patch day is the headline scenario for surface 2**: a .NET security
   release means the whole chain updates — on the order of a hundred-fifty PRs in two days,
   which is exactly `update --all-max` + the existing push machinery.
2. **`pegs.v0`** — master (org-shared) + estate override. Three bound shapes: **exact** ("pegged at
   13.0.3"), **maxExclusive** (`< 4.20` — Moq), **forceMax** (LiteBus), plus the **allowPrerelease**
   flag (2026-11-13, Joe's forgotten knob): the operator opts a package into prerelease eligibility —
   without it every ceiling is stable-only, which made prerelease-only feeds (System.CommandLine
   family) permanently compat-blocked. The flag OR-merges across master/estate (either operator
   turning it on is a deliberate act — the stated exception to tighten-only). Bare
   `{"packageName": "…", "allowPrerelease": true}` entries are legal. **No cross-package peer
   ranges** — not npm's angular-typescript style; pegs bind one package each. Human `notes` ride along.
3. **Onboarding review file** — when a package's TFM chain cannot be auto-determined
   (`discover-max` fails or a new major appears overnight), ua writes a candidate file (delta-
   style: human edits it or throws lines out, then applies). `--dont-ask-again` promotes the
   line to the **master** cache/peg list; removing the flag there re-asks. The human approves
   (not a PR — dependabot eats line feeds).
4. **Upgrade-plan report** — read-only; the review surface for surface 2. Carries a
   **license column** per major: a license shift between majors (Polly-class) flags the row;
   "paid now" is not auto-detected — a peg + note does that.

## The law (semantics)

- **Pin scope (V1)**: live pins only — `PackageReference Version` attributes and CPM
  `PackageVersion` entries that a live reference actually uses. **Dead CPM entries are out of
  scope** (the pin with no dll behind it — Microsoft's cleanup failure, maybe V2 hygiene).
- **Update target** = `allowedMax` per package = `min(potentialMax, pegs, compat(repo TFM))`.
  - external `potentialMax` = feed latest (already classified by drift).
  - internal `potentialMax` = what the source repo publishes (registry knows producers —
    "source versions"); its per-TFM max comes from the version's own targetFrameworks.
  - cross-major moves are in scope (explicitly — the net10-api-still-on-coverlet-6 case).
  - already-at-or-above-target sites are never downgraded; every edit site re-checks against
    the actual file and refuses as stale — the apply law, unchanged.
- **Compat gate**: a version whose TFMs don't admit the repo's TFM is invisible to that repo's
  update — the ceiling, not an error. The repo's TFM is **classified first** — see the
  consumer rule below: the same gate reads differently for a .NET Framework consumer.
- **License shift** between majors flags the package in every surface.
- **`-keep-dot-net`** is the V0 default behavior made explicit: package updates only, TFMs
  untouched. Framework-update FLAGS are phase 2.

## The consumer rule (.NET Framework consumers, 2026-12-18)

Where a repo's TFM comes from matters as much as what it says. **A consumer TFM is classified
before any package asset is compared with it** — the repo side's counterpart of the asset
normalization the probe has always done.

**Consumer spellings that are classified** (any evidence channel — a fact's own `tfm`, the
repo-frameworks file, a lockfile row):

| The consumer says | It is read as |
|---|---|
| `net472`, `net48`, `net45`… and the long spellings `.NETFramework,Version=v4.8`, `.NETFramework4.8` | .NET Framework 4.7.2 / 4.8 / 4.5 |
| `net8.0`, `net10.0-windows`… and `.NETCoreApp,Version=v8.0` | .NET 8 / .NET 10 (5 and later) |
| anything else: `netcoreapp3.1`, a `netstandard2.0` consumer, `uap10.0`, or a versionless `net10` (ambiguous) | **unknown** — no ceiling is ever guessed |

**What admits a consumer.** A version is a candidate when any one of its assets admits it:

| The consumer is | Admitted by |
|---|---|
| .NET Framework `X.Y.Z` | a framework asset **at or below** the consumer's version (`net45`, `net472`… — NuGet's nearest-below selection); `netstandard2.0` on **4.6.1 or later**; `any` |
| .NET 5+ `N` | a `net` asset with major ≤ `N` (the V1 table, unchanged); any `netstandard2.x`; `any` |

Everything else admits nothing. For a .NET Framework consumer that means **every .NET 5+
asset, `netstandard2.1`, and `netstandard1.x`**: netstandard2.1 never ran on .NET Framework,
and netstandard1.x is deliberately not modeled — it reads unsupported rather than guessed.

**Why this rule exists.** `net472` used to be read as the bare number 472, so a net8.0-only
package looked "at or below" a .NET Framework consumer: `ua update` planned the move and
`--apply` rewrote the pin — in the csproj **and in `packages.config`** — and the same false
row appeared in `--all-max` and in `ua upgrade-plan`. The same consumer never saw a
`net45`/`net472` asset either, so packages that *do* support it read compat-blocked.

**The outcome when support cannot be established** is the same in every surface (`ua update`,
`--all-max`, `ua upgrade-plan`): the status `compat-blocked`, `allowedMax: null`, and **no
edit**. The row's `note` says which kind of "no" it is:

- `unsupported on <tfm>: N probed version(s) and none carries an asset this framework can run
  (assets: …)` — a fact about the package: probed, readable evidence, and nothing admits.
- `… is not a consumer framework the compatibility table classifies … support is unknown …` —
  the consumer's own TFM is outside the table.
- `support for <tfm> is unknown: N probed version(s) carry an asset spelling this build cannot
  read … — delete the cache entry and run discover-max again` — the evidence itself is
  unreadable (a record carrying `net,Version=v…`), so it can never ground "unsupported".
- the onboarding sentence, `no probed version of this package admits <tfm> (onboarding or an
  empty peg-bounded set)` — no probed record carries TFM evidence yet, or a peg bound emptied a
  set that would otherwise have admitted.

**Asset spellings.** When the probe records a dependency group named in the comma spelling
(`.NETFramework,Version=v4.7.2`, `.NETCoreApp,Version=v8.0`), it now normalizes it to the short
form (`net472`, `net8.0`). Before, that spelling folded into `net,Version=v…` — a string that
has lost its kind and its dots. Such a record is unreadable on purpose (recovering it would
guess the kind), so it reads as the third note above until its cache entry is deleted and
re-probed.

**For anything that consumes these reports:**

1. `allowedMax` is null ⇒ there is nothing to apply. `compat-blocked`, `tfm-unknown` and
   `unknown-package` are the three null-`allowedMax` statuses; never synthesize a target for
   them, and read the `note` only to tell *why*.
2. A .NET Framework repo gets a non-null `allowedMax` only from probed, readable evidence: a
   framework asset at or below its version, `netstandard2.0` on 4.6.1 or later, or `any`.
3. **The repo-level verdict is the per-repo plan** — `ua update --repo`, or the repo's own
   report under `--all-max`. It takes the **minimum over all of the repo's TFMs**, so a
   `net472;net8.0` repo is held back by its net472 leg. `ua upgrade-plan` is grouped **per
   TFM** and a multi-target repo appears in each of its groups: its `[net8.0]` row answers for
   the net8.0 *target* only. A grouped row is never a repo-level verdict.
4. Plans are computed from the **evidence snapshot**. After an apply, re-ingest before the
   next sweep: a second apply against the old snapshot refuses every already-applied edit as
   stale evidence and moves no file.
5. Pegs bind on a .NET Framework consumer exactly as on a modern one: `maxExclusive` can only
   lower a ceiling, a pin above the ceiling is `pin-above-ceiling` (never downgraded), an
   unreachable `forceMax` floor is `floor-violation` — and none of them lifts the gate.

**Stated, not modeled:** .NET Core before 5; netstandard-targeting consumers; netstandard1.x
on .NET Framework; and asset selection itself — it is read from folder names, it does not run
NuGet's framework reducer. A package whose `lib/` mixes `any` with `net` folders records only
the `net` folders, so it reads unsupported for a .NET Framework consumer.

## Verbs (proposed)

- `ua discover-max [--dotnet N] [--package <id>]` — probe/cache/onboarding-file generator
  (bulk first hit once, then one probe per new major, forever a lookup).
- `ua <repo> update [-keep-dot-net]` — surface 1.
- `ua upgrade-plan [--dotnet N]` — surface 2's report.
- Campaign verbs (`delta`/`plan`/`report`/`apply`/`push`) — unchanged; the engine underneath
  both surfaces. Pegs and the compat cache feed the planner as inputs.

## V1 / later

- **Later**: package→package update chains ("what is the chain of updates needed" — report
  edges first, ordering later); dead-CPM cleanup; `-update-dot-net` real; cache served by a
  WITS-shaped service; framework upgrades (phase 2 — flags first).
- **Deliberately not modeled**: peer-range constraints between packages; policing packages
  that lie about their TFM — pegs are the guard for the repeat offenders, and when a liar
  breaks us, we peg.
