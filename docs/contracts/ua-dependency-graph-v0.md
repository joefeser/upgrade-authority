# ua dependency graph v0 — the contract for deferral-impact consumers

**Status:** AMENDED 2026-12-18 after Modernization Kit coordinator review (two independent
reviews; direction supported; the worked example passed independent Ajv Draft 2020-12 validation).
The review's corrections are incorporated below and this text is the pinned contract; `ua graph` is
implemented against it. Nothing in this contract changes the planner, `plan.v1`, `registry.v1`,
`drift.v1`, the HACP task packet, the campaign manifest, tracemap, or execution authority.
"Proposal accepted" is not "execution authorized" (`ua-wits-integration.md`).
**Emits:** upgrade-authority (`ua graph`). **Consumes:** Modernization Kit.
**Schema:** [`docs/schemas/dependency-graph.schema.v0.json`](../schemas/dependency-graph.schema.v0.json).
**Worked example:** [`docs/contracts/examples/dependency-graph.v0.example.json`](examples/dependency-graph.v0.example.json)
— it validates against the schema and both of its digests verify.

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
what separates "no edge because none exists" from "no edge because nothing looked". When the
structure channel is absent, `repos[].tfms` falls back to the repo-frameworks channel
(`repo-frameworks.v0.json`); with neither it is `[]`.

## 4. Dependencies — directional

One edge per piece of evidence. Edges are never merged.

| `relation` | from → to | Means | `evidence.kind` | Carries |
|---|---|---|---|---|
| `declared` | repo (and project, when named) → package | a reference site: what the source says. No resolution | `package-reference`, `central-pin`, `version-override`, `packages.config` | `declaredConstraint`, `constraintSource`, path, line, commit |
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
  the closure graph inside one (lockfile, framework) group with its direction intact.
  **`dependencyNamesOmitted: true`**: the scanner bounded the list out of the fact. Unknown child
  detail, never evidence of absence.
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
`unknown`. **A negative conclusion requires `complete`** (§11 rule 4). The planner's own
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
  fusion recorded it; `provenances` lists every class recorded (a versionless shadow claim stays
  visible). When two repos claim one package, both rows are listed and nothing is chosen.
- **An ambiguous producer keeps its uncertainty.** `projectPaths` lists every producing project;
  `claims[]` lists every scan claim with its own evidence status; `producedVersion` is omitted when
  the rows for one identity disagree.
- **`packDependencyEvidence` on the producer row aggregates over producing projects,
  conservatively.** The evidence describes one project's reference list, so claims naming the
  **same** project path are one observation and the most complete of them stands — a CI claim and a
  project claim for one project describe the same project file, and the CI lane (which carries no
  pack-dependency evidence) must not erase the project lane's read. Across **different** projects
  the aggregate is the worst: any `unknown` project makes it `unknown`, else any `partial` makes it
  `partial`, else all-empty is `evidenced-empty` and otherwise `evidenced`. The counts are sums. A
  claim that names no project adds no project and no evidence; a producer with no attributed
  project is `unknown`. Every claim keeps its own status in `claims[]`, so a reader that wants the
  strictest reading — any `unknown` claim at all — can compute it.

| status | Meaning |
|---|---|
| `evidenced` | the producing project's references to other produced packages were read in full |
| `evidenced-empty` | a scanner version that emits the evidence (project-file 0.4.2 or later) saw none |
| `partial` | some was truncated, omitted or unattributed — the counts say how much |
| `unknown` | no evidence was carried: an older scan, a CI-only claim, no project named. Read the dependency set as unknown, not empty |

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
- **`generator`** — the ua assembly version: same inputs and a changed graph builder give a
  different `digest` and the same `semanticDigest` for the same evidence, nameably.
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
| `scan-coverage` | repo | package-relevant evidence was lost, or no coverage record exists |
| `producer-contradiction` | package | two or more repos claim it |
| `producer-ambiguous` | producer | the rows for one identity disagree (versions or publication status) |
| `producer-unknown` | package | consumed, produced nowhere, declared nowhere |
| `pack-dependency-unevidenced` | producer | no claim carried pack-dependency evidence |
| `pack-dependency-partial` | producer | some pack-dependency evidence was bounded out or left unattributed |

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
8. **Never parse prose and never infer from wave order** — this document has neither.

Known limit, stated: the planner treats the presence of a lockfile as a complete closure. It cannot
tell a repo whose lockfile covers one project from one whose lockfile covers all of them. This
contract can (§4), and it refuses the negative conclusion there; the planner is unchanged.

## 12. Ordering and identity

Semantic order — deterministic, never a function of input file order:

- Ordinal: `snapshot.repos`, `snapshot.inputSha256` keys, `otherInputs`, `repos` (by repo),
  `repos[].projects` (by path), `tfms`, `solutions`, `coverage.closure` (by path),
  `closureCoverage.projects` (by path), `packages` (by package id), producers (by repo), `claims`
  (by provenance rank, then project path, then workflow path, then extractor version), `publication`
  (by repo, then package id), `coordination` (by group), `releaseUnits` (by repo), `unknowns`
  (by kind in the schema's listed order, then subject, then detail).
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
  declared mirrors applied.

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
- A malformed value (a non-string where a string is expected, a non-numeric or negative count, an
  unknown coverage value, evidence that is not an array) is skipped with a warning naming the
  fact. Never guessed.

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

**C. Effect on existing material**

- Hand-written fixture inputs are unchanged: no claims, no structure file.
- Real-ingest fixture inputs regenerate where a selftest pins them by bytes: `F-ci` gains `claims[]`
  and the structure file. Its planner-visible content does not change, and every golden — plan,
  report, registry — stays byte-identical.
- An older fixture yields `coverage.structure: "absent"`, `closureCoverage.status: "unknown"`,
  `projectPaths: []`, `packDependencyEvidence.status: "unknown"` — never an error, never an
  empty-looking fact.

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

Bounded upstream, and preserved as such: the dependency list is omitted when its joined form
exceeds 256 characters; the evidence array is capped at 4096 characters; up to 256 evidence rows
are retained. In-repo project references resolve only against projects the producer reader itself
proved to be packages.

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

Each fixture is hand-written inputs plus a `golden/plan.json` and a
`golden/dependency-graph.v0.json`, checked for bytes, determinism and input-order invariance. The
selftest also runs a reference reader that implements §11 over every negative fixture and asserts
the conservative result.

Positive:

| Fixture | Covers |
|---|---|
| `F-graph-multi-package` | one project packed under two ids (two CI claims, one `projectPath`); sibling projects; pack dependencies with line evidence; an unattributed reference; a truncated list |
| `F-graph-multi-solution` | two solutions and four projects; membership unknown; nothing inferred from the inventory |
| `F-graph-independent-siblings` | the F1b shape — eight packages on one major, two on another: `versioning: differs`, no coordination evidenced, and no value meaning independent anywhere |
| `F-graph-coordinated-release` | three producers share one workflow definition (one `ci-pack-step`, two `ci-hint-workflow`); a fourth is packed by another workflow: coordination evidenced for the group, none for the fourth; one operator-declared `unpublished` |
| `F-graph-partial-evidence` | a transitive-only consumer; stale deps.json rows; one lockfile across two frameworks; an omitted child list; an unknown producer; a produced-but-unconsumed package; a case-variant site spelling; an archived repo; an externally owned repo; a central-pin fan-out; a repo with scan gaps |

Negative — one per review correction:

| Fixture | The correction it pins |
|---|---|
| `F-graph-neg-one-project-closure` | one project's lockfile in a two-project repo gives `closureCoverage.status: "partial"` — no negative conclusion, where the planner's unchanged rule says not-affected |
| `F-graph-neg-unknown-directness` | a closure row with unknown directness is `proven-unclassified` and is not a direct consumer |
| `F-graph-neg-unproven-transitive` | a stale transitive row is `unproven` and supports no ripple claim |
| `F-graph-neg-reference-direction` | a pack dependency exists in one direction only, and establishes no mandatory upgrade or co-deferral |
| `F-graph-neg-shared-not-mandatory` | a shared repository, solution and workflow definition yield evidence groups and never mandatory coordination |
| `F-graph-neg-ambiguous-producer` | two producing projects with different evidence aggregate to the worst and every claim and every project stays visible; two lanes claiming ONE project do not erase each other; disagreeing rows stay ambiguous |
| `F-graph-neg-reordered-bytes` | the same evidence as `F-graph-multi-package` with reordered input records: equal `semanticDigest`, different `snapshot.inputSha256` and `digest` |

Plus one real-path case: synthetic scans (`facts.ndjson` + `scan-manifest.json` in the current
upstream shape) run through `Ingest.Run`, so the claims and structure files are produced by the
code that will produce them on a real estate — a test that hand-crafts only the input file tests
the loader, not the ingest.

## 17. Out of scope, stated

- Any planner behavior: units stay `assumed-same-repo`; `plan.v1`, `registry.v1`, `drift.v1`,
  `apply`, `push` and their goldens are untouched.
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
