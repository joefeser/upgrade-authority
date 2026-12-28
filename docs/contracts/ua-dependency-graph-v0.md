# ua dependency graph v0 — the contract for deferral-impact consumers

**Status:** IMPLEMENTED and PINNED 2026-12-18. Proposed at `e1b55df`; amended after Modernization Kit
coordinator review (two independent reviews; direction supported; the worked example passed independent
Ajv Draft 2020-12 validation); implemented against the amended text; corrected after Modernization Kit
consumer review #35 (§20 — three corrections before a consumer relies on coverage, two safeguards,
and a planner follow-up that is tracked there and not fixed here). §19 records what implementation
added or sharpened beyond the amendment, and names the points the reviewers should confirm (§19.2) —
none of them relaxes a correction. §21 is a later correction of a different kind: a reference site
is consumer evidence only when something establishes membership (the TraceMap #1026 handoff), and
that rule reaches the planner, `drift.v1`, `audit.v1` and `apply` as well as this document — §21
names each place. §23 is provisional: the consumer side of TraceMap draft PR #1036 (#1026
and #1033), keyed to a draft head and to be requalified against the merged contract. §24–§27 are
later still, each dated and none yet reviewed by the two-review quorum: the checkout bound before it
is read, evidence intake qualified by its own revision, one rule for every consumer of edit
derivation, and which site a project resolves a package through. The graph
work in §1–§20 changes none of the planner, `plan.v1`, `registry.v1`, `drift.v1`, the HACP task
packet, the campaign manifest, tracemap, or execution authority;
"Proposal accepted" is not "execution authorized" (`ua-wits-integration.md`).
**Emits:** upgrade-authority (`ua graph`). **Consumes:** Modernization Kit.
**Schema:** [`docs/schemas/dependency-graph.schema.v0.json`](../schemas/dependency-graph.schema.v0.json).
**Worked example:** [`docs/contracts/examples/dependency-graph.v0.example.json`](examples/dependency-graph.v0.example.json)
— held to the golden standard by the fixture validator: closed key set, schema key order, and both
digests verified from its own text by a second JCS implementation.

## 1. What it answers

Today ua derives producer→consumer edges in memory and never writes them out: `plan.v1` carries
prose reasons, template prerequisites and wave order, so a consumer that needs deferral impact has
to parse strings or infer from waves — and the planner's scheduling unit is always the whole
repository (`basis: assumed-same-repo`), so one package cannot be deferred on its own.

`ua graph` writes the evidence the planner, registry and drift already read, as typed records.
Three questions are answered in three separate arrays, so one can never be read as another:

| Question | Array | Kind of fact |
|---|---|---|
| Who consumes what, and how is that evidenced? | `dependencies` | directional |
| What builds together? | `buildMembership` | build-boundary evidence |
| What publishes together — and is it published? | `publication` | release evidence |

**Unknown is an answer.** Where evidence is missing the document says so (`membership: "unknown"`,
`coordination: []`, `packDependencyEvidence.status: "unknown"`, an `unknowns` row). It never fills
the gap with an inference, and absence of an edge is never evidence of independence.

## 2. The command

```
ua graph <fixture-dir> [--out <file> | -o <file>]
```

- Read-only over the fixture. No network. Never reads repositories. Prints to stdout without
  `--out` (the registry/drift convention); `--sanitized` applies to console output only.
- Exit 0 for any successfully loaded input — unknowns are content, not failures. Exit 1 for usage,
  3 for load errors.
- Byte-deterministic, no clock bytes. The semantic arrays are in a deterministic semantic order;
  the snapshot block is raw input identity (§9).

## 3. The document

```json
{
  "schemaVersion": "dependency-graph.v0",
  "digest": {
    "algorithm": "sha256",
    "canonicalization": "json-rfc8785-jcs",
    "digestDomain": "io.ua.dependency-graph.v0",
    "value": "<64 hex>"
  },
  "semanticDigest": {
    "algorithm": "sha256",
    "canonicalization": "json-rfc8785-jcs",
    "digestDomain": "io.ua.dependency-graph.v0/semantic",
    "value": "<64 hex>"
  },
  "generator": "1.0.0",
  "snapshot": {
    "repos": ["api", "core"],
    "inputSha256": { "producer-evidence.v0.json": "<64 hex>" },
    "otherInputs": ["feed-versions.v1.json"]
  },
  "scope": { "mode": "exclude", "outOfScope": ["retired-service"] },
  "repos": [],
  "packages": [],
  "dependencies": [],
  "buildMembership": [],
  "publication": [],
  "releaseUnits": [],
  "unknowns": []
}
```

`scope` and `snapshot.otherInputs` are omitted when empty. Every other key is always present
(an empty array is a statement: nothing was evidenced). Canonical text: 2-space indent, LF,
trailing newline, fixed key order as listed in the schema, optional members omitted when absent —
the house canonical form, the same family as `plan.v1` and `registry.v1`.

`repos[]` has one entry per repo the engine knows: its ownership, whether it is archived, the union
of its projects' frameworks, its projects with their own frameworks, its solution inventory, and
`coverage` — scan status, every closure source, and per-project closure coverage (§4). Coverage is
what separates "no edge because none exists" from "no edge because nothing looked".
`coverage.scan` reads **every** scan-coverage record of the repository, under whatever spelling or
declared mirror it arrived: the least favorable status with every gap any record named — `complete`
only when every record says `complete`. Records that disagree are neither an error nor resolved by
their order: the repository reads `gaps`, keeps the gap, and its `scan-coverage` unknown says that
the records disagree. When the
structure channel is absent, `repos[].tfms` falls back to the repo-frameworks channel
(`repo-frameworks.v0.json`); with neither it is `[]`.

## 4. Dependencies — directional

One edge per piece of evidence. Edges are never merged.

| `relation` | from → to | Means | `evidence.kind` | Carries |
|---|---|---|---|---|
| `declared` | repo (and project, when named) → package | a reference site **that establishes membership** (§21): what the source says. No resolution | `package-reference`, `central-pin`, `version-override`, `packages.config` | `declaredConstraint`, `constraintSource`, path, line, commit |
| `proven-direct` | repo → package | a **provable** closure row for a **direct** dependency | `lockfile`, `deps.json` | `version`, `dependencyRelation`, `dependencyNames`, `tfm` |
| `proven-transitive` | repo → package | a **provable** closure row reached through another package | `lockfile`, `deps.json` | `version`, `dependencyRelation`, `via`, `dependencyNames`, `tfm` |
| `proven-unclassified` | repo → package | a **provable** closure row whose directness the closure did not state | `lockfile`, `deps.json` | `version`, `dependencyRelation`, `dependencyNames`, `tfm` |
| `unproven` | repo → package | a closure observation that proves nothing, whatever relation it states | `lockfile`, `deps.json` | `version`, `dependencyRelation`, `via`, `dependencyNames`, `tfm` |
| `pack-dependency` | produced package → package | a produced package's static dependency, read from a project reference between the two producing projects | `project-reference` | target project and lines, `includeHash`, `extractorVersion` |

- **Declared, proven-direct, proven-unclassified and unproven are distinct facts, and unknown
  directness is not direct.** A repo that pins X and has a proven direct row for X carries two
  edges. A repo whose closure holds X without saying how is `proven-unclassified`: exposed, not
  thereby direct. A transitive-only consumer carries one `proven-transitive` edge and no `declared`
  edge — exposed with no edit site.
- **A reference site the scan could not qualify is not a `declared` edge.** A project-file row
  whose operation the scanner does not state may be the modification of a reference the repository
  never makes. Such a row emits no edge here; the repository carries a `declaration-unqualified`
  unknown naming the packages (§10, §21), so the missing edge is never read as an absent reference.
  A resolved direct dependency for the same repository and package does qualify the row, and then
  the edge is emitted with its site.
- **Provable mirrors the planner's gate.** A checked-in lockfile row is proof; a deps.json row is
  proof only under a `fresh` / `fresh-by-build` build verdict with a manifest hash. Everything else
  is `unproven`: reported, never used for a claim.
- **`declaredConstraint: ""`** — the reference is evidenced, its version is not (no inline version
  and no correlated central pin). Never guess it.
- **`tfm`** is the framework this relationship is evidenced for, verbatim from the source
  (framework-specific lockfile and deps.json groups stay separate edges). Omitted means not
  evidenced at that site; it does **not** mean every framework. The project's own declarations are
  in `repos[].projects[].tfms`, the repo's union in `repos[].tfms`.
- **`dependencyNames`** are the children a closure row names, parent to child — enough to rebuild
  the closure graph inside one (lockfile, framework) group with its direction intact. Only a row with
  **neither** `dependencyNames` nor `dependencyNamesOmitted` says the source listed no children.
  **`dependencyNamesOmitted: true`** says the child list is not in the evidence: the scanner bounded
  it out of the fact (a lockfile entry that has children and no list), or the row's source states no
  child detail at all (a built deps.json manifest; a row carrying neither a list nor a count — an
  older ingest, a hand-written row). The lockfile entry's child count (§13C) is what tells those
  apart. Unknown child detail, never evidence of absence.
- **`via`** is the direct parent the closure names for a transitive row; omitted when the parent is
  not evidenced.
- **`siteSpelling`** — identity is case-insensitive (SPEC-021); the site's own spelling is emitted
  only when it differs from `to.packageId`, because that is what an edit must match.
- **A `pack-dependency` edge is directional and it is unversioned.** `from` is the package whose
  producing project carries the reference; `to` is the referenced package. It says nothing about
  versions, so it **never establishes a mandatory upgrade or a co-deferral in either direction**.
- In-repo project-reference consumption is deliberately not a consumer fact (the scanner's law:
  in-repo consumption is not `PackageReferenced` evidence). It appears only as `pack-dependency`
  evidence and `project-reference` membership.

### Closure coverage — one project's closure is not the repository's

A lockfile for one project proves that project's closure and nothing about the repo's other
projects. `coverage.closure` lists every closure source (a lockfile, a built deps.json): its path,
the project it is attributed to (the project in its directory), whether it is provable, and the
frameworks it has rows for, normalized to short form. `coverage.closureCoverage` then states, per
evidenced project, which of its declared frameworks are covered by a provable source:

| `status` | Meaning |
|---|---|
| `complete` | every evidenced project has provable closure evidence for every framework it declares — the **only** state in which a negative conclusion may be drawn |
| `partial` | the inventory is evidenced and at least one project or framework lacks provable coverage |
| `unknown` | the inventory or a framework is not evidenced, or a closure source cannot be placed |

A project is `unknown` when it declares no evidenced framework or a provable source attributed to
it carries none. A closure source that matches no single evidenced project makes the repo
`unknown`.

**A project path is compared exactly.** A path is what the scanner wrote, and whether two spellings
denote one file is not evidenced and is never assumed: `src/core/Core.csproj` beside
`src/Core/Core.csproj` is a second project in the pack aggregate, in closure coverage and in edge
attribution alike (package identity alone is case-insensitive, §12). The projects closure coverage
is stated over are therefore the evidenced inventory *plus*, when an inventory exists, every
project a producer claim of that repository names that the inventory does not list. Such a project
declares no evidenced framework (`frameworks: []`) and holds no closure source, so it reads
`unknown` and makes the repository `unknown`; the `closure-coverage` unknown names it. A dependency
edge states its target project only when exactly one producing project is named — never one of
several by input order. **A negative conclusion requires `complete`** (§11 rule 4). The planner's own
not-affected rule is more permissive — the presence of a lockfile suffices there — and it is
unchanged by this contract.

## 5. Build membership — what builds together

| `basis` | `projects` | Evidence | Strength |
|---|---|---|---|
| `repository` | every evidenced project of the repo | producer claims and reference sites | the weakest boundary |
| `project-reference` | `[from, to]` | the reference line in the referencing project, the identity span in the referenced one | compile-time coupling, `from` to `to` |
| `central-package-management` | the projects one central pin feeds | the props file | version-pin coupling; partial by nature (only projects evidenced to consume a pin) |
| `solution` | `[]` | the solution file path | an inventory fact — membership is unknown |

Laws:

- **Solution membership is never inferred.** The scanner declares solution files; it does not
  evidence which projects a solution contains (§14). Every `solution` entry carries
  `membership: "unknown"` and the repo gets a `solution-membership` unknown. The inventory is
  build-scope information only.
- **Shared build membership is never promoted** to a dependency or to a publication obligation.

## 6. Publication — what publishes together

- **`status`** (`published` / `unpublished` / `unknown`) is operator-declared only
  (`producer-evidence.v0 publicationStatus`). ua holds no publish-receipt evidence; absent is
  unknown, never assumed published.
- **`coordination[]`** carries each evidence group a producer belongs to. One basis exists in v0:
  `shared-workflow-definition` — the same workflow definition claims the pack of every member of
  the group. `claimSources` says how the claim was made: `ci-pack-step` (a pack command read from
  that workflow) or `ci-hint-workflow` (an operator asserted that the shared workflow packs).
  `[]` is legal and honest: the scan's CI-lane extractor carried no signal — every scan older than
  ci-workflow 0.4.10. The workflow still claims the pack; only its manner is not evidenced.

Laws:

- **Independent publication is never inferred** — not from absent dependencies, not from different
  workflows, not from differing version numbers. No value means independent; `[]` means none
  evidenced.
- **Mandatory coordinated publication is never inferred.** A shared repository, a shared solution
  or a shared workflow definition is evidence of scope, not of obligation: no value in this
  contract says a package must be published together with another. A shared workflow definition is
  not evidence that one run publishes every member, nor that members share a version.

## 7. Packages and producers

- **Every package the engine knows is a node** — produced, consumed by any edge, declared external,
  or named in pack-dependency evidence — one per identity, spelled by `registry.v1`'s rule.
- **Every produced package appears with its producers, consumed or not.** A produced-but-unconsumed
  package is invisible to every consumed-based detector; here it is a node with producers and no
  incoming edge.
- **`producers[]` has one row per (repo, package) identity.** `provenance` is the winning claim as
  fusion recorded it; `provenances` lists every class that claimed the identity, in the fused rows
  or in a claim alone (a collapsed producer entry is lossy — the real `F-ci` scans record
  `Contoso.Core` as CI-defined alone while a project file also declares it — and a versionless
  shadow claim stays visible). When two repos claim one package, both rows are listed and nothing
  is chosen.
- **An ambiguous producer keeps its uncertainty.** `projectPaths` lists every producing project
  (each path exactly compared — two case-distinct spellings are two entries, §4);
  `claims[]` lists every scan claim with its own evidence status; `producedVersion` is omitted when
  the rows or claims for one identity disagree, and the `producer-ambiguous` unknown's `dimension`
  says whether versions or publication status disagree (§10).
- **`packDependencyEvidence` on the producer row aggregates over producing projects,
  conservatively.** The evidence describes one project's reference list, so claims naming the
  **same** project path are that project's observation.
  - *Within one project, the observation is the worst of the claims that carry a read of its
    references.* A `partial` read beside a complete one leaves the project `partial` and keeps its
    counts — contradictory evidence is never discarded.
  - *A claim that carries no read is silent, not evidence.* The CI lane never emits the family, and
    an older extractor did not. A silent observation adds no status and no count, so it can never
    degrade a read (a CI claim and a project claim for one project describe the same project file);
    a project nobody has read is `unknown`. In `claims[]` it is told by `claimProvenance: ci-defined`
    beside `status: unknown`.
  - *Across different projects the aggregate is the worst:* any `unknown` project makes it
    `unknown`, else any `partial` makes it `partial`, else all-empty is `evidenced-empty` and
    otherwise `evidenced`. The counts are sums over the reads.
  - A claim that names no project adds no project and no evidence; a producer with no attributed
    project is `unknown`. Every claim keeps its own status in `claims[]`, so a reader that wants the
    strictest reading — any `unknown` claim at all — can compute it.

| status | Meaning |
|---|---|
| `evidenced` | the producing project's references to other produced packages were read in full |
| `evidenced-empty` | a scanner version that emits the evidence (project-file 0.4.2 or later) saw none |
| `partial` | some was truncated, omitted or unattributed — the counts say how much |
| `unknown` | no evidence was carried: an older scan, a CI-only claim, no project named. Read the dependency set as unknown, not empty |

- **`claims[]` on the producer row** carries each scan claim with its own members: `claimProvenance`,
  `version` (the claim's own — omitted when it carried none), `extractorVersion`, `projectPath`,
  `workflowPath`, `packageIdProvenance`, `packageIdSource`, `packSignals`, and its own
  `packDependencyEvidence`. `producedVersion` is omitted not only when nothing is evidenced but when
  the fused rows **or the claims** disagree on a version: fusion picking a winner is the planner's
  business (§8) and `registry.v1` keeps that winner; the graph reports the disagreement as a
  `producer-ambiguous` unknown instead of a guess.
- **`identityProvenance`** — the scanner's honesty tiers for the id, verbatim (`declared`,
  `interpolated`, `derived-default`, `declared-id`). A derived default is a weaker claim than a
  declaration and must not be presented as one.

## 8. Release units — the planner's model, reported and unchanged

`releaseUnits[]` shows what the planner schedules today: all packages of one repository as one
unit, `basis: "assumed-same-repo"`. It is reported so the assumption is visible next to the finer
evidence. **It is not changed by this contract** — the planner does not consume this graph.

`versioning` describes version numbers and nothing else. `unevidenced`: fewer than two packages
declare a version. `uniform`: every declared version shares one major. `differs`: at least two
majors. A `differs` unit is not thereby a set of independently published packages (§6).

**`releaseUnits[]` is an observation, never a fallback.** It shows the planner's own grouping of
the fused rows it holds: a producer this contract reports as `producer-ambiguous` appears there
under one version (the row fusion kept) or under several. Nothing in `releaseUnits[]` resolves a
disputed fact. For such a producer the version is unknown in this contract — the package row omits
`producedVersion` and the unknown says what disagrees — and a consumer reads the unknown, never the
grouping.

## 9. Two identities: the evidence, and this document

- **`semanticDigest`** — the identity of the **evidence**: sha256 of the JCS (RFC 8785)
  serialization of `{"domain":"io.ua.dependency-graph.v0/semantic","record":{scope when present,
  repos, packages, dependencies, buildMembership, publication, releaseUnits, unknowns}}`. The arrays
  are in the deterministic semantic order of §12, so two documents with one `semanticDigest` state
  the same evidence regardless of how their input files were ordered.
- **`snapshot`** — the **raw identity of the inputs**: `repos` (every repo the engine knows,
  normalized as the planner resolves it) and `inputSha256` (raw-byte sha256 of each present input
  the graph derives from). **Reordered source bytes legitimately change these values** while the
  evidence is unchanged.
- **`digest`** — the identity of **this document**: the JCS envelope over the document minus
  `digest` and `semanticDigest`, so it covers the evidence, the raw snapshot and the generator. A
  change to any of them — including a pure reordering of records inside an input file — is a new
  identity. Same envelope shape as task packets and the campaign manifest.
- **`snapshot.otherInputs`** — names of other top-level files under `input/`, listed for
  transparency only. Their bytes are not read and not hashed: they are **outside the evidence
  coverage of this document and outside the digest's content guarantee**. `ua graph` never refuses
  on them (unlike `export-campaign`'s typed refusal — a read-only report must not fail because a
  feed file sits beside the inputs).
- **Per-record provenance.** Producers: claim provenance, identity provenance, claim source,
  project and workflow paths, per-claim evidence status. Edges: evidence kind, site path and line,
  commit, lockfile path, upstream deps.json placeholders passed through untouched, extractor
  version on producer-side edges.
- **`generator`** — the ua assembly's informational version, exactly as the campaign manifest
  carries it (build metadata included where the SDK adds it): same inputs and a changed graph
  builder give a different `digest` and the same `semanticDigest` for the same evidence, nameably.
  It is the one build-dependent member, so a committed golden names the build that wrote it. The
  selftest re-anchors a golden to the build under test and requires everything else byte-identical;
  the fixture validator verifies each golden's digests from its own text with a second JCS
  implementation (§16).
- **Verifying a digest is verifying its whole block.** Each digest block states how its value was
  computed — `algorithm`, `canonicalization`, `digestDomain` — and a verifier checks each against
  the contract's constant for that block (`sha256`, `json-rfc8785-jcs`, and the block's own domain)
  before it trusts the recomputed value. A value that reproduces under other metadata — a sha512
  named, a foreign or swapped domain, a canonicalization that is not JCS — verifies nothing. ua's
  own verification boundary enforces exactly this, and so does the fixture validator; the schema
  pins the same three members as constants. Schema, recomputation and the boundary are
  complements: none of them replaces another.
- **Not carried:** the scanner's fact id and rule id do not reach fixture inputs today. Provenance
  is at the level of evidence kind + input file + site + commit. Fact-level traceability is a
  separate, larger change to the consumer-fact contract and is not smuggled in here.

## 10. Unknowns

`unknowns[]` names every place the document declines to conclude:

| `kind` | Subject | Meaning |
|---|---|---|
| `structure-absent` | repo | no project or solution evidence (older ingest, or no project facts) |
| `solution-membership` | repo | solution files are declared; which projects they contain is not evidenced |
| `closure-coverage` | repo | closure coverage is not complete — no negative conclusion may be drawn for this repo |
| `scan-coverage` | repo | package-relevant evidence was lost, no coverage record exists, or the repository's coverage records disagree (the detail says so; the status beside it is the least favorable) |
| `producer-contradiction` | package | two or more repos claim it |
| `producer-ambiguous` | producer | the rows or claims for one identity disagree; `dimension` says on what — `version` or `publication-status` |
| `producer-unknown` | package | consumed, produced nowhere, declared nowhere |
| `pack-dependency-unevidenced` | producer | no claim carried pack-dependency evidence |
| `pack-dependency-partial` | producer | some pack-dependency evidence was bounded out or left unattributed |
| `declaration-unqualified` | repo | package reference rows the scan could not qualify sit here (§21): they emit no `declared` edge and no edit; `packages` names them |

**`dimension`** — `producer-ambiguous` alone carries it, and no other kind does. It is all a
consumer needs in order to hold the case: `version` (more than one version is claimed for the
producer, so `producedVersion` is omitted) or `publication-status` (the rows disagree on
published / unpublished, so `status` reads `unknown`). The two call for different holds, and a
consumer tells them apart by this member — `detail` stays prose for a human and nothing in a
consumer reads it.

**`packages`** — `declaration-unqualified` alone carries it, and no other kind does: the package
ids behind the repository's unqualified rows, one spelling each, ordinal. It is there for the
same reason `dimension` is — a consumer holds the case (which packages this repository may or may
not reference) without parsing `detail`.

An observed edge is never downgraded by an unknown: a repo with scan gaps and a declared edge is
consumed *and* carries additional unknown work. That is the planner's rule and it holds here.

## 11. Reading rules for deferral impact (normative)

Let P be the package whose upgrade is deferred.

1. **Direct consumers** — distinct `from.repo` over `declared` and `proven-direct` edges to P. A
   `proven-unclassified` edge is not direct; an `unproven` edge is nothing.
2. **Closure-proven transitive consumers** — distinct `from.repo` over `proven-transitive` edges to
   P. **A transitive ripple claim requires provable closure evidence**; an `unproven` row supports
   none, whatever relation it states.
3. **Exposed, classification unknown** — a repo with a `proven-unclassified` edge to P holds P in
   its proven closure without the closure saying whether the path is direct or transitive.
4. **Every other repo** — "no closure-evidenced path to P" **only** when `coverage.scan` is
   `complete` **and** `coverage.closureCoverage.status` is `complete`. Otherwise: **unknown**. One
   project's closure never establishes repository-wide absence.
5. **Siblings in the producer's repo** — a `pack-dependency` edge is a directional, unversioned
   declaration. Deferring P leaves every sibling's requirement **unknown**: such an edge never
   establishes a mandatory upgrade or a co-deferral. Shared `buildMembership` is build coupling and
   a shared `publication` group is scope evidence; neither is an obligation. No evidence: unknown,
   never "unaffected".
6. **Ripple through an internal package Q** — repo C consumes Q. C is exposed to P **only** on a
   `proven-transitive` edge C → P in C's own closure. A `pack-dependency` edge Q → P is a
   declaration and leaves C's exposure unknown.
7. **Publication** — no evidence in this contract establishes mandatory coordinated publication.
8. **Never parse prose and never infer from wave order** — this document has neither. What a
   consumer needs is a member: `kind` and `subject` on every unknown, and `dimension` on
   `producer-ambiguous` (§10). `releaseUnits[]` is the planner's observation and is never read as
   the version of a producer that carries a `producer-ambiguous` unknown (§8).

Known limit, stated: the planner treats the presence of a lockfile as a complete closure. It cannot
tell a repo whose lockfile covers one project from one whose lockfile covers all of them. This
contract can (§4), and it refuses the negative conclusion there; the planner is unchanged.

## 12. Ordering and identity

Semantic order — deterministic, never a function of input file order, and **total**: when two rows
tie on their key, the row's own canonical text breaks the tie.

- Ordinal: `snapshot.repos`, `snapshot.inputSha256` keys, `otherInputs`, `repos` (by repo),
  `repos[].projects` (by path), `tfms`, `solutions`, `coverage.closure` (by path),
  `closureCoverage.projects` (by path), `packages` (by package id), producers (by repo), `claims`
  (by provenance rank, then project path, then workflow path, then extractor version), `publication`
  (by repo, then package id), `coordination` (by group), `releaseUnits` (by repo), `unknowns`
  (by kind in the schema's listed order, then subject, then dimension, then detail).
- Fixed order: `coverage.closureKinds` `[lockfile, deps.json]`; `provenances`
  `[operator-declared, ci-defined, project-declared]`; producer `claimSources`
  `[build-file, ci-pack-step, ci-hint-workflow]`; coordination `claimSources`
  `[ci-pack-step, ci-hint-workflow]`; `buildMembership` by basis
  `[repository, project-reference, central-package-management, solution]`.
- `dependencies` by the tuple (from repo, from package id, from project path, to package id,
  relation in the order declared / proven-direct / proven-transitive / proven-unclassified /
  unproven / pack-dependency, evidence kind, evidence path, lockfile, framework, line, `via`,
  version).
- Unit packages use the planner's natural sort; `versioning.groups` is largest group first, tie on
  the lowest major.
- Package identity is case-insensitive; one spelling per node. Repo identity is the planner's,
  declared mirrors applied. A **project path** is compared exactly and is never folded onto another
  spelling (§4); repository identities, package identities and framework names are the only
  case-insensitive comparisons in the document.

## 13. Input additions (ingest) — additive, optional

Two additions carry evidence the fixture does not hold today. Both are optional; a fixture without
them yields a valid graph whose structure fields say unknown.

**A. `producer-evidence.v0.json` gains an optional top-level `claims[]`** — one row per
scan-sourced producer claim, as the scanner emitted it, **before fusion**:

```json
{
  "claims": [
    { "repo": "core", "packageId": "Contoso.Core.Lib", "claimProvenance": "ci-defined",
      "extractorVersion": "ci-workflow/0.4.10",
      "projectPath": "src/Lib/Lib.csproj", "workflowPath": ".github/workflows/release.yml",
      "packageIdProvenance": "declared-id", "packageIdSource": "PackageId", "packSignals": "ci-pack-step" },
    { "repo": "core", "packageId": "Contoso.Core.Lib", "claimProvenance": "project-declared",
      "extractorVersion": "project-file/0.4.2",
      "projectPath": "src/Lib/Lib.csproj", "packageIdProvenance": "interpolated", "packageIdSource": "MSBuildProjectName",
      "packDependencyCount": 1, "packDependencies": ["Contoso.Core.Abstractions"],
      "packDependencyEvidence": [
        { "Line": 7, "IncludeHash": "2222222222222222222222222222222222222222222222222222222222222222",
          "TargetProjectPath": "src/Abstractions/Abstractions.csproj",
          "PackageId": "Contoso.Core.Abstractions", "PackageIdSource": "PackageId", "PackageIdProvenance": "declared",
          "TargetStartLine": 4, "TargetEndLine": 5 } ],
      "packDependencyCoverage": "partial", "packDependencyUnresolvedCount": 1 }
  ]
}
```

| Field | Source (scanner property) | Note |
|---|---|---|
| `repo`, `packageId` | fact repo key, `packageName` | the identity every producer row uses |
| `claimProvenance` | `sourceKind` | `ci-workflow` ⇒ `ci-defined`, otherwise `project-declared` |
| `version` | `version` | the claim's own version; absent when the claim carried none (a CI template the scan could not resolve) |
| `extractorVersion` | `evidence.extractorVersion` | which scanner version read the claim |
| `projectPath` | `projectPath` | absent when the claim names no project |
| `workflowPath` | `workflowPath` | CI lane |
| `packageIdProvenance`, `packageIdSource`, `packSignals` | same names | identity tiers and how the claim was made |
| `packDependencies` | `packDependencies` | split into an array |
| `packDependenciesTruncated`, `packDependenciesOmittedCount` | same names | when the joined list exceeded the scanner's bound |
| `packDependencyEvidence` | `packDependencyEvidence` | parsed; the scanner's member names kept verbatim (`Line`, `IncludeHash`, `TargetProjectPath`, `PackageId`, `PackageIdSource`, `PackageIdProvenance`, `TargetStartLine`, `TargetEndLine`) |
| `packDependencyCount`, `packDependencyUnresolvedCount`, `packDependencyEvidenceCount`, `packDependencyEvidenceOmittedCount`, `packDependencyReferenceOmittedCount` | same names | integers |
| `packDependencyCoverage` | `packDependencyCoverage` | `partial` |

- The pack-dependency family passes through with the scanner's own names (the SPEC-019 §4
  precedent: upstream evidence is never renamed or rewritten); counts become integers.
- The key is omitted entirely when the fixture has no scan-sourced producer claim, so every
  hand-written fixture keeps its bytes.
- **Why a list and not fields on `producers[]`:** fusion collapses claims — a CI claim outranks a
  project claim, an operator sidecar overrides both — and only the project claim carries pack
  dependencies. Structure on the collapsed entry would be lost, or need merge rules for every
  precedence case. `claims[]` is lossless: nothing is merged, a project packed under several ids
  stays visible, and operator entries are never edited.
- The planner, registry, drift, audit and the upgrade-plan layer do not read `claims[]`.
- A claim carrying a malformed value (a non-string where a string is expected, a non-numeric or
  negative count, an unknown coverage value, evidence that is not an array, a line below 1) is
  skipped with a warning naming the fact. Never guessed, never half-read: the fused producer entry
  is unaffected — it was already built — and only the pre-fusion row is dropped. The warning is
  stderr only, never a coverage gap: no planner rule ever read the value.
- File order is total: identity, claim class, project, workflow, extractor, version, then the raw
  repo spelling. Every row survives, so spellings that normalize alike (`R-dup`, `R-dup/`) must not
  fall back to fact order — the selftest's order-independence case is what caught that.

**B. A new input, `input/repo-structure.v0.json`:**

```json
{ "schemaVersion": "repo-structure.v0",
  "repos": [ { "repo": "core", "solutions": ["Core.sln"],
               "projects": [ { "path": "src/Lib/Lib.csproj", "tfms": ["net10.0"] } ] } ] }
```

Projects from `ProjectDeclared` facts, frameworks from `TargetFrameworkDeclared` facts per
project, solutions from `SolutionDeclared` facts. Written when a scan carries any of them, and
registered in the manifest's known-input list in the same change (the registration rule). The
existing `repo-frameworks.v0.json` is untouched — it is the upgrade-plan layer's contract.

**C. Lockfile rows gain an optional `dependencyCount`** (`lockfile-rows.v1` / `v2` rows; `ua ingest`
emits it):

```json
{ "packageId": "Contoso.Core", "type": "direct", "version": "2.0.0", "names": "Contoso.Infra",
  "lockfile": "src/Api/packages.lock.json", "tfm": "net8.0", "dependencyCount": 1 }
```

The upstream lockfile entry's child count. Upstream writes it only when above zero, so on a lockfile
row absent means zero; a deps.json row states no child detail and carries none. It is what lets §4
tell "no children" from "children were bounded out of the fact" — without it, every leaf row and
every truncated row looked the same. Pass-through detail only: the planner never reads it, it does
not join row identity (SPEC-007's `SameRow` is untouched, so loader semantics do not move), and rows
with no children keep their bytes.

**D. Loading**

- `repo-structure.v0.json` is validated by the shared loader like every other input: a wrong
  `schemaVersion`, a null or empty `repos[]`, an entry with no repo, a repeated project path, are
  typed load errors (exit 3).
- `claims[]` is validated in its one reader, `ua graph` — the registry's precedent for
  producer-evidence specifics (a bad provenance is refused by `ua registry`, not by every command).
  A claim that names no identity or carries an unknown claim class is a typed error for the graph;
  the planner never reads a claim, so a broken row never blocks a plan.

**E. Effect on existing material**

- Hand-written fixture inputs are unchanged: no claims, no structure file, no child count.
- Real-ingest fixture inputs regenerate where a selftest pins them by bytes. `F-ci` gains `claims[]`
  (four claims from the committed scans) and `repo-structure.v0.json`; its delta, ownership,
  package-evidence and repo-frameworks files are byte-identical, and its plan, report and registry
  goldens stay byte-identical.
- An older fixture yields `coverage.structure: "absent"`, `closureCoverage.status: "unknown"`,
  `projectPaths: []`, `packDependencyEvidence.status: "unknown"` — never an error, never an
  empty-looking fact. `F-registry` and `F-ci` carry graph goldens for exactly these two states: the
  older fixture shape, and real committed scans.

## 14. The upstream contract relied on

Verified 2026-12-18 against tracemap `origin/dev` at
`58721896b11ab0aa4b17d5b8effbcaa3963ffae1` (fetched, read by explicit SHA): project-file 0.4.2,
ci-workflow 0.4.10, nuget-lockfile 0.1.0, deps-json 0.1.0.

| Relied on | Where | First seen |
|---|---|---|
| `PackageProduced.projectPath` | project lane and CI lane | present in project-file 0.3.0 scans |
| `PackageProduced.packageIdProvenance`, `packageIdSource`, `packSignals` | project lane | project-file 0.4.0 |
| `PackageProduced`: `packDependencies`, `packDependencyEvidence`, the count, truncation and coverage properties | project lane | project-file 0.4.0; bounded and completed through 0.4.2 |
| CI-lane claim `packSignals` (`ci-pack-step` or `ci-hint-workflow`), `packageIdProvenance` (`declared-id` or `derived-default`), `workflowPath`, `projectPath` when a target is named | `CiWorkflowProducerExtractor.Materialize` | read at ci-workflow 0.4.10 |
| `ProjectDeclared`, `TargetFrameworkDeclared` (per project) | `ScanEngine` | present in every committed scan |
| `SolutionDeclared` (one per solution file in the inventory) | `ScanEngine` | read at project-file 0.4.2 |
| Lockfile and deps.json closure rows with `dependencyRelation`, `dependencyNames`, frameworks | SPEC-007 / SPEC-019, unchanged | — |
| A lockfile entry's `dependencyCount` (emitted only when above zero) beside `dependencyNames`, which is omitted when the joined list exceeds its bound | `ScanEngine` lockfile facts, `ProjectFileReader` | read at project-file 0.4.2 |

Bounded upstream, and preserved as such: the dependency list is omitted when its joined form
exceeds 256 characters; the evidence array is capped at 4096 characters; up to 256 evidence rows
are retained. In-repo project references resolve only against projects the producer reader itself
proved to be packages. Two shapes the implementation had to read from source rather than assume:
**every fact property is a string** (counts included — the evidence array arrives as a JSON string
inside a string property), and **a produced project with no dependency on another produced package
emits no pack-dependency property at all** — which is why `evidenced-empty` is derived from the
extractor version (§7). A project reference whose target is not a produced package counts as
*unresolved* upstream, so such a producer reads `partial` with the count shown, not `evidenced`.

**Not evidenced upstream, and therefore unknown in v0:** which projects belong to which solution;
which projects a pack command in a shared workflow actually packs (the hints file carries a
workflow path and an optional configuration — no pack shape); whether one workflow run publishes
every package it names; a produced package's published dependency ranges (nuspec-in-index is still
the deferred rung); a project reference where either end does not produce a package.

## 15. Compatibility and versioning

- `dependency-graph.v0`. Additive optional members and new enum values ride v0; a removed or
  renamed member, a changed meaning, or a new required member is v1 (the house rule: bump when the
  meaning changes, not when the vocabulary grows).
- A reader ignores members it does not recognize. A reader that meets an unrecognized enum value
  treats it as unknown and says so — never as absence of evidence.
- A new coordination basis or build-membership basis is additive. Nothing in v0 may ever be read as
  "independent" or as "mandatory".

## 16. Fixtures — synthetic, neutral names

Twelve synthetic fixtures, hand-designed inputs under neutral names (`Contoso.*`), each with a
`golden/plan.json`, a `golden/report.md` and a `golden/dependency-graph.v0.json`; two existing
fixtures, `F-registry` and `F-ci`, gained a graph golden and nothing else.

Positive:

| Fixture | Covers |
|---|---|
| `F-graph-multi-package` | one project packed under two ids (one `projectPath` on two producer rows); sibling projects; pack dependencies with line evidence and one carried by the list alone; an unattributed reference; a truncated list (`partial`, 1 unresolved, 2 omitted); `evidenced-empty` from project-file 0.4.2 |
| `F-graph-multi-solution` | two solutions and four projects; both `solution` rows carry `membership: "unknown"`; nothing is inferred from the inventory |
| `F-graph-independent-siblings` | the F1b shape — eight packages on one major, two on another: `versioning: differs`, largest group first; claims from project-file 0.3.0 read `unknown`, never empty; no coordination evidenced, and no value meaning independent anywhere in the document |
| `F-graph-coordinated-release` | three producers share one workflow definition (one `ci-pack-step`, two `ci-hint-workflow`); a fourth is packed by another workflow; one operator-declared `unpublished` |
| `F-graph-partial-evidence` | a transitive-only consumer; stale deps.json rows; one lockfile across two frameworks; an omitted child list; three unknown producers; a produced-but-unconsumed package; a case-variant site spelling; an archived repo; an externally owned repo; a central-pin fan-out; a repo with scan gaps — and `closed`, the one repo with a complete scan and complete coverage, the only state in which a §11 reader may conclude "no closure-evidenced path" |

Negative — one per review correction. Each is asserted twice: by what the document says, and by a
reference reader written straight from §11 that must reach the conservative result:

| Fixture | The correction it pins |
|---|---|
| `F-graph-neg-one-project-closure` | one project's lockfile in a two-project repo gives `closureCoverage.status: "partial"` — the reader answers *unknown* — while the unchanged planner still classifies that repo `not-affected`. The contrast is the fixture's point. |
| `F-graph-neg-unknown-directness` | a closure row with unknown directness is `proven-unclassified`: the reader puts the repo under "exposed, classification unknown", never under direct consumers |
| `F-graph-neg-unproven-transitive` | a stale transitive row is `unproven` and supports no ripple claim in either direction |
| `F-graph-neg-reference-direction` | exactly one pack-dependency edge, A→B; the reader returns *unknown* for the sibling in both directions — with an edge and without one |
| `F-graph-neg-shared-not-mandatory` | a shared repository, a solution and a workflow definition yield evidence groups; the reader finds no obligation vocabulary and returns *unknown* for the sibling |
| `F-graph-neg-ambiguous-producer` | two producing projects aggregate to the worst and every claim and project stays visible; two lanes claiming ONE project do not erase each other; three kinds of disagreement stay ambiguous with the version omitted or the status `unknown` |
| `F-graph-neg-reordered-bytes` | the same evidence as `F-graph-multi-package` with every array reversed and every object re-keyed: equal `semanticDigest`, different `snapshot.inputSha256` and `digest` |

How they are checked, and by what:

- **`ua selftest`** — for every graph golden: the emitted document equals the golden with the
  golden's generator re-anchored to the build under test (§9); both digests verify from the emitted
  text; a second build is byte-identical. A permutation case for each fixture reverses every array
  in every input and requires the same evidence and the same `semanticDigest`. A reference reader
  implements §11 and asserts each negative fixture's conservative result. The real-path case below
  runs through `Ingest.Run`. A CLI case pins `--out` bytes, `--sanitized` identity, the typed usage
  and load errors, and `otherInputs` (where `export-campaign` refuses the same directory).
- **`node tools/validate-fixtures.mjs`** — independently of the C# writer: a strict re-serialization
  in the schema's key order (an unknown or misplaced member fails the byte comparison), both digests
  recomputed from each golden's own text by a second JCS implementation, the vocabulary, and the §12
  order. The same checks run over the worked example.
- **Red-checks** — each correction was verified the hard way before it was trusted: the builder was
  mutated to reintroduce the behavior the correction forbids, and the case that pins it had to fail.
  Seven of seven did.

Two fixtures from real material, neither hand-shaped: `F-ci` (committed `--index-ci-producers`
scans through ingest — the state of an estate before anyone shapes anything, including a scan that
contradicts itself across lanes and a CI-lane extractor too old to carry a claim signal) and
`F-registry` (the older fixture shape: structure absent, coverage unknown).

One real-path selftest case: synthetic scans (`facts.ndjson` + `scan-manifest.json` in the current
upstream shape, every property a string) run through `Ingest.Run`, so `claims[]`,
`repo-structure.v0.json` and the lockfile child count are produced by the code that will produce
them on a real estate — a test that hand-crafts only the input file tests the loader, not the ingest.
It also carries a deliberately malformed claim value and asserts the typed skip.

## 17. Out of scope, stated

- Any planner behavior: units stay `assumed-same-repo`; `plan.v1`, `registry.v1`, `drift.v1`,
  `apply`, `push` and their goldens are untouched **by the graph work**. §21 is a separate
  correction and does reach them; it says where.
- An impact verb — deferred by the review: `ua impact` is to be implemented inside ua later so the
  reading rules keep one authoritative implementation.
- Allowed maxima, pegs, per-framework ceilings (the upgrade-plan layer) and advisories (audit).
  The graph says who consumes what, never what version they may take.
- Project-to-solution membership and pack scope — both need a scanner slice; neither is a
  prerequisite for this conservative reporting.
- Publish receipts, feed truth for internal packages, operator-declared publication groups.
- tracemap, HACP, Modernization Kit, execution authority.

## 18. Review record

Modernization Kit coordinator review against `e1b55df`, two independent reviews, both supporting
the direction:

1. Separate `claims[]` — approved.
2. Workflow-definition evidence only; no operator-declared publication group in v0 — approved.
3. Solution membership unknown in v0; no scanner change is a prerequisite — approved.
4. JCS envelope — approved.
5. Unrecognized inputs listed, explicitly outside evidence coverage and digest content
   guarantees — approved.
6. `ua impact` to be implemented inside ua later — approved, deferred.

Corrections incorporated before implementation: repository-wide absence needs complete
project/framework coverage; declared, proven-direct, proven-unclassified and unproven observations
are separate and unknown directness is not direct; transitive ripple needs provable closure;
dependency direction is preserved and unversioned project references establish no mandatory upgrade
or co-deferral; shared repository, solution or workflow evidence establishes no mandatory
coordinated publication; ambiguous producers keep their uncertainty and coverage aggregates
conservatively; semantic order is distinguished from raw snapshot identity; a negative fixture
covers each correction (§16).

## 19. Implementation record

### 19.1 What was built

`ua graph <fixture-dir> [--out <file>]` (`src/UpgradeAuthority/Graph.cs`): read-only, never plans,
never mutates. It reads the engine through read-only views added beside the planner's own state and
consults the planner's proof gate (`Engine.RowIsProvable`) rather than a second copy of it. No
planner rule calls anything this change added; `plan.v1`, `registry.v1`, `drift.v1`, `audit.v1`, the
HACP packet and the campaign manifest are byte-for-byte what they were (the full selftest over every
pre-existing golden is the evidence).

Ingest gained the three additive inputs of §13. The manifest's known-input list registered
`repo-structure.v0.json` in the same change — the registration rule's first forward application.

### 19.2 Points the reviewers should confirm

Judgment calls made while implementing, each of which tightens or clarifies and none of which
relaxes a correction:

1. **Pack-dependency evidence aggregates over producing *projects*, not over claims** (§7). The
   review asked for a conservative aggregate across producing projects and claims. A literal
   worst-over-all-claims rule would read `unknown` for every producer claimed by both lanes, because
   the CI lane never carries that evidence. Since the evidence describes one project's reference
   list, claims naming the same project path are treated as one observation and only different
   projects degrade each other. `claims[]` keeps every claim's own status, so a reader that wants
   the strictest reading can compute it.
2. **A version disagreement between *claims* makes the producer ambiguous too**, not only a
   disagreement between fused rows. Fusion's winner is still what `registry.v1` and the planner use;
   the graph omits `producedVersion` and names the disagreement. The real `F-ci` scans contain
   exactly this shape (`both/Contoso.Core`: 9.9.9 and 1.0.0).
3. **`dependencyNamesOmitted` covers more than truncation**: it states "the child list is not in the
   evidence", which is also true of every deps.json row and of any row carrying neither a list nor
   a count. Carrying the lockfile entry's child count (§13C) is what makes the distinction possible
   at all.
4. **`coordination.claimSources` may be empty.** The schema required at least one entry; scans older
   than ci-workflow 0.4.10 carry no signal, which would have made the real estate's coordination rows
   inexpressible. `[]` now reads "the workflow claims the pack; how the claim was made is not
   evidenced".
5. **The generator carries build metadata**, as the campaign manifest's does. It is the only
   build-dependent member; `semanticDigest` never depends on the build.
6. **`provenances` is the union of the fused rows and the claims.** Fusion collapses `both/Contoso.Core`
   in the real `F-ci` scans to one CI-defined row; the project file's own claim survives only in
   `claims[]`. Listing only the fused classes made that row read CI-only while its `projectPaths`
   came from a project claim. With real ingest output the union differs from the fused classes only
   where a row was collapsed; `provenance` (the winner) is unchanged, and the validator now rejects
   a claim whose class is missing from `provenances`.

After the consumer review (§20) both independent reviewers accepted points 2–6 as implemented; point
1 is accepted with a condition, which §7 now states.

### 19.3 What implementation found

- **A key-order slip in the builder**, caught by the validator rather than by review:
  `project-reference` membership rows emitted `from`/`to` before `projects`. Fixed; the worked
  example carried the same slip and two framework lists in natural instead of ordinal order, and was
  regenerated with the §12 order applied by code. It is now held to the golden standard.
- **Ingest output that depended on fact order.** With every claim row surviving (nothing is deduped
  away, as the fused entries are), two repos whose spellings normalize alike tied under the sort key
  and fell back to input order. The pre-existing order-independence case caught it; the claim order
  is now total, and every graph array ends its sort on the row's own canonical text.
- **A pre-existing order-sensitivity in the planner, reported, not fixed here.** For two producer
  rows of one identity carrying conflicting `publicationStatus`, `plan.v1`'s unit
  `publicationStatus` map is last-wins on input order (`Engine` constructor, `_pubStatus`). No
  fixture had reached it. The ambiguous-producer fixture keeps that disagreement in a repo its plan
  never schedules, so no golden pins an order-dependent plan; the fix is a planner change and
  belongs to its own review.
- **A validator vocabulary gap**: `actionType: "archived-excluded"` has been the planner's value for
  an archived repo since October and was missing from `tools/validate-fixtures.mjs`; the first
  fixture with an archived affected repo surfaced it.
- **A provenance list that under-reported** (§19.2 point 6): `provenances` was read off the fused
  rows alone, so a package whose collapsed row was CI-only read as having no project claim while
  its `projectPaths` came from one. Found while writing the fixture manifest; fixed, and the
  validator now rejects the shape.

### 19.4 Evidence at pinning (2026-12-18)

- **Selftest** — `dotnet run --project src/UpgradeAuthority -- selftest`: 227 cases, 0 failures.
  43 order-independence cases (one per fixture: every input array reversed, the plan must not
  move) and 27 graph cases: the 14 graph goldens byte-exact with the golden re-anchored to the
  current build's generator, both digests verified from the emitted text, a second build identical;
  14 graph permutations (equal `semanticDigest`, identical evidence); the seven negative fixtures
  read back through the §11 reference reader; the real-scan cases; the worked example; the ingest
  path over facts in the upstream shape; and the command line itself in a child process.
- **Validator** — `node tools/validate-fixtures.mjs`: 43 fixtures plus the worked example. Each
  graph golden is re-serialized in the schema's key order and compared byte for byte, both digests
  are recomputed under the validator's own JCS implementation, and the vocabulary, the §12 order,
  the coverage rules and the aggregate/unknown consistency are re-derived independently of `ua`.
- **Red checks** — each of the seven corrections was broken in the builder in turn (one project's
  closure read as complete; unknown directness emitted as direct; stale rows read as provable; a
  dependency edge reversed; a `mandatory` member emitted; the pack aggregate read as the best
  claim; the semantic digest covering the snapshot): 7 of 7 were rejected by a test or by the
  validator, with the mutated source confirmed compiled and the tests confirmed green again
  afterwards. Two earlier mutations had not compiled and were discarded as invalid.
- **No new compiler warnings** — the unique warning set of the project is 36 before this change and
  36 after.
- **Real material** — `F-ci`'s six inputs were regenerated by `ua ingest` from the committed scans
  and are byte-identical to what this change commits; `delta.json`, `ownership.v0.json`,
  `package-evidence.v0.json` and `repo-frameworks.v0.json` are unchanged from before it, and its
  `plan.json`, `report.md` and `registry.v1` goldens did not move.

## 20. Consumer review #35 — corrections before M8 relies on coverage

Reviewed baseline `66f4501`. Both independent reviewers accepted §19.2 points 2–6 as implemented.
Point 1 is accepted with a condition: grouping by producing project stands, but contradictory
project evidence is never discarded, a silent CI observation is distinguished from evidence, and
package-identity normalization is separate from project-path identity (§7).

### 20.1 What changed

| Finding, reproduced on a fresh disposable copy | Before | Now | Commit |
|---|---|---|---|
| **1.** A second project claim for one project, reading `partial` with one unresolved reference (`F-graph-partial-evidence`) | the project read `evidenced-empty` while carrying the partial claim's count | the project reads `partial` with its counts (§7) | `744d5c4` |
| **1, control.** A CI claim naming the same project, carrying no reference evidence | the complete read stood | unchanged — a silent CI observation never degrades a read | `744d5c4` |
| **2.** The same duplicate under `src/core/Core.csproj` beside `src/Core/Core.csproj` | both paths were listed while the aggregate, closure attribution and a dependency's target project treated them as one project | a project path is compared exactly everywhere; the off-inventory project reads unknown and keeps its repository off complete (§4). NuGet identity is untouched | `ef170d5` |
| **3.** `{"repo":"gappy","status":"complete"}` appended to `scanCoverage`, the gaps record left in place | the last record won — `complete` in one order, `gaps` in the other — and `semanticDigest` moved with it | every record is read: the least favorable status, every gap kept, the disagreement named — under the same spelling, a normalized alias or a declared mirror alike (§3, §10) | `8a397b1` |
| **A.** A digest block's metadata changed, its value untouched | verified | algorithm, canonicalization and domain are checked before the value is trusted (§9) | `d2f4164` |
| **B.** `producer-ambiguous` told a version conflict from a publication-status conflict only in prose | one reading for both | `dimension` (§10); `releaseUnits[]` stated as an observation and never a fallback (§8) | `ba13c4e` |

The edge-attribution half of finding 2 is reproduced on a disposable copy of
`F-graph-multi-package`, the fixture that carries a pack-dependency edge.

### 20.2 How each was proven

- **Red first.** All nine cases were written before any fix and run against the unmodified builder:
  seven failed with the review's observations as their messages, the two controls passed, and every
  pre-existing case passed. The first attempt at finding 1 was itself caught by its case — it took
  the best reading among the claims instead of the worst.
- **Green, one change at a time.** Each commit carries its own cases and was run green alone. Every
  case checks both input orders and requires the same evidence: one `semanticDigest`, and the same
  document apart from the raw input hashes.
- **No committed evidence changed to make a case pass.** Every mutation lives in a disposable copy
  that its case deletes; no fixture input changed in this round.
- **The validator re-derives the rules** independently of `ua`: exact project paths and the coverage
  project set; scan coverage from each fixture's own input records (least favorable, every gap, a
  named disagreement); digest-block metadata; and `dimension` on `producer-ambiguous` alone, with
  `producedVersion` omitted for a version-disputed producer. Each new rule was shown to fail on a
  mutated golden. The schema's conditional on `dimension` was checked with a second validator: the
  14 goldens and the worked example pass, and all three wrong shapes fail.
- **Selftest** — `dotnet run --project src/UpgradeAuthority -- selftest`: 236 cases, 0 failures
  (36 graph cases, the nine of this round among them).
- **Goldens that moved:** `F-ci` and `F-graph-neg-ambiguous-producer`, each only by the new
  `dimension` member and the digests that follow it. Every other graph golden is byte-identical
  apart from the generator.
- **No new compiler warnings** — 36 unique before this round, 36 after.

### 20.3 The planner follow-up — historical reproductions

Planner correction since this review: conflicting explicit publication claims now
read unknown and gate consumers along observed edges, including through unscheduled
intermediaries (SPEC-003 T11/T11a). For repeated scan records
of one normalized repo, any gap survives; gap details and informational notes
are unioned separately. Plan prose still summarizes one gap; the graph reads the original observations.

Two order-sensitivities in the planner came out of this round. Neither is changed here; both belong
to a planner review.

- **Publication status.** Over a disposable copy of `F-graph-coordinated-release` with the
  `Contoso.C3` producer row copied and its `publicationStatus` changed from `unpublished` to
  `published`: the graph reads `unknown`, carries `producer-ambiguous` with
  `dimension: publication-status`, and has one `semanticDigest` in both row orders. The **plan**
  switches the `app` wave between `ready` and `conditional` with the row order — the planner's
  unit-level publication-status map is last-wins.
- **Scan coverage.** Over the finding-3 input the graph reads `gaps` in both orders. The **plan**
  and the **report** move with the record order: with the `complete` record last, the repository
  loses its `scan-coverage` evidence kind, its observed-edge reason, its release-unit note and its
  `uncertainty.gaps` entry. The planner's coverage dictionary is last-wins too.

In neither case should an ordering establish readiness, or erase a gap, on conflicting evidence.

### 20.4 Residual unknowns, stated

- **Case-distinct project paths on a case-insensitive checkout.** Two spellings that differ only in
  case most likely denote one file there, but the graph is not told so and does not assume it: they
  are two projects, and a claim under the second spelling keeps its repository's closure coverage
  `unknown`. The `closure-coverage` unknown's detail says when a spelling differs from an
  inventoried project only in case — prose for a human; a consumer reads the kind and the subject.
  An upstream fact giving each path one canonical spelling would remove this.
- **A claim with no fused producer row is not a package node.** `packages[].producers[]` is built
  from the fused producer rows; a claim naming an identity that has none is visible only as a
  coverage project of its repository. Real ingest adds the fused entry before it adds the claim
  beside it, so this is reached only by a hand-shaped input.
- **`dimension` names two conflicts** — version and publication status. A third kind of
  disagreement needs a third value, never prose.

## 21. Declaration eligibility — a reference site is consumer evidence only when something establishes membership

Added 2026-12-19 after the TraceMap #1026 handoff (a static finding, reproduced here before any
code changed). Unlike §20 this is not a graph-only correction: the same unqualified row reached
the plan, the graph, drift, audit and `ua apply`, so the rule is stated once here and each reader
is named. It is implemented on `trial/declaration-eligibility` over the pinned graph work; the
scanner half belongs to TraceMap #1026 and is not available yet.

### 21.1 The defect, reproduced

The scanner's project-file extractor (`project-file/0.4.2` and every earlier version) reads
`<PackageReference Include="X" />` and `<PackageReference Update="X" />` into one fact
(`NuGet PackageReferenced`), and no key of that fact names the operation. ua read every valid
project row as a declared reference.

Reproduced with synthetic fixtures and the pinned scanner over eleven small repositories, then run
through the unmodified engine (`3839b26`):

| Step | What the unmodified engine did with an orphan `Update` — a project that never references the package |
|---|---|
| ingest | a consumer fact identical to the `Include` fact of a sibling project apart from identity fields; coverage `complete`, no gap |
| central pin | an unused pin was correlated to it — the constraint came from the pin and no "constraint not evidenced" gap was raised; with `VersionOverride` the override's version was carried |
| plan | the repository read `affected` on the direct rule at the declared rung, entry for entry what a real `Include` produces; a repository producing the package pulled its consumers in through the release unit |
| graph | a `declared` edge from the project to the package |
| apply | an edit at the `Update` site (`1.0.0` → `2.0.0`), and at the central pin the row had activated |

Three further observations from the same estate: a conditional `Include` was emitted
unconditionally; `Remove` produced no row; an `Include` in `Directory.Build.props` produced no row
either, so a project that references a package only through that file yields nothing but its
`Update` site.

### 21.2 The rule

Every row of `package-evidence.v0.json` `facts[]` carries an `eligibility`
([`input-schemas.md`](../schemas/input-schemas.md) §3):

| `eligibility` | What establishes membership | What the row may do |
|---|---|---|
| `declared` | the scan states an explicit reference declaration — an `Include`, a `packages.config` entry — or the row is operator-authored evidence | everything a reference always could |
| `corroborated` | the scan does not state the operation, but a resolved **direct** dependency of the same project (§23.2), for a framework it declares, at the same revision — or a declared reference of that project — does | establishes membership like `declared`; an **edit site only when the operation is stated or the checkout establishes it** (§23.3) — corrected 2026-12-20, see §23 |
| `derived` | a central pin: nothing on its own | ride only with a `declared` or `corroborated` row that cites it |
| `unqualified` | none of these | **nothing that establishes membership.** It is edit-site metadata: kept on disk, reported, never a consumer |

An `unqualified` row therefore cannot classify a repository on either consumer rule, correlate or
activate a central pin, add a planner reason, emit a `declared` edge, or authorize an edit. A
transitive resolution is not corroboration: a package that arrives through another package is
exposure (a `proven-transitive` edge, the planner's transitive rule), not a reference.

**Readers fail closed.** A row with no `eligibility` in a file whose `source` is `tracemap-ingest`
reads `unqualified` — except a `packages.config` row, which reads `declared`, because that format
has no modification operation. A row with no `eligibility` from any other source reads
`declared`. Any value outside the four reads `unqualified`. A derived evidence file written before
this rule existed is therefore not trusted when it is re-read; it has to be ingested again.

**ua does not decide what the scanner meant.** For each project-file row ingest asks one question
of the scan — is this row an explicit reference declaration? — through one function keyed by the
row's extractor version and properties. No extractor version answers yes today. When TraceMap
#1026 ships a corrected extractor, that function is the single place ua learns it, and the
scanner's fact shape is the scanner's to define. Until then every project-file row from
`tracemap-ingest` is `corroborated` or `unqualified`, never `declared` on its own.

### 21.3 Where a reader sees it

Nothing is dropped silently. An unqualified row, or the package it names, is reported by every
reader that used to consume it:

| Reader | What it says |
|---|---|
| `ua ingest` | one coverage gap per repository, status `gaps` — *N package reference(s) cannot establish consumption (…)* — and one note on stderr |
| `plan.v1`, `report.md` | the repository is classified without those rows; when nothing else classifies it, it reads `unknown` with the entry *`<repo> declaration not qualified`* under `uncertainty.gaps` |
| `dependency-graph.v0` | no `declared` edge; a `declaration-unqualified` unknown for the repository, `packages` naming them (§10) |
| `drift.v1` | an exact pin behind such a row is still an installation — `evidence: "declaration-unqualified"`, `status: "unclassified"`, in the site's spelling — never compared with the feed |
| `audit.v1` | the same row, for the same reason — never compared with an advisory window |
| `registry.v1` | a package named only by unqualified rows is not a consumed package there |
| `ua apply`, `ua update --repo` | no edit is derived from the row; a targeted update refuses when every row of that repository is unqualified, and says why |
| `ua update --all-max`, `ua upgrade-plan` | the sweep has nothing to move in such a repository and lists it as skipped, `no live pin`; the estate view leaves it out and says so on stderr |
| compat cache | unqualified rows are not usage: a fresh `--join-fixture` recomputes `usedByRepos` and `usedVersions` from live rows alone, and names the repositories it did not count |

Independent evidence is untouched. A lockfile or deps.json row, a producer row and an
operator-authored reference read exactly as before. A repository whose `Update` site sits beside
a resolved direct dependency of the same package keeps its reference — the site is corroborated —
and is classified, planned and edited as before.

### 21.4 Historical data

- **Scans are preserved and are not rewritten.** An old scan stays valid as edit-site metadata and
  for every lock, deps.json, producer and structure fact in it.
- **What needs a rescan:** a repository with an unqualified row and no resolved direct dependency
  to corroborate it. Ingesting the old scan again with this build does not qualify the row — the
  fact carries no operation to read — it only reports it. The rescan needs a corrected TraceMap
  extractor (TraceMap #1026). A repository whose rows are all corroborated needs no rescan.
- **Derived evidence files** (`package-evidence.v0.json`) written before this rule are stale in
  one way: they carry no `eligibility`, so this build reads their project rows `unqualified`.
  Ingest the scans again; do not hand-edit the field.
- **How to find affected plans.** A plan written before this rule carries no marker, because the
  build that wrote it could not tell the rows apart. Regenerate the plan and the graph from the
  same evidence with this build and compare. Every repository that now carries the
  *declaration not qualified* entry, or a `declaration-unqualified` unknown, is one whose old
  classification may have rested on an `Update` row. If it still reads `affected`, independent
  evidence carries it and the old classification stands. If it now reads `unknown`, the old
  `affected` rested on nothing but unqualified rows — though a repository that reads `unknown`
  now was not necessarily misclassified before, since a real `Include` and an orphan `Update`
  look the same to the old extractor. The rescan, not the comparison, settles which it was.
- **Historical plans and goldens are left as they are.** Regenerated outputs take new identities
  (`semanticDigest`, `planSha256`, and the digests that follow them); old ones are not edited to
  match.
- **The compat cache needs no rebuild.** Its per-package records are independent of declarations.
  Only the back-references are a projection of the fixture: run `--join-fixture` once more and
  they reflect live rows. A package with no live row any more is not touched by the join and
  keeps its old back-references; they are informational, and at most they cost one extra probe.

### 21.5 How it was proven

- **Reproduction before any change**, scanner half and engine half, on synthetic fixtures with
  neutral names (§21.1). No TraceMap or Modernization Kit file was modified.
- **Red first.** Six cases — `declaration-eligibility-ingest`, `-plan`, `-apply`, `-graph`,
  `-reader` and `-reports` — were written before the fix and run against the unmodified engine
  (`3839b26`, over the fixtures as they were committed). All six failed — 17, 10, 4, 14, 8 and
  16 checks wrong across ingest, plan, apply, graph, reader and reports — and so did
  `gap-scope-nopin-residual` and `drift-golden`, the two pre-existing cases whose assertions now
  pin the new behaviour. Every other pre-existing case passed.
- **Why that red run counts 241 lines and not 242.** The gap-scope cases share one `try` block.
  When `gap-scope-nopin-residual` throws, `gap-scope-classifier` is never reached and is counted
  nowhere, and the single `catch` prints one `FAIL gap-scope` line for both. A red run over this
  engine therefore reports 233 passes and 8 failures over 241 printed lines; the suite is 242
  cases. Read the red count by case name, not by line.
- **Some checks pass on the unmodified engine on purpose.** In the reports case: a live consumer
  keeps its rows, a package seen only through an unqualified row keeps its site's spelling, and a
  scanned repository stays on the engine's map. Those guard the fix itself rather than the defect
  — the map checks were written after the fix was found to shrink the map, the spelling checks
  after it was found to lowercase such a package.
- **What the cases cover.** An orphan `Update` on its own, with a `VersionOverride`, and under
  central package management (an unused pin must not be activated); an `Include` beside an
  `Update`; a `packages.config` entry; a transitive-only lock row (exposure, not a reference); a
  resolved direct dependency corroborating an `Update` site; two projects in one repository; a
  corrected extractor qualifying `Include` and refusing `Update`; a repository that produces the
  target (the producer-driven rule); the fail-closed read of a file with no `eligibility`; the
  plan entry and the graph unknown; `ua apply` refusing the unqualified site and still editing a
  declared or corroborated one; and, so that nothing disappears, drift and audit holding such a
  row as `unclassified` in both directions (not `behind` or `affected` at `1.0.0`, not `ahead` or
  clean at `9.9.9`) and in the site's spelling when nothing else names the package, `ua update`
  refusing the repository, the sweep and the estate view naming what they leave out, the
  compat-cache join not counting the row as usage and naming the repository, and the repository
  staying on the engine's map (plan rows, task-packet source refs, campaign-manifest estate).
- **Committed evidence moved, and only where the rule says.** The seven scanner-built fixtures
  gained `eligibility` on every row. They are frozen inputs that a fresh ingest no longer
  reproduces in unrelated ways, so the field was applied by a migration instead; for the five
  with a recorded recipe its result was compared with a real ingest, row by row. Two rows in the
  whole fixture set are unbacked, and one golden moved for each:

| Fixture | Before | Now |
|---|---|---|
| `F-registry` — `corelib → Newtonsoft.Json` (`project-file/0.3.0`, no lock row) | plan `affected` on the direct rule at the declared rung, wave 1; a `declared` edge from `src/Core.csproj` | plan `unknown` with the *declaration not qualified* entry; 4 affected in 2 waves → 3 affected and 1 unknown in 1 wave; no edge, and a `declaration-unqualified` unknown with `packages: ["Newtonsoft.Json"]`. `svc` stays `affected` on its own lockfile rows |
| `F-drift` — `cleanrepo → Serilog` (`project-file/0.2.0`) | a `declared-pin` installation read `current` | the same installation with `evidence: "declaration-unqualified"`, `unclassified` |

- **The validator re-derives the rules** independently of `ua`: `packages` on
  `declaration-unqualified` alone, and equal to the fixture's own unqualified rows; no `declared`
  edge to a package held behind unqualified rows alone; the new evidence value in drift and audit
  reading `unclassified`, with audit's reason in its exact vocabulary. Each rule was shown to fail
  on a mutated golden in a disposable copy, and the control with the real sentence passes.
- **Selftest** — `dotnet run --project src/UpgradeAuthority -- selftest`: 242 cases, 0 failures
  (236 before this round; the six of this round among them). `node tools/validate-fixtures.mjs`
  passes over all 43 fixtures and the worked example.
- **No new compiler warnings** — 36 unique before this round, 36 after.

### 21.6 Open decisions

- **Fail-closed is an operational change.** Until a corrected extractor exists, a repository whose
  only evidence of a reference is a project-file row reads `unknown` where it used to read
  `affected`. There is no flag to trust unqualified rows.
- **An unqualified producer does not gate a wave.** In `F-registry` the repository that produces
  `Contoso.Core` is now `unknown`, is no longer scheduled ahead of its consumers, and the
  remaining wave still reads `ready`. Whether a repository that produces a package on an affected
  path should make the wave `conditional` is a planner decision and is not made here.
- **Plans do not distinguish `corroborated` from `declared`.** Both establish membership and read
  the same in `plan.v1` and on a `declared` edge; the difference is visible in the evidence file
  alone.
- **TraceMap #1026 decides the corrected fact shape.** ua needs, per row, an unambiguous
  statement that the scanner stated the operation and the row is a reference declaration, tied to
  the extractor version that is able to say so; and it needs modification sites kept apart from
  consumer facts, so that a build older than this rule cannot read an `Update` as a consumer.

## 22. Integration record — one path for the two remediations

Added 2026-12-19. Two remediation lines had grown apart above `trial/hardening-logging`
(`c2185ac`): the graph work and, on top of it, declaration eligibility (`trial/dependency-graph`
`3839b26`, then `trial/declaration-eligibility` `1ba7a3b`), and the consumer rule for .NET
Framework consumers (`trial/legacy-tfm-compat`, `82a9b67`, two commits). They answer different
questions — whether a row establishes membership (§21), and which package versions a consumer
framework can run (`docs/UPGRADE-PLAN-DESIGN.md`, *The consumer rule*) — so both are kept.

**The merge.** An ordinary merge of `trial/legacy-tfm-compat` into `trial/declaration-eligibility`
(`bdabbb00`), made on an isolated integration branch; no other branch was moved and nothing was
published. One conflict, in `Program.cs` alone: both lines add selftest cases before the summary
line. It is resolved as a pure union — over `1ba7a3b` the merge adds exactly the 510 lines the
legacy branch added, in order, and removes none; over `82a9b67` it adds exactly what the graph and
the eligibility line adds. `README.md`, `debug.md`, `docs/UPGRADE-PLAN-DESIGN.md`,
`CompatCache.cs` and `Upgrade.cs` merged cleanly. No planner rule, schema, fixture or golden
changed: the fixture tree is byte-identical to `1ba7a3b`, and the 23 fixture directories neither
line touched are byte-identical to `c2185ac`.

**Each line green on its own, then together.**

| Tree | Selftest |
|---|---|
| `3839b26` — graph | 236 cases, 0 failures |
| `82a9b67` — consumer rule | 179 cases, 0 failures |
| `1ba7a3b` — eligibility | 242 cases, 0 failures |
| `bdabbb00` — the merge | 246 cases, 0 failures: every case of both lines, the four `legacy-tfm-*` cases beside the six of §21 |

**Each remediation is still red without its fix, on the merged tree.** With the consumer rule
removed (`CompatCache.cs` and `Upgrade.cs` as `1ba7a3b` has them), the four `legacy-tfm-*` cases
fail — 26 admissions, 47 resolutions, 37 update checks and 9 groups wrong — and the other 242
cases pass. With the eligibility fix absent (the engine of `3839b26` plus the consumer rule, the
merged tests kept), the six cases of §21 fail with the same counts as on the untouched engine
(17, 10, 4, 14, 8 and 16), the four `legacy-tfm-*` cases pass, and `gap-scope` and `drift-golden`
fail as in §21.5.

**Paired end to end, from real scan evidence.** A fresh estate of fifteen synthetic repositories
was scanned with the pinned extractor (`project-file/0.4.2`) and run through ingest, plan, graph,
apply and drift, first with `3839b26` and then with the merge. With `3839b26` an orphan `Update`
reads `affected`, carries a `declared` edge and is edited; a versionless orphan activates and
edits the central pin; an orphan `Update` with a `VersionOverride` yields two `declared-pin`
installations; and drift proposes a `1.1.0` candidate that only an unbacked row produces. With the
merge the six repositories that nothing corroborates read `unknown` with a named uncertainty
entry, emit no `declared` edge and are not edited; the six a resolved direct dependency
corroborates are classified and edited exactly as before; the transitive-only repository stays
`affected` through its lock row; the `VersionOverride` row and its central pin both survive as
diagnostics (an `unclassified` row and a coverage note); and the `1.1.0` candidate is gone. For the
consumer rule the same estate went through the compat cache, the estate view and the
per-repository plans, with `c2185ac` and then with the merge: `c2185ac` offers the `net472`
consumer `2.0.0` — a version that ships only `net8.0` — with one edit, where the merge reads
`current` at `1.0.0` with none and still moves the `net8.0` consumer to `2.0.0`.

**Graph determinism on the merge.** The 34 graph cases pass: every golden byte-equal with its
generator re-anchored, both digests verified, a second emission byte-identical, and every
permutation case holding one `semanticDigest`. Two emissions over the control estate are
byte-identical.


## 23. TraceMap #1026 and #1033 — the consumer side (provisional)

Added 2026-12-20 against TraceMap draft PR #1036 (head `b81ecebb` over `dev` `2a43954c`), which
implements #1026 (each project `PackageReference` row states its operation) and #1033 (package
identity is ecosystem-specific). **Provisional.** This section is keyed to a draft head, not to a
merged contract. The handoff notice authorizes no change to ua by itself, and nothing here adopts
the draft as final. When the contract merges, every statement below is requalified against that
revision: `Eligibility.StatedDeclaration` (`src/UpgradeAuthority/Models.cs`) — the one place that
names the extractor version and the two properties — is where ua learns it, and selftest case
`contract-1036`, whose rows carry the draft's own shape, is what a requalification runs first.
The two-review quorum has not reviewed this section.

The local trial also recognizes exactly `project-file/0.5.1` for declaration operations.
TraceMap `200c0fb13` changed inferred producer eligibility, not the declaration
contract. This is not forward compatibility or a promotion of the scanner.
A missing or unsupported version, non-Include operation or missing declaration
qualifier cannot qualify a project reference on its own. Previously ingested
fixtures retain their recorded decisions; replay the original facts to reassess.

### 23.1 What each fact becomes

| From the scan | What ua writes |
|---|---|
| A project `PackageReference Include` the scan qualifies (`PackageReferenced`; `operation: Include`; `declarationEligibility: declared`; `project-file/0.5.0` or `project-file/0.5.1`) | `declared`. `projects` is the **owning project** (`projectPath`); `path` is the **site** (`evidence.filePath`), which may be `Directory.Build.props` or another imported file. One row per owning project at a shared site. |
| Any other operation (`NuGetPackageOperation`: an `Update` of nothing, a `Remove`, a guarded or conditional site, a removed or unresolvable one) | a row with `eligibility: unqualified`, carrying `operation`, `operationReason` and `guards`. Audit and edit-site evidence; never a consumer; never dropped — the repository's coverage names it |
| `dependencyScope` (`runtime` before the draft, `unknown` in it) | not read. ua has never decided membership from it |
| `effectiveVersionStatus`, `editAuthority` | not read. The site a project resolves through is derived here (§23.3), not taken from the scan |
| `AnalysisGap` (`nuget-declaration-<reason>`) | a coverage gap of the repository |
| `CentralPackageVersionDeclared`, lockfile, `deps.json`, `packages.config`, producer and structure facts | as before (§13) |
| a row of another ecosystem | skipped with a named gap, as before — V0 evidence is NuGet only |

**Identity is ecosystem-specific.** ua does not implement Python or Maven identity; it refuses to
cross ecosystems. A `package-delta.v1` change that names an ecosystem other than NuGet is
**refused by the plan, by name**. The `ecosystem` member was never read before: a Python package
that shared a name with a NuGet package planned, and would have applied, the NuGet wave
(measured: 16 NuGet edits in 16 repositories on draft scans, 24 in 20 on pinned scans). Within
NuGet two names are the same package
when they differ only in case; punctuation is never dropped (measured: a change to `A.B` edits
`a.b` and leaves `AB`, `A-B` and `A_B` where they are).

### 23.2 Corroboration is per project, target and revision (corrects §21.2)

§21.2 first said that a resolved direct dependency *of the same repository* corroborates a row.
It must be the same **project**: a lock file beside one project proves nothing about an `Update`
in a sibling. A resolved **direct** dependency corroborates a row when

- the lock file speaks for the row's owning project — the project inventoried nearest at or above
  the lock file's own directory;
- its target framework is one that project declares;
- its revision is the row's, when both are known.

A declared reference of the same project corroborates that project's other rows for the package.
A transitive resolution is still exposure, not corroboration. A lock file ua cannot place — no
project inventoried there, or more than one — restricts nothing, as before.

### 23.3 Edit ownership — the site a project's resolution goes through

**Superseded 2026-12-20 by §27.** The order below was ua's guess from the rows — the first central
pin, else path then line — and the committed engine edited sites that moved no resolved version.
For every consumer, which site a project resolves a package through is now read from the verified
checkout or refused by name (§27). This subsection stays as the record of what the draft said.

Membership and edit site are decided separately. A repository can be a consumer on a lock row
and on a stated declaration, and still hold no site ua will edit.

A project resolves a package through **one** site: the last operation in its evaluation that sets
a version. For each project that holds a reference, `ua apply` edits that site and no other, in
this order:

1. a stated `Update` that sets a `VersionOverride`;
2. a stated `Update` that sets a `Version`;
3. the reference's own `VersionOverride`;
4. the reference's own `Version`;
5. else the central pin — which the manifest marks shared.

Every other site of that package is kept and named — `not edited: <site> — superseded for
<project> by <site>` — because an edit there changes no resolved version. A stated `Update` is a
candidate only for a project that holds a reference for the same package: an `Update` of nothing
is not an edit site.

For a row whose operation no scan states — every extractor before `project-file/0.5.0` — the
**checkout** decides when one is given:

- an `Include` is a declaration. It is refused only when a later `Update` in the same file sets
  its version and the scan holds no row for that line: the evidence is stale, *rescan*.
- an `Update` is edited only over a base declaration ua can find — an `Include` earlier in the
  same project file, or in the `Directory.Build.props` that project imports. Anything else is
  refused and named: *Update of a package this project does not declare*.
- a project that imports other files is not guessed at: *cannot be established*.

Every unit of a repository names the operations the scan holds for audit only — `audit only,
never consumer evidence: <site> <operation> (<reason>)` — marking the one that is a project's
version site. When every candidate site is refused, the unit says so: `no edit for <package> in
<repo>: every candidate site is …`.

### 23.4 Two snapshots of one repository

A historical snapshot and a new snapshot of one repository may be ingested together. A site both
describe is **one row**, whichever directory was read first: the row that states more is kept — a
scan that names the operation outranks one that cannot, then `declared`, then `corroborated`. A
superseded row leaves nothing behind, not a coverage gap: the unqualified and audit-only
diagnostics are written from the rows that survived. Scan files are never rewritten. A site only
the historical scan reports keeps its row and its own diagnostic (measured: one composite list the
pinned extractor read as one package, one hashed version).

### 23.5 Measured before/after

Synthetic estate, 39 repositories, seven changes (five NuGet, one Python, one Maven), each
repository scanned twice — with the pinned `project-file/0.4.2` and with the draft — and read
four ways: pinned only, draft only, both snapshots together, and a repository-level mix. Before =
the integration tip (`4bb7d3f`); after = this build. Every run left both scan sets byte-identical.

| Evidence read | Before: rows / `declared` edges | After: rows / `declared` edges |
|---|---|---|
| pinned only | 53 rows — 41 `corroborated`, 12 `unqualified` / 50 | 53 rows — 37 `corroborated`, 16 `unqualified` / 46. Exactly four rows move, each `corroborated` → `unqualified`: a sibling's `Update`, an `Update` over another framework's lock row, an `Update` in a project that receives the package through a project reference, and a sibling with no lock row of its own |
| draft only | 44 rows — 37 `corroborated`, 7 `unqualified` / 47 | 64 rows — 45 `declared`, 19 `unqualified` / 55 |
| both snapshots | 64 rows — 52 `corroborated`, 12 `unqualified` / 62 | 66 rows — 45 `declared`, 20 `unqualified`, 1 `corroborated` / 56. The new snapshot's word governs every site it reports; the one `corroborated` row is the hashed version only the historical scan reports |

Before this build, on draft scans, ua could not read the draft extractor at all: its stated
`Include` read `corroborated` or `unqualified`, and its operation rows — which are no longer
`PackageReferenced` — were skipped. What that cost, and what it costs now (MSBuild evaluation and
a real `dotnet restore` on each edited repository decide, never ua):

| Draft scan, repository | Before | After |
|---|---|---|
| a real `Include`, no lock file (`lib-mid`, `id-dot`, `id-case`) | `unknown`, no edit | `affected` at the declared rung; the `Include` is edited and the project resolves the new version |
| `Include` 1.0.0 beside `Update` 1.1.0 | edits the `Include`; MSBuild still resolves 1.1.0 — reported as done, nothing moved | edits the `Update` only; names the `Include` as superseded; resolves 2.0.0 |
| an imported `Include` and an `Update` in project A | edits the shared declaration only: B moves, A stays on 1.1.0 | edits both; A and B resolve 2.0.0 |
| a `VersionOverride` on an `Update` over a central pin | edits the pin; the project resolves 9.9.9 before and after | no edit: already at or above the target |
| a sibling's orphan `Update` | edits the sibling's file | edits project A only; the sibling's site is named as audit-only |
| an `Update` with a lock row for another framework, a conditional `Update`, a stale lock row | each edited | each refused and named |
| a guarded, a per-target and an asset-filtered `Include` | edited — ua could not see the guard | not edited; named as audit-only; the repository stays a consumer on its own lock row |
| a Python change that shares a NuGet name | the NuGet wave, 16 edits | refused by name |
| an `Update`, a `Remove` | no row at all | an `unqualified` row naming the operation |

On pinned scans the behavior changes in exactly the ways §23.2 and §23.3 say: the four rows
above, and nine edits withdrawn in eight repositories — six at an `Update` ua had no reason to
edit, two at a central pin that a `VersionOverride` already outranked, one at an `Include` that a
later `Update` supersedes — while fifteen other sites are edited as before.

The judge agreed everywhere but two places. After this build, on draft scans, all 42
project-and-framework outcomes across the 31 edited repositories are right: 33 move to the new
version, 2 are already above it on an override and are left alone, 7 do not consume the package
and are not edited. On pinned scans (27 edited repositories, 39 outcomes) 27 move, 2 are left
alone on an override, 8 that do not consume are not edited, and two are not right:

- a project whose declaration sits in an imported file. The pinned extractor reports no row for
  it, so ua edits the site it can see and says nothing about the project it cannot — which still
  resolves the old version. The integration tip has the same hole; the draft extractor closes it
  for every new scan (§23.7).
- a property-guarded `Include` with a lock row behind it. The pinned scan does not carry the
  guard, so ua edits the declaration — a line MSBuild does not evaluate under the default build.
  With the draft scan the same site is audit-only and is not edited.

Plans and waves moved where a stated declaration made a repository classifiable. `lib-mid`
produces `Example.Toolkit` and consumes `Example.Widget` through a stated `Include`; it read
`unknown` and sat in no wave, and now reads `affected` and joins the second wave. One repository
moved after it: `svc-delta` consumes `Example.Toolkit` and was scheduled in the same wave as
`lib-mid`; it is now in the next wave, after the library it consumes has been republished. A
change to `A.B` now reaches the four repositories of its release unit (`unknown` → `affected`);
the two that declare it are edited, and their similarly named packages are not touched. On
pinned scans, for a change unrelated to the four rows that moved, those four repositories read
`unknown` where they read `not-affected`: their coverage now carries a gap, and coverage is per
repository (§23.7).

Graph unknowns on draft scans: `scan-coverage` 26 → 20, `declaration-unqualified` 6 → 17 (every
audit-only operation is now a visible unknown rather than a skipped fact), `producer-unknown`
1 → 2 (a declared package that no producer evidence names is now visible).

### 23.6 Questions for the producer — asked, not assumed

1. **The gap for an audit-only operation is per repository and names no package.** Every
   repository holding any such operation reads coverage `gaps`, so ua classifies it `unknown` for
   every change. Measured: moving from pinned scans to draft scans, 14 repositories read `unknown`
   for a package they do not reference, and this build does not change that. Can the gap name the
   package and the site, or carry a scope, so that a consumer can keep it to what it touches?
2. **A guarded or conditional `Include` is never a declaration — including an ordinary
   per-target-framework reference.** The repository stays a consumer through its own lock row and
   has no edit site. Is that the intended reading, and should `guards` tell a target-framework
   condition from a property or configuration condition?
3. **`effectiveVersionStatus` and `editAuthority` are `unknown` on every row.** ua derives the
   edit site itself and ignores both. If the producer intends to state them, ua's derivation
   should defer to the scan; if not, the members can be dropped from the consumer's point of view.
4. **The PR is a draft in the handoff and `isDraft: false` in the GitHub API** (open, mergeable).
   Which revision is the one to requalify against?

### 23.7 Open on the ua side

- **Coverage is per repository.** An unqualified row or an audit-only operation for one package
   makes the repository `unknown` for every other package too (§23.5). Narrowing that needs a
   package-scoped coverage record — a contract change, for the two-review quorum.
- **A declaration in an imported file is invisible on pinned scans, and ua does not name it.** A
   project with a direct lock row and no declaration row of its own should be reported as *not
  edited, no site* instead of silently left behind. Not implemented here.
- **On pinned scans ua cannot see a guard.** A property-guarded `Include` with a lock row behind
  it is edited at its declaration although the default build does not evaluate it (§23.5). ua
  does not evaluate conditions, and a per-target-framework reference is a legitimate edit, so
  the line is not refused; the draft scan makes the same site audit-only.
- **Without a checkout there is no way to tell an `Include` from an `Update` on a pinned scan.**
   `BuildManifest` is also used by `ua update` without `--apply`, the push path and the task
   packet, which pass no checkout: there an unstated row is still an edit site, as before. With a
   checkout the rule follows the project file and its `Directory.Build.props` only; any other
  import is refused as *cannot be established*.
- **Wording still ahead of the evidence in three places.** A plan reason says *direct reference*
  and the graph emits a `declared` edge for a `corroborated` site (§21.6); the no-edit note for a
  repository whose only declaration is guarded says *exposure is transitive or the constraint is
  not an exact pin* — the audit-only note after it carries the real reason; and a project held at
  a version by a `VersionOverride` is reported as *pins <package> at <version>*.

### 23.8 How it was proven

- **The producer side was read and run, not modified.** The draft PR head was built from a
  tarball copy; the estate was scanned with it and with the pinned extractor. No TraceMap file,
  clone or branch was touched.
- **Red first.** Against the integration tip's ingest, planner and apply, with this round's tests
  in place, four cases fail — `declaration-eligibility-ingest`, `-apply`, `-graph` and
  `contract-1036` — and 243 pass. The two-snapshot assertions were then written before their fix
  and failed against the ingest as it stood (historical snapshot read first: `corroborated`, no
  operation stated; 246 pass, 1 fail).
- **Selftest** — `dotnet run --project src/UpgradeAuthority -- selftest`: 247 cases, 0 failures
  (one new). No golden moved in the committed corpus. `node tools/validate-fixtures.mjs` passes
  over all 43 fixtures and the worked example; `bash tools/check-public-clean.sh` passes.
- **No new compiler warnings** — 36 unique before this round, 36 after.
- **Independent judge.** Every edited repository was copied, ua's own patches applied, and MSBuild
  (`-getItem:PackageReference`, per target framework) and a real `dotnet restore` against a local
  feed asked what each project references and resolves — the lock files removed first, because
  they are evidence under test. Draft scans: 42 outcomes, none wrong. Pinned scans: 39 outcomes,
  the two named in §23.5.
- **Snapshots immutable.** Both scan sets were checksummed before and after every run: identical
  each time.

## 24. The checkout — bound first, read through one boundary

Added 2026-12-20 from the two independent reviews of `4bb7d3f..2e05fbb`. They found that `ua apply
--repo` joined paths taken from evidence onto the checkout and read them before it had shown the
checkout to be the repository the evidence describes — the later containment check was the only
one — and that a file the checkout did not hold counted as established. The rule that replaces
that: **a checkout is bound before anything in it is read, every read goes through one contained
reader, and a file the reader cannot vouch for is never established.** The reader is
`src/UpgradeAuthority/Checkout.cs`. This round covers `ua apply --repo`; the other consumers of
edit derivation — and one rule for all of them — are §26. The two-review quorum has not reviewed
this section.

### 24.1 Binding

A checkout binds to the evidence when all three hold. Until they do nothing in it is read, no edit
is derived, and apply exits 6 naming the reason and every candidate site.

1. **Repository.** The checkout is a repository whose `origin` names one repository in the
   evidence — by host and path where the evidence has both (`https://host/owner/name` and
   `user@host:owner/name` are the same), else by name, and only when exactly one evidence
   repository carries that name. No match, or two candidates, never binds.
2. **Revision.** HEAD is the revision the repository's evidence names, and the evidence names
   exactly one. A repository whose rows carry two revisions (two snapshots in one ingest) binds to
   neither.
3. **Content.** No file an edit is decided from differs from HEAD — modified, staged, deleted or
   renamed, untracked, or ignored by a rule of its own: `*.csproj`, `*.vbproj`, `*.fsproj`,
   `*.props`, `*.targets`, `*.nuspec`, `global.json`, `nuget.config`, `packages.config`,
   `packages.lock.json`, anywhere except under `bin/` or `obj/`. And every file the edit decision
   reads is shown, file by file, to be part of HEAD and equal to it.

A directory that is part of a repository rather than the repository itself does not bind.

**Without Git.** An exported tree binds through a descriptor, `.ua-snapshot.json` at its root.
Resolve the checkout root and Git top level component by component, following
link targets before parent steps and remaining components. Refuse unresolved
chains (including more than 40 hops) rather than using a lexical fallback.
On Windows require a complete drive, UNC server and share, or device-prefixed
drive, UNC share or volume GUID before processing a suffix. Parsed server and
share names cannot contain C0 controls or separators. Volume GUIDs require
the unpadded braced, hyphenated form (hex case is immaterial). A single leading
separator on a relative link inherits its parent's current volume. Do not
infer equivalence between device-prefixed paths and ordinary Git paths.
Check snapshot ancestry at the resolved root. Inside that boundary a link
target containing a parent step is still refused.
A Git marker (including a worktree file or dangling link) at the root requires Git
verification instead. A descriptor below a Git root does not bind. Git path checks
use exact spelling: a case-only mismatch can refuse even on case-insensitive storage.
A link below the checkout containing a parent step is refused before normalization:
a lexical shortcut could conceal a linked directory.
A standalone descriptor provides internal consistency for advisory patch generation, not
independent proof of provenance. It cannot authorize a write to the snapshot. Example:

```json
{"schemaVersion":"ua-snapshot.v0","repo":"<as the evidence names the repository>","commitSha":"<the revision its evidence names>",
 "immutable":true,"files":{"<repository-relative path>":"<sha256 of the file>"}}
```

`files` lists every file of the tree. The tree is then read only through that list — a file it
does not list is not part of the tree; a file whose digest differs is not the revision's file —
and is never written to. The descriptor is the exporter's statement, as `.git` is the cloner's:
ua verifies every read against it and has no second source for the descriptor itself (§24.6).
Links are never followed and never listed.

### 24.2 The reader

One object per run, created only by binding. A path from evidence reaches the filesystem only
through it:

- It must be repository-relative and normalized — not empty, absolute, a drive or a stream; no
  parent or current-directory segment; no segment a filesystem would spell differently; no
  control character. Either separator is a separator.
- Every component's link is resolved top-down from the checkout root. The moment a link leaves the
  checkout the walk stops, and nothing beyond it is probed.
- A file that is outside, missing, unlisted, or not the revision's comes back as *not read* with
  the reason — never as text, never as absent-and-fine.
- It is the only way a file is written.

On a case-insensitive filesystem (Windows, default macOS) two spellings of one name are one file,
as the filesystem says.

### 24.3 What a site comes to in `ua apply --repo`

| The checkout | What apply does |
|---|---|
| bound | as before: sites are decided from it, each edit is verified against it, patches are written |
| not bound | exit 6, `checkout not verified — <reason>; no edit is derived`, every candidate site listed as advisory, nothing written |
| bound, a site's file not read | exit 6, `stale evidence: <site> — <reason> — refused`, nothing written |
| bound, the file read, the operation modifies nothing | a named non-edit (`no-edit-site`), exit 0 — as in §23.3 |

A reader belongs to one repository. Another repository's sites are never looked up in it: since
§26 that repository has no verified checkout in the run, so its unit is advisory and names its
candidate sites. (The refusal of a manifest that carries edits for two repositories against one
checkout is kept as a guard; a bound manifest cannot produce one.)

### 24.4 What did not change

- `ua apply` without `--repo` derived its manifest from evidence alone when this section was
  written. It no longer does: §26 — no verified checkout, no edit.
- Edit ownership (§23.3) is unchanged in this round: which site a project's resolution goes
  through is still read from the project file and its `Directory.Build.props` only.
- The apply manifest (`apply.v1`) carries no new member. An unverifiable checkout is reported on
  stderr and by exit code; a structured form is a contract change (§24.6).

### 24.5 How it was proven

- **Red first.** The five end-to-end cases were run against the unmodified engine of `2e05fbb`
  with this round's tests in place: all five fail — 5, 4, 4, 2 and 24 checks wrong — and the 247
  existing cases pass. On the new engine all 260 pass.
- **Zero reads, counted.** The reader is driven over a real tree through a filesystem that counts
  every call: 26 refused spellings of a path cost no call at all; a link that leads out — a
  directory, a file, a chain through one inside — is refused with no content call; a missing file
  and a directory are never read.
- **Binding, scripted.** A scripted git answers each command: a clean checkout at the evidence's
  revision binds; seven wrong answers and fourteen kinds of local change are refused by name with
  no content read before binding; a file is read only when git says it is part of HEAD and equal
  to it.
- **Real git.** A bare repository and a clone: at the evidence's revision it edits; a moved HEAD,
  a modified, staged, untracked and ignored project file, an origin that names another repository
  and no origin each refuse by name and write nothing; a file the scanner saw that HEAD does not
  hold is refused.
- **The suite's own checkouts.** The apply cases used plain directories. Each now carries a
  snapshot descriptor, so it binds the way this section says — and the two cases that pin a
  typed refusal for an escaping path do so against a bound checkout.

### 24.6 Open

- **The other consumers of edit derivation** (`ua push`, `ua update`, the task packet, and `ua
  apply` without `--repo`) were not bound when this section was written. They are: §26.
- **No command writes a snapshot descriptor.** The format is in §24.1 and is what the selftest
  writes; an exporter can produce it. Whether ua should write it — and whether a descriptor needs
  an anchor ua can check against something outside the tree — is for the two-review quorum.
- **Which repository an origin names is as tight as the evidence.** Evidence that names a
  repository by name alone binds any origin of that name at the evidence's revision.
- **An ignored directory as a whole is not walked.** An ignored project file inside one is caught
  when it is read (it is not part of HEAD), not by the status check.
- **The boundary is stated for `apply` only.** `scan-estate` and the compat cache read checkouts
  through their own code and are not part of this section.

## 25. Evidence intake — NuGet rows only, each qualified by evidence of its own revision, project and target

Added 2026-12-20 from the two independent reviews of `4bb7d3f..2e05fbb`. They found that ingest
read a row's ecosystem in two of its loops only, so a lock row labelled with another ecosystem
qualified a NuGet row and reached the lock rows; that a lock row qualified a reference row taken at
another revision, for another target, or in a project it could not be named for; and that two
snapshots of a repository collapsed into one row across revisions. Three rules replace that. They
tighten §21.2 and §23.2, which say *same repository* and *same revision* more loosely than ua now
reads them. The two-review quorum has not reviewed this section.

### 25.1 Which rows ua reads

Decided once, before any index is built from a row (`Ingest.ReadsAsNuGet`).

- A package row is NuGet's when it says so (`ecosystem` or `packageManager` is `nuget`). When it
  names another ecosystem it is not read — whatever its package name, its manifest kind or its
  extractor. When it names no ecosystem it is NuGet's only by naming a NuGet manifest: `csproj`,
  `vbproj`, `fsproj`, `packages.config`, `packages.lock.json`, `deps.json`,
  `Directory.Packages.props`.
- The rule covers every index: consumer rows, lock rows, central pins, and the declared references
  and resolutions that qualify other rows. A structural row — a project, a target, a solution — is
  read unless it names another ecosystem.
- A row not read qualifies nothing, owns nothing, pins nothing. It is counted: one coverage gap per
  repository, by ecosystem and by what the row is, and one note on stderr for the run.

Producer rows (`PackageProduced`) keep their own rule, which already refuses another ecosystem by
name: a CI workflow that packs is not a NuGet manifest, and is not a row this section is about.

### 25.2 What qualifies a reference row the scan could not name the operation of

A row the scan does not state is consumer evidence only when something independent establishes
membership (§21.2). What counts as *that something* is now four conditions, all of which must be
known — none may be merely unknown:

**A resolved direct dependency** (`packages.lock.json`, or `deps.json` build output):

1. the revision of the lock row and of the reference row are both stated, and equal;
2. the lock file's project is one project: exactly one NuGet project a scan declares where the lock
   file sits — NuGet writes it beside its project — or, for build output, exactly one at the nearest
   directory above it. None, or two, names no project;
3. the lock row is for a target that project declares;
4. when the reference row names a target, the lock row is for that target.

**A declared reference of the same project** (§21.2's second source): both taken at one stated
revision, and the declaration unconditional or for the row's own target.

**A central pin** feeds only a reference taken at the revision the pin was taken at.

When a resolved direct row exists for the row's package and the row is still not qualified, the
repository's coverage says which condition failed and how many rows: *revision unknown or
different*, *owner not established*, *target not applicable*.

### 25.3 One site, several source rows

A site is a package at a path and line, for one owning project, with one constraint source and
constraint — **at one revision and for one target** (`Eligibility.SiteOf`). On disk, only an exact
duplicate collapses: two rows of one site that say the same thing are one statement. Everything
else stays:

- a snapshot at another revision — another site, never merged with the first;
- a row for another target at the same line — another site;
- an older extractor's row beside a newer one's, at one revision and target — two source rows.

What every reader sees is one row per site: the row that states more at that site
(`Eligibility.StrongestPerSite` — a scan that names the operation outranks one that cannot, then
the stronger eligibility; a tie never depends on file order). The engine holds every row as ingested
and derives that view when it loads; the ingest's diagnostics and `Eligibility.ConsumerFacts` use
the same function. The stronger row decides the site whichever list it arrived in, so a newer scan
that states *Update* for a site an older scan corroborated makes that site an operation row.

### 25.4 A repository taken at more than one revision

When the rows of one repository were taken at more than one revision, nothing says which revision's
rows describe it now. By default ua does not plan across revisions:

- ingest keeps every row and writes one coverage gap naming the revisions and the rows taken at each;
- the plan classifies the repository `unknown`, schedules it in no wave, and carries a gap
  `<repo> revision` that names the revisions and the fix — *ingest one snapshot*;
- its rows, and its lock rows — which state no revision of their own — are read by nothing: not
  classified, not drawn as edges, not edited;
- `ua apply --repo` refuses to bind a checkout to it (§24.1).

A producer stands on its sidecar, not on its rows, and is still scheduled.

### 25.5 What it withdraws — measured

- **The synthetic estate, 39 repositories, real scans, four scan sets.** Pinned scans: 62 rows (37
  corroborated, 16 unqualified, 9 derived) before and after. Draft scans: 74 rows before and after.
  Both scans of every repository in one ingest: 76 rows on disk before, 127 after — the older scan's
  rows now stay as source rows. A repository-level mix of the two extractors: unchanged. In every set
  the plans, the graph edges and the coverage records are the same as the preserved runs.
  **No classification moved.**
- **What the stricter rule adds there:** on the pinned set, four reference rows sit beside a resolved
  direct row and stay unqualified for a named reason — three are a row in a project with no lock file
  of its own, beside a sibling project's lock file; one is a row whose lock row is for a target the
  project does not declare. They were unqualified before too; the reason is new.
- **The committed corpus:** no golden moved.
- **The selftest's own scans** were minimal, and some leaned on what ua used to assume. They now
  carry what a real scan carries: the project and the target behind a lock row (`app-include-locked`,
  `app-include-update-locked`, `t-sibling`, both snapshots of `t-twice-op`, the stub scanner), and —
  where a test appended rows to a scan — the revision of the snapshot they join and a project that
  scan declares (`gap-scope`, `pkgcase-t10-fold`, `pkgcase-n4-honesty`).

### 25.6 Open

- **A row states its source only by what it says.** Rows carry no scan id or extractor: two rows of
  one site that say the same thing are one statement, and which scan said it is not on disk. A
  source member on each row is a change to the evidence file — for the two-review quorum, with the
  proposal of §24.6.
- **Lock rows state no revision.** Two snapshots of one lock file give one row when identical and a
  typed refusal when they differ; which revision the row describes is not recorded.
  At ingest, withhold the repository's lock rows from v2 when multiple revisions are
  observed, including a second revision seen only on a lock, or when known and unknown
  revisions occur together. Re-ingest historical inputs
  to get this protection. The original scans remain the source for comparison.
- **`ua update` reads the evidence file itself.** It takes one row per site now, but for a repository
  taken at several revisions it still sees a row per revision. It is bound and given one rule with
  apply, push and the task packet in the next round.
- **The graph counts the revision gap as scan coverage.** It emits no unknown of its own for a
  repository taken at several revisions; a named kind is a schema change.
- **The four conditions are read from what the scan declares.** A scan that declares no project, or
  no target, beside a lock file leaves every row of that package unqualified until it does.

### 25.7 How it was proven

- **Red first.** The three cases were run against the engine of `af0d0fe` with this round's tests in
  place: `ingest-ecosystem` fails with 9 checks wrong, `ingest-corroboration` with 15,
  `ingest-rows` at its first assertion; the tightened two-snapshot assertions of `contract-1036`
  fail with 4. The other 259 cases pass. On the new engine all 263 pass.
- **Both orders.** Every two-snapshot scenario is ingested with either directory first.
- **Foreign evidence with a NuGet name.** A row carrying a NuGet package name, labelled with another
  ecosystem, as a lock row, a declared reference, a central pin and a declared project: it qualifies
  no row, reaches no lock rows, emits no pin and owns no lock file.
- **Ambiguous ownership.** No project where the lock file sits; two; the lock file in the project's
  parent directory; a project the scan declares with no target; a lock row with no target; a lock
  row for a target the project does not declare; a lock row for a target other than the row's own.
  Each leaves the row unqualified and names the condition. Controls: one declared project with one
  declared target beside its lock file; a lock row for one of several declared targets; build output
  under the project's tree.
- **The estate.** Each scan set was run through the whole chain under a new label and compared with
  the preserved runs: rows, plans, edges and coverage identical (§25.5). Both scan sets were
  checksummed before and after: unchanged.

## 26. One rule for every consumer of edit derivation — no verified checkout, no edit

Added 2026-12-20. §24 bound the checkout for `ua apply --repo` and left the other consumers for
later. They were not consistent with it, or with each other: `ua apply` without `--repo`, `ua
update`, `ua push` and the task packet derived edits from evidence with no checkout at all, and
`ua update --apply` wrote them through file handling of its own. The discrepancy that showed it,
reproduced before anything changed: an orphan `Update` — a project that never references the
package — whose row a lock file corroborates (§21). `ua apply --repo` refused the site; `ua apply`
without `--repo` listed it as an edit, `ua update` planned it, and `ua update --apply` rewrote the
line. The rule that replaces that: **a site is an edit for any consumer only when a checkout
verified for its repository at the evidence revision establishes it. Without one nothing is an
edit; the candidate sites are named as advisory, with the reason there is no checkout.** One
function decides — `Apply.DecideSites` — and every consumer reads its answer. The two-review
quorum has not reviewed this section.

### 26.1 The rule

A site of package P in repository R is an edit towards version T when all four hold:

1. **Evidence.** Its row is consumer evidence (§21) carrying an exact version at a located line,
   and the version is below T. "Below" is each surface's own standing comparison, unchanged:
   `ua apply` compares numeric cores; `ua update` compares exact versions by semver.
2. **Ownership.** It is the site its project's resolution goes through — which element sets the
   version in effect, read from the verified checkout (§27). At the time of this section that was
   still §23.3's order from the rows.
3. **Checkout.** A checkout is verified for R (§24.1) — the repository its origin names, at the
   revision the evidence names, with nothing an edit is decided from changed since.
4. **Establishment.** That checkout establishes the site:
   - its file is read through the one reader (§24.2);
   - where the scan states the operation, the checkout states the same one at the evidence line —
     a contradiction is refused and asks for a rescan;
   - an evidence row stands at that element's line with that kind and that version (§27.4);
   - the site verifier finds exactly one occurrence of the version, in an element naming the
     package, in the evidence window.

   (When this section was written the second bullet read the operation off the line, as §24.3
   says; §27 replaced that with the element that sets the version in effect.)

Otherwise the site is one of three things, and none of them is an edit. Each carries its reason.

| State | When | Says |
|---|---|---|
| `advisory` | there is no verified checkout for R in the run | why: none was given, the binding failed (and how), or the run verified another repository's |
| `refused` | a verified checkout does not establish the site | which condition failed, for that site |
| `kept` | another site of the same project is the one its resolution goes through | which site supersedes it |

A site whose version is at or above T, or not comparable, is not a candidate at all; the notes
that name it (N3, N4) are as before.

### 26.2 What each consumer does

| Consumer | With a verified checkout | Without one |
|---|---|---|
| `ua apply` (no `--repo`) | never has one | every unit with a candidate site is `no-edit-site`; its note is `advisory — no verified checkout for <repo>, no edit is derived (<why>) · candidate sites: <site> <version>; …`. A unit with no candidate keeps the note its evidence earns (N1, N3, N4) |
| `ua apply --repo` | edits, patches — §24.3 | exit 6, every candidate site on stderr — §24.3 |
| `ua update` (plan) | `edits[]` is exactly what execution would write; refused and kept sites are named in the package row's `note` | a plan is still written: `edits` is empty, the row's `note` is the advisory with the reason; one stderr note per repository |
| `ua update --apply` | decides, then binds the checkout again and re-reads every file an edit sits in before the first write; any difference refuses the whole write | exit 6 (`checkout not verified — <why>; no edit is derived`), no report, nothing written |
| `ua update --all-max` | per repository, as above | plan: a plan per repository and one stderr note counting the advisory ones; `--apply`: a receipt per repository — `checkout not verified — <why>; nothing written`, or `no checkout under <root>` |
| `ua push` | the base branch's commit is bound and read; dry-run and execution derive the same edits; execution binds its worktree again before it patches | without `--repo`: an advisory dry-run report (no edit, the candidate sites in `observed`). With `--repo` and a base at another revision, or an origin naming another repository: exit 6, nothing created |
| `ua export-packet` | never has one | the wave's candidate sites ride `expectedEvidence` as advisory lines — one line for a unit with few, one per site for a unit with many (the contract caps a string at 1024 characters) |

Five things worth stating plainly:

- **`ua push` reads a commit, not a working tree.** The edits are derived from the tree execution
  would commit on top of — the `--base` branch's commit — read through git's object database
  (`CheckoutBinding.BindCommit`), bound like a checkout: the origin names the repository, the
  commit is the revision the evidence names. So a dry-run derives exactly what execution commits,
  whatever branch the checkout is on and whatever is uncommitted in it. Execution then creates
  the worktree as before and binds it before patching — the commit's tree, read again.
- **`ua update`'s plan is its execution's promise.** Both run the same function on the same bound
  checkout, so the plan's `edits[]` is what execution writes. Execution's second binding is the
  revalidation: a file that changed in between refuses everything, and nothing is written.
- **A snapshot plans; it does not apply.** A tree bound through `.ua-snapshot.json` (§24.1) is
  immutable by its own statement: `ua update` plans against it and `--apply` refuses it.
- **After `--apply` the checkout is no longer the verified one.** It differs from the revision
  the evidence names. The next sweep refuses it — by name, per repository — until the change is
  committed and the repository rescanned, so that the evidence names the new commit.
- **One run policy per consumer, as each already had.** `ua apply` and `ua push` refuse the whole
  run when a site the checkout does not verify would have been an edit (exit 6, nothing written).
  `ua update` reports that site as refused and writes the others — its standing law that a
  refused edit does not fail the run. The decision is the same everywhere; the receipt differs.

### 26.3 What changed on the wire — the shapes did not

No member was added, removed or renamed in `apply.v1`, `repo-update.v0`, `push.v1` or the task
packet, and no `schemaVersion` moved. What changed is meaning:

- `edits` holds only actionable edits. A manifest written without a verified checkout has none.
- Candidates that are not edits ride the free-text `note` members that already existed: the
  `apply.v1` unit's `note`, the `repo-update.v0` package row's `note`, the `push.v1` report's
  `observed[].failure` (with `"wave": "*"`), and the packet's `expectedEvidence` lines.
- In `repo-update.v0`, `edits[]` with `--apply` lists only the edits that were written
  (`applied: true`). A site that could not be written is in the note, as refused.

That is why no version moved, and why it is not enough: a `note` is prose for a human, not a
contract a tool can read. The structured form is written up for the two reviews in
`docs/proposals/edit-derivation-structured-candidates.md` and is not implemented.

Two committed goldens moved, each from an edit to an advisory note: `F-case/golden/apply.v1.json`
(two edits → two advisory units) and `F13-apply-cpm-override/golden/push/dry-run.v1.json`
(`edits: 2` → `0`, one advisory observation). Both are checkout-less outputs.

### 26.4 What did not change

- Every note template (N1–N4). Which site a project's resolution goes through was left as it
  stood (§23.3) and is §27's subject.
- The upgrade-only policy and the two comparers.
- `ua update`'s statuses — `would-update`, `current`, `pin-above-ceiling`, `compat-blocked`,
  `tfm-unknown` and the rest — are computed from evidence and the compatibility cache as before;
  a plan with no checkout still reports them, because it reads the same inputs.
- Lockfiles are never edited. Redaction and sanitized output are as before.
- `scan-estate` and the compatibility cache read checkouts through their own code (§24.6).

### 26.5 How it was proven

- **Red first.** The first two cases — the orphan `Update`, and a checkout that cannot be
  verified — were run against the unmodified engine of `0e37c59` before any code changed: the 263
  existing cases pass, the new ones fail with 8 and 5 checks wrong. With all
  of this round's tests in place and only the members they name shimmed, the same engine fails 9
  cases: `one-rule-orphan-update` 13 checks, `one-rule-unverified-checkout` 22, `one-rule-push`
  6 — among them that the old push did not refuse a base at another revision. On the new engine
  all 267 pass.
- **The commit reader, counted.** A scripted git answers each command and remembers what it was
  asked. Eight refused spellings of a path cost no git call at all; a link entry, a submodule
  entry and an absent path are each asked of the tree's index alone and never read; a second read
  of one entry costs nothing; a write throws. A name that is not a commit, a base at another
  revision, an origin naming another repository, no origin, evidence naming no revision, a
  checkout that is part of a repository and one that is not there are each refused by name with
  the tree unread — and a name reaches git as one argument.
- **Real git, both writers.** `ua update --apply` writes exactly the derived edit into a clone at
  the evidence's revision and leaves the operator's tree otherwise as it was; a changed project
  file, a moved HEAD, a missing checkout and an immutable snapshot each yield no edit — the plan
  advisory with the reason, execution refused by name. `ua apply --repo` and `ua update` derive
  the same site from the same clone. `ua push`: a dry-run and an execution derive the same
  edits from the base commit and the commit on the wave branch carries exactly those; a base
  past the evidence's revision and an origin naming another repository refuse and leave no
  branch; a dry-run creates nothing. The PR path runs against an in-process loopback stub — no
  live push.
- **The packet.** A wave over three consumers lists no edit and names each repository's sites as
  advisory; a unit with 45 candidate sites puts each on its own line, none longer than the
  contract's 1024 characters.
- **The suite's own checkouts.** The cases that wrote through plain directories now use clones at
  a commit their rows state — the sweep, the legacy-TFM estate, and every push battery — so they
  exercise the binding this section states. A second sweep over the legacy estate receipts the
  seven checkouts the first one wrote into and verifies the two it did not touch.

### 26.6 Open

- **Structured candidates.** Advisory, refused and kept sites are prose in a `note` until the two
  reviews decide the shape (`docs/proposals/edit-derivation-structured-candidates.md`).
- **No command writes a snapshot descriptor**, and a descriptor has no anchor outside the tree
  (§24.6). A snapshot can be planned against but never applied to.
- **`ua update` now reads everything the engine reads.** A fixture with an input the engine
  rejects — a hand-written `lockfile-rows.v2.json` row without its `lockfile` key, for one — is
  refused by `ua update` too, where it used to read the package rows alone. Fixtures `ua ingest`
  writes are unaffected.
- **The commit reader reads text as UTF-8.** Bytes that are not text become replacements and fail
  the site verifier; a file is never edited on a misreading.
- **Evidence that names a repository by name alone** binds any origin of that name at the
  evidence's revision (§24.6).
- **Carried, unchanged:** rows carry no scan id or extractor version, lock rows carry no
  revision, and the graph has no named unknown for a repository taken at several revisions
  (§25.6). Each is in the proposal document.

## 27. Which site a project resolves a package through — read from the checkout, or refused by name

Added 2026-12-20. §26's second condition — "it is the site its project's resolution goes
through" — stood as §23.3 wrote it: the first central pin among the rows, and otherwise the rows in
path-then-line order. MSBuild does not decide that way. Against the committed engine, before
anything changed, each of these was reported as an edit and would have moved no resolved version:

- two declarations of the package in two imported files — the one that sorted last was edited,
  whatever order the project imports them in, and MSBuild keeps both items;
- a `VersionOverride` on the reference, then an ordinary `Update` that sets `Version` — the
  `Update` was edited; the item keeps both and restore asks for the override;
- a root `Directory.Packages.props` beside a nested one — the root's pin was edited; only the
  nearest file governs;
- an `Update` whose only declaration was conditional, removed later, or inside a `<Target>` — the
  `Update` was edited; there is no item for it to change.

The rule that replaces it: **a site is an edit only when it is the element that sets the version in
effect for a project, as the verified checkout shows it in MSBuild's evaluation order. Where ua
cannot read that from the files, the site is refused — naming the file, the line and the reason.**
ua reads; it does not evaluate: no property, condition or item function is ever computed. The
two-review quorum has not reviewed this section.

### 27.1 What is read, and in what order

For each project file of the verified checkout, and each package, ua reads four places in the order
MSBuild evaluates them:

1. **The nearest `Directory.Build.props`** at or above the project — imported before the project's
   own content. One file: MSBuild stops at the first it finds.
2. **The governing `Directory.Packages.props`** — likewise the nearest, and only that one.
3. **The project file**, in document order, following each `Import` where it stands when its path
   is a literal relative to the importing file (a leading `$(MSBuildThisFileDirectory)` names that
   same directory).
4. **The nearest Directory.Build.targets**, after the project. An ancestor participates only
   through an explicit import. The earlier root-first rule selected inert sites: with a nearer
   empty targets file, changing the root Update left the restored version unchanged.
   Custom import switches and paths, SDK elements, and ambiguous version children are
   refused rather than interpreted. One line naming the package twice is not a unique edit site.

In each, the elements that name the package: `PackageReference` everywhere; `PackageVersion` and
`GlobalPackageReference` in the governing pin file alone; and the
`ManagePackageVersionsCentrally` switch, wherever an unconditional literal sets it. A metadata value
counts whether it is an attribute or a child element, and its site is the line it stands on.

**Not in the evaluation, so never read as in effect:** anything inside a `<Target>` — items,
imports, the switch; a `PackageVersion` outside the governing pin file; an `Update` that finds no
item to change.

**Projects the checkout lists:** every `.csproj`, `.vbproj` and `.fsproj` below the root. `bin`,
`obj` and hidden directories are not walked and a link is not followed (§24.2) — a project only
under one of those is not seen. What a listing could not know — a directory that could not be
enumerated, a link that was not followed, a submodule that cannot be read, a listing git could not
make — is reported by the reader and counts in §27.5. A snapshot is exactly the files its
descriptor lists.

### 27.2 Which element is the site

When the evaluation ends, one element has set the version the item carries:

| In effect | The site is | Kind |
|---|---|---|
| a non-empty `VersionOverride` | the element that last set it | E3 |
| else a non-empty `Version` | the element that last set it | E1 |
| else, with central package management on | in the governing pin file, the element that last set the pin's `Version` — or the `GlobalPackageReference`, for a project that holds no item of the package | E2 |
| else | refused: restore has nothing to resolve | — |

An empty value clears what an earlier element set; the last setter wins. A `packages.config` entry
is established by its format, as before (E4): that format has no modification operation.

Each rule was measured against MSBuild 10.0.302 (`-getItem:PackageReference`) and a real restore
before it was written. Among them: an `Update` in `Directory.Build.props` changes nothing — it
precedes the declaration; in `Directory.Build.targets` it applies; a pin id in another case is the
same package; a package pinned twice makes NuGet take the lowest (NU1506); a `Version` beside a
pin makes restore fail (NU1008); a reference with neither, under central package management, fails
too (NU1010).

### 27.3 What is refused

Every refusal names the file and the line, and says what could not be established.

| What ua reads | Refused because |
|---|---|
| the project's SDK is not `Microsoft.NET.Sdk`, `.Web`, `.Worker`, `.Razor` or `.BlazorWebAssembly` | the packages the SDK adds are not established |
| the project names `ImportDirectoryBuildProps`, `ImportDirectoryBuildTargets` or `ImportDirectoryPackagesProps` | which files MSBuild imports for it is not established |
| a `Choose`, in any file of the surface | which branch is in effect is not established |
| an `Import` with a `Condition`, an `Sdk` attribute, a wildcard, a property, item or metadata expression in its path, a path that leaves the checkout, or a cycle | ua cannot follow it |
| an `Import` naming a file that is not in the checkout at the evidence revision | MSBuild stops there (MSB4019) |
| `ManagePackageVersionsCentrally` set conditionally, or to anything but a literal `true` or `false` | whether it is on is not established |
| an element naming the package under a `Condition` — its own or an ancestor's, outside a `<Target>` | whether it is in effect is not established — **including an ordinary per-target-framework reference** |
| a version or an override that is not a literal (`$(`, `@(`, `%(`) | its value is not established |
| a second `Include` of the package in the evaluation | MSBuild keeps both items and NuGet resolves from the lowest (NU1504): no single site is the one |
| an element that names several packages — a semicolon list | its one version would move them all, with no wave, ceiling or plan of their own; ua does not edit it |
| a `Remove` of the package, outside a `<Target>` | the item is gone where packages are restored |
| the package pinned twice in the governing file | NuGet keeps both and takes the lowest (NU1506) |
| a `Version` on the reference while central package management is on | restore refuses it (NU1008) |
| a reference with no version — central package management off (NU1015), or on with no pin for it (NU1010) | restore has nothing to resolve |
| a file the reader does not return (§24.2), or one that is not XML | not read, and why — or not well-formed |
| a row whose stated reason is anything but `modification`, or that carries `guards` | the scan states what ua has no reviewed reading of (§23.6, question 2) |

### 27.4 The evidence must describe the site

The element ua finds has to be one the evidence names: a row at that line — or at the line its value
stands on — with that kind and that version. Nothing is invented.

Four findings say the evidence does not describe what stands in the checkout. Each **refuses the
run** — `ua apply` and `ua push` exit 6 with nothing written; `ua update` names the site as refused:

- the site's file is not read at the evidence revision;
- nothing naming the package stands at the evidenced line, or the same element stands there twice;
- the checkout states another operation there than the evidence does;
- the site a project resolves the package through has no row — or has one without a line, which is
  the evidence gap N3 already names, and is not a refusal of the run.

Every other refusal in §27.3 is a finding about ownership. It refuses **that site** and nothing
else: the run proceeds, and an edit elsewhere in the same repository is still an edit.

All of it is asked of every row, **including the one a project's resolved site claims**. The claim
says where the version in effect stands; it says nothing about what the scan states of that row. So
the row a claim rests on is read like any other: a checkout that states another operation there than
the evidence does is the third finding above, and a row whose stated reason is not `modification`,
or that carries `guards`, is refused as §27.3's last row says. The first commit of this section
asked only of the sites left after the claims, and the estate run (§27.10) edited a reference the
scan states is an asset filter.

A metadata value a scan reports on the line it stands on — a child element, not an attribute — is
found by that line too. A superseded one is kept by name; it is not the second finding.

### 27.5 A site outside every project's own file

A central pin, a declaration in `Directory.Build.props`, an `Update` in a shared targets file: any
project may resolve the package through it. Such a site is an edit only when **every** project the
checkout lists is settled for the package — none refused — and the listing itself was whole. One
project that is not settled blocks that site, naming the project and the reason:

> `no edit: Directory.Packages.props:2 1.0.0 — src/Api/Api.csproj: the package's Include at
> src/Api/Api.csproj:2 is conditional (Condition=" '$(UsePackages)' == 'true' ") — whether it is in
> effect is not established`

— and nothing else: the other project's own site, in the same run, is still an edit. Where more
than one project resolves the package through the blocked site, the note says the site is shared:

> `… — the site is shared, and <project>'s use of <package> is not established (<reason>)`

This is deliberately wider than a solution's build graph, which ua does not read: a project in no
solution counts. The cost is stated in §27.9.

`apply.v1`'s `shared` is now written for any site outside a project's own file. It was written for
a central pin alone.

### 27.6 What each site comes to

| State | The note |
|---|---|
| an edit | `E3  src/Worker/Worker.csproj:2  0.9.0 -> 1.1.0` |
| `kept` — another site is the one | `not edited: src/App.csproj:6 1.0.0 — src/App.csproj resolves Example.Widget through src/App.csproj:7, not here` |
| `refused` — nothing is in effect | `refused, not edited: src/App.csproj:6 1.0.0 — no declaration of the package is in effect where the Update at src/App.csproj:6 is evaluated` |
| `refused` — ownership, beside an edit | `no edit: Directory.Packages.props:2 1.0.0 — …` (§27.5) |
| `refused` — the scan's word | `no edit for Example.Widget in rk25-exclude-assets: every candidate site is src/Api/Api.csproj:6 1.0.0 — the scan states asset-filter for this site and ua has no reviewed reading of it` |
| `refused` — evidence, the run refuses | `error: stale evidence: the site src/Worker/Worker.csproj:2 0.9.0 that src/Worker/Worker.csproj resolves Contoso.Core through is not in the evidence — refused` |

A unit with no edit and no settled site is its own diagnosis — `no edit for <package> in <repo>:
every candidate site is refused — …`, or `… no site the evidence names is one a project resolves it
through — …` — where a constraint template (N3) would have misnamed it. An edit unit names the
sites beside its edits that were refused. Before, a refusal was visible only in a unit without an
edit.

### 27.7 What did not change

- All of §26: no verified checkout, no edit; the three states; each consumer's receipt.
- The site verifier: one occurrence of the version, in an element naming the package, in the
  evidence window. It still runs on every edit, and its refusal still refuses the run.
- The upgrade-only policy, the two comparers, N1–N4.
- Membership (§21, §23.2). A refused site leaves the repository a consumer; the plan still says so.
- No member was added, removed or renamed on any wire, and no `schemaVersion` moved. No committed
  golden moved.
- Lockfiles are never edited.

### 27.8 How it was proven

- **Red first.** The cases were written against the engine of `33b9436` before any code changed:
  its 267 cases pass; the ownership case fails with 35 checks wrong — each of the four shapes above
  edited where it had, and beside them a nested pin, a duplicate pin, a `Version` beside a pin, an
  SDK ua does not read, an import it cannot follow, and a shared pin with one project unresolved.
  The final tests were run against that engine once more, with no-op shims for the members they
  name: 263 pass, 7 fail — `ownership-refused` with 38 checks wrong, `ownership-established` with
  6, `ownership-unlisted`, and the four whose wording or exit code this round re-pins.
- **Red again, for what the estate run found.** Five shapes the estate run and the comparison with
  it (§27.10) surfaced — an element naming several packages, a repository the evidence names only
  through a lockfile row, a claimed row the scan states is not a modification, evidence that states
  another operation than the checkout, and a superseded value reported on its own line — were each
  written as a test first. The final tests were run against the engine of this section's first
  commit: 269 pass, 2 fail — `ownership-refused` with 8 checks wrong, `ownership-established` with
  1. On the final engine all 271 pass.
- **The judge.** MSBuild 10.0.302 and a real restore were run on the same files each case lays
  down. For every shape ua edits, the element it edits is the one MSBuild leaves in effect and
  NuGet resolves from. For every shape it refuses, MSBuild keeps two items or none, or restore
  fails. The SDK refusal is the one shape not judged — it would need that SDK downloaded.
- **The judge, again, for the shapes the estate run added.** A reference the scan states is an asset
  filter, and one whose row carries guards, are evaluated and restored like any plain reference: the
  refusal is the scan's word (§27.3's last row), not something MSBuild shows. One element naming two
  packages leaves two items that share one version. A `Version` and a `VersionOverride` written as
  child elements are read by MSBuild — one item carrying both — and restore asks for the override,
  so the evaluation names the right site; it is the site verifier that refuses it (§27.9).
- **Each guard, removed in turn** from a disposable copy, the suite rerun: the listing's gaps,
  `Choose`, the `shared` flag, the same element twice on a line, a site with no row, the
  shared-site block. Each time exactly the case that pins it fails, and nothing else.
- **The reader, counted.** A scripted git lists a commit's tree: a link and a submodule are each
  named, and a listing git could not make is one gap, never an empty tree. On disk, a directory that
  is a link to a tree outside the checkout is named and blocks the shared pin; the same tree with
  the link removed is an edit.
- **Two reader defects the cases found.** `git ls-tree` refuses an empty pathspec, so `ua push`
  listed no project of a commit's tree and said nothing — every shared site was unverified for
  push. And a shared site with two owning projects refused itself: the second found the first's
  claim settled and read that as absent. Both are fixed and pinned.
- **Real git.** The read-backs in `debug.md` run verbatim on a clone: two projects, two sites, two
  edits; one project's references made conditional, committed and rescanned — the shared pin
  refused by name, the other project's own site still an edit; evidence that does not describe the
  site — exit 6, nothing written.

### 27.9 What it withdraws, and what is open

- **A per-target-framework reference is refused.**
  `<PackageReference … Condition="'$(TargetFramework)' == 'net472'" />` is the ordinary shape of a
  multi-targeted project, and §23.6's second question to the producer is still open. Until guard
  semantics are reviewed, such a site is refused by name and the repository keeps its other sites.
- **Every project counts**, solved or not. One abandoned project with a conditional reference for a
  package blocks that package's central pin for its whole repository.
- **An SDK outside the five is refused**, and each of the five was measured on the installed SDK
  alone.
- **A legacy-style project** imports `$(MSBuildToolsPath)\…`, which ua cannot follow. It is refused
  for every package, and so blocks every shared site in its repository. MSBuild's own imports have
  not been measured.
- **A project only under `bin`, `obj`, a hidden directory or a link is not seen** (§27.1).
- **A row the scan marks with another reason than `modification`, or with `guards`, is refused on
  the scan's word.** `guards` is not interpreted (§23.6, question 2).
- **A row whose line is not the element's** — nor the line its value stands on — is stale evidence.
  The site verifier's window used to absorb an off-by-one; two rows of one suite fixture were off
  by one that way and were corrected.
- **One finding moved from a note to a refusal of the run:** a later `Update` the scan holds no row
  for. It was refused with exit 0; the site it sets is now one the evidence does not describe
  (§27.4).
- **An `Sdk` attribute that carries a version** (`Microsoft.NET.Sdk.Web/8.0.1`) does not equal a
  base SDK's name, and is refused as an unknown one.
- **A version or an override written as a child element on its own line is not edited when it is
  the site in effect.** MSBuild reads it — measured: the item carries `Version` and `VersionOverride`
  from child elements and restore asks for the override — and the evaluation names the site. The
  site verifier reads the value in the element's own tag, so it finds nothing and refuses **the
  run**, as `stale evidence`. Fail-closed, and what the build before this section did; but it
  refuses the repository's other sites with it, and the words blame the evidence where the shape is
  the reason. A site-level refusal is the fix; it is not made here.
- **A refusal on the scan's word where MSBuild would have let the edit stand.** A reference the scan
  states is an asset filter (`ExcludeAssets="all"`) is evaluated and restored like any other — a
  version edit there moves the project's resolution. ua refuses it because the scan states another
  purpose than a modification and ua has no reviewed reading of it (§23.6, question 2).
- **Carried, unchanged:** the open items of §26.6.

### 27.10 What it came to on the estate — measured

The synthetic estate of §23.5 — 39 repositories, seven changes, four scan sets — was run once
more with the final build of this section. Each repository was cloned at the revision its scans
name, and `ua apply --repo` was run once per repository and NuGet change from that clone: 190 bound
runs in each scan set. `ua push` was run as a dry run from the base branch's commit, once per
repository for the first change — never a push. The table counts the runs in which the plan
classifies the repository `affected` for the change, the runs a wave would make:

| Scan set | runs | exit 0 | exit 6 | edits (runs) | shared | refused by name | `kept` | stale evidence | checkout not verified | push dry-runs / non-zero |
|---|---|---|---|---|---|---|---|---|---|---|
| pinned only | 85 | 74 | 11 | 24 in 24 | 7 | 12 | 2 | 5 | 6 | 28 / 4 |
| draft only | 92 | 92 | 0 | 32 in 31 | 12 | 14 | 2 | 0 | 0 | 29 / 0 |
| both snapshots | 92 | 92 | 0 | 32 in 31 | 12 | 15 | 2 | 0 | 0 | 29 / 0 |
| repository-level mix | 88 | 82 | 6 | 29 in 28 | 10 | 12 | 2 | 3 | 3 | 29 / 2 |

- **Nothing moved upstream of an edit.** The plans, evidence rows, graph edges and coverage records
  are what the run at the end of §25 wrote, set for set. No classification moved.
- **Every edit was judged.** MSBuild 10.0.302 and a real restore were run on each edited repository
  before and after ua's patch — 24, 31, 31 and 28 runs. In every one each project that resolves the
  package moves to the new version, and no restore fails.
- **Push and apply agree.** Of the 38 push dry-runs in each set, every one derives as many edits as
  the bound apply of the same repository, or refuses as it does.
- **Against the checkout-less run of §23.5**, repository by repository, no run is edited now that
  was not edited then. Pinned scans: 24 runs with the same edits, 163 with no edit before or after,
  3 edited then and not now. Draft scans and both snapshots: 31, 157, 0. The mix: 28, 160, 2.
- **The two sites §23.5 left wrong, on pinned scans — both refused by name.**
  - *A project whose declaration sits in an imported file.* The checkout shows that project B
    resolves the package through a declaration no row names, and the run refuses, exit 6, nothing
    written: `stale evidence: the site Directory.Build.props:3 1.0.0 that a project resolves
    Example.Widget through is not in the evidence — refused`. Before, ua edited the one site it
    could see and said nothing about the project left on the old version. On the draft scan the
    declaration has its row and both sites are edited — the shared one and project A's own — and
    restore moves both projects to 2.0.0.
  - *A property-guarded `Include` with a lock row behind it.* The checkout shows the `Condition` and
    the site is refused, exit 0: `no edit for Example.Widget in rk15-property-guard: every candidate
    site is src/Api/Api.csproj:5 1.0.0 — src/Api/Api.csproj: the package's Include at
    src/Api/Api.csproj:5 is conditional (Condition=" '$(UseWidget)' == 'true' ") — whether it is in
    effect is not established`. The same repository's unconditional `Include` of another package is
    still edited.
- **Where a refusal leaves an old version resolved** — the cost, counted. Each refused run with a
  named reason was read the same way, and each reason holds; these are the ones whose checkout still
  resolves the package below the target:

  | Scan set | runs | repositories | edited by the build of §23 |
  |---|---|---|---|
  | pinned only | 7 | 6 | 2 |
  | draft only | 4 | 3 | 0 |
  | both snapshots | 5 | 4 | 0 |
  | repository-level mix | 5 | 4 | 1 |

  They are of five kinds. An imported declaration the pinned scan holds no row for
  (`es-update-imported-include`, `svc-alpha`, `svc-beta`) — stale evidence on pinned scans, edited
  on draft scans. An element naming two packages (`rk08-lists`) — stale evidence on the pinned scan,
  which read the list as one package; refused by name on the draft scan. A per-target-framework
  reference (`rk17-per-target`) — net8.0 does resolve 1.0.0, and stays there. A version set through a
  property (`rk24-property-version`, `$(WidgetVersion)`) — not a literal. And a reference the scan
  states is an asset filter (`rk25-exclude-assets`) — refused on the scan's word, where the first
  commit of this section edited it (§27.4).
- **What the run found after the first commit of this section — five shapes, each fixed red first
  (§27.8).** A repository the pinned scan describes only through a lockfile row was refused as *no
  repository in the evidence is the one … names*, which was false; it is now refused for the reason
  that is true — `checkout not verified — the evidence of rk10-inherited-props names no revision:`
  nothing in a checkout can be verified against it. One element naming two packages failed in the
  site verifier and was called stale evidence; it is now refused by name. A row a project's resolved
  site claimed was not asked what the scan states of it, and an asset filter was edited. Evidence
  stating another operation than the checkout was edited on the checkout's word; the run now refuses.
  And a superseded metadata value reported on its own line was called stale evidence; it is now kept.
  The final build differs from the first in exactly three bound runs per draft-scan set — the list,
  named, and the asset filter, refused — and in none on the pinned or the mixed set.
- **Requalification is not this.** The draft extractor here is the head of an unmerged pull request
  (`project-file/0.5.0`). The merged producer gets the same run, the same judge and a comparison
  with this one before anything is promoted.
