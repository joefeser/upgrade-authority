# ua dependency graph v0 — the contract for deferral-impact consumers

**Status:** PROPOSED 2026-12-18 — awaiting Modernization Kit review. Not implemented. Nothing in
this contract changes the planner, `plan.v1`, `registry.v1`, `drift.v1`, the HACP task packet, the
campaign manifest, tracemap, or execution authority. "Proposal accepted" is not "execution
authorized" (`ua-wits-integration.md`).
**Emits:** upgrade-authority (`ua graph`). **Consumes:** Modernization Kit.
**Schema:** [`docs/schemas/dependency-graph.schema.v0.json`](../schemas/dependency-graph.schema.v0.json).
**Worked example:** [`docs/contracts/examples/dependency-graph.v0.example.json`](examples/dependency-graph.v0.example.json)
— it validates against the schema and its digest verifies.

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
- Byte-deterministic, no clock bytes, invariant to the order of records in any input file.

## 3. The document

```json
{
  "schemaVersion": "dependency-graph.v0",
  "digest": {
    "algorithm": "sha256",
    "canonicalization": "json-rfc8785-jcs",
    "digestDomain": "io.ua.dependency-graph.v0",
    "value": "7b0eed0895abff2f1641bcd4a564cf814205955959a76e1f8578ec868eebca2b"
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
`coverage` — scan status, which closure evidence exists, whether any of it is proof, and whether
structure was evidenced at all. Coverage is what separates "no edge because none exists" from "no
edge because nothing looked". When the structure channel is absent, `repos[].tfms` falls back to
the repo-frameworks channel (`repo-frameworks.v0.json`); with neither it is `[]`.

## 4. Dependencies — directional

One edge per piece of evidence. Edges are never merged.

| `relation` | from → to | Means | `evidence.kind` | Carries |
|---|---|---|---|---|
| `declared` | repo (and project, when named) → package | a reference site: what the source says | `package-reference`, `central-pin`, `version-override`, `packages.config` | `declaredConstraint`, `constraintSource`, path, line, commit |
| `resolved` | repo → package | a closure row with a resolved version: what restore/build actually took. For a direct dependency, or one the closure could not classify (`dependencyRelation: "unknown"`) | `lockfile`, `deps.json` | `version`, `dependencyRelation`, `dependencyNames`, `provable`, `tfm` |
| `transitive` | repo → package | a closure row reached through another package; the repo has no reference site for it | `lockfile`, `deps.json` | `version`, `via`, `dependencyNames`, `provable`, `tfm` |
| `pack-dependency` | produced package → package | a produced package's static dependency, read from a project reference between the two producing projects | `project-reference` | target project and lines, `includeHash`, `extractorVersion` |

- **Declared, resolved and transitive are distinct facts.** A repo that pins X and also has a
  resolved row for X carries two edges. A transitive-only consumer carries one `transitive` edge
  and no `declared` edge — exposed with no edit site. A consumer that never sees this difference
  edits sites that do not exist or clears repos that are exposed.
- **`declaredConstraint: ""`** — the reference is evidenced, its version is not (no inline version
  and no correlated central pin). Never guess it.
- **`tfm`** is the framework this relationship is evidenced for, verbatim from the source
  (framework-specific lockfile and deps.json groups stay separate edges). Omitted means not
  evidenced at that site; it does **not** mean every framework. The project's own declarations are
  in `repos[].projects[].tfms`, the repo's union in `repos[].tfms`.
- **Closure rows are all reported, and each says whether it is proof.** `provable` mirrors the
  planner's gate: a checked-in lockfile row is proof; a deps.json row is proof only under a
  `fresh` / `fresh-by-build` build verdict. `provable: false` is an observation that proves nothing
  in either direction.
- **`dependencyNames`** are the children a closure row names — enough to rebuild the closure graph
  inside one (lockfile, framework) group. **`dependencyNamesOmitted: true`**: the scanner bounded
  the list out of the fact. Unknown child detail, never evidence of absence.
- **`via`** is the direct parent the closure names for a transitive row; omitted when the parent is
  not evidenced.
- **`siteSpelling`** — identity is case-insensitive (SPEC-021); the site's own spelling is emitted
  only when it differs from `to.packageId`, because that is what an edit must match.
- **A `pack-dependency` edge is a declaration and it is unversioned.** It says the producing
  project references the sibling's project. It cannot say whether a sibling needs a *newer* version
  of the deferred package.
- In-repo project-reference consumption is deliberately not a consumer fact (the scanner's law:
  in-repo consumption is not `PackageReferenced` evidence). It appears only as `pack-dependency`
  evidence and `project-reference` membership.

A transitive edge and a producer-side edge, from the worked example (shown with the indentation
they carry as array elements):

```json
  {
    "from": {
      "repo": "api"
    },
    "to": {
      "packageId": "Contoso.Core.Abstractions"
    },
    "relation": "transitive",
    "evidence": {
      "kind": "lockfile",
      "lockfile": "src/Api/packages.lock.json"
    },
    "version": "1.4.0",
    "via": "Contoso.Core.Lib",
    "dependencyNames": [],
    "provable": true,
    "tfm": "net8.0"
  }
```

```json
  {
    "from": {
      "repo": "core",
      "packageId": "Contoso.Core.Lib",
      "projectPath": "src/Lib/Lib.csproj"
    },
    "to": {
      "packageId": "Contoso.Core.Abstractions",
      "repo": "core",
      "projectPath": "src/Abstractions/Abstractions.csproj"
    },
    "relation": "pack-dependency",
    "evidence": {
      "kind": "project-reference",
      "path": "src/Lib/Lib.csproj",
      "line": 7,
      "extractorVersion": "project-file/0.4.2",
      "includeHash": "2222222222222222222222222222222222222222222222222222222222222222",
      "targetProjectPath": "src/Abstractions/Abstractions.csproj",
      "targetStartLine": 4,
      "targetEndLine": 5
    },
    "targetPackageIdProvenance": "declared"
  }
```

## 5. Build membership — what builds together

| `basis` | `projects` | Evidence | Strength |
|---|---|---|---|
| `repository` | every evidenced project of the repo | producer claims and reference sites | always true; the weakest boundary |
| `project-reference` | `[from, to]` | the reference line in the referencing project, the identity span in the referenced one | compile-time coupling |
| `central-package-management` | the projects one central pin feeds | the props file and its line | version-pin coupling; partial by nature (only projects evidenced to consume a pin) |
| `solution` | `[]` | the solution file path | an inventory fact — membership is unknown |

Laws:

- **Solution membership is never inferred.** The scanner declares solution files; it does not
  evidence which projects a solution contains (verified against current upstream, §14). Every
  `solution` entry therefore carries `membership: "unknown"` and the repo gets a
  `solution-membership` unknown. The inventory is build-scope information only.
- **Shared build membership is never promoted** to a dependency or to publication coordination.
- Project references are evidenced only between two projects that both produce a package (the
  producer reader's scope). Every other project reference is unknown.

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
  workflows, not from differing version numbers. No value means independent; `[]` means unknown.
- **Coordinated publication is never inferred from solution membership**, nor from a shared
  repository, a project reference or a version number.
- A shared workflow definition is not evidence that one run publishes every member, nor that
  members share a version. It is exactly the stated scope.

```json
  {
    "repo": "core",
    "packageId": "Contoso.Core.Lib",
    "status": "published",
    "coordination": [
      {
        "basis": "shared-workflow-definition",
        "workflowPath": ".github/workflows/release.yml",
        "group": "core#workflow:.github/workflows/release.yml",
        "claimSources": [
          "ci-pack-step"
        ]
      }
    ]
  }
```

## 7. Packages and producers

- **Every package the engine knows is a node** — produced, consumed by any edge, declared external,
  or named in pack-dependency evidence — one per identity, spelled by `registry.v1`'s rule.
- **Every produced package appears with its producers, consumed or not.** A produced-but-unconsumed
  package is invisible to every consumed-based detector; here it is a node with producers and no
  incoming edge.
- **`producers[]` has one row per (repo, package) identity.** `provenance` is the winning claim as
  fusion recorded it; `provenances` lists every class recorded (a versionless shadow claim stays
  visible). When two repos claim one package, both rows are listed and nothing is chosen.
- **`projectPaths`** — several producers sharing one path are several packages from one project.
- **`identityProvenance`** — the scanner's honesty tiers for the id, verbatim (`declared`,
  `interpolated`, `derived-default`, `declared-id`). A derived default is a weaker claim than a
  declaration and must not be presented as one.

`packDependencyEvidence.status` — whether the producer's dependency on its siblings is known:

| status | Meaning |
|---|---|
| `evidenced` | the producing project's references to other produced packages were read in full |
| `evidenced-empty` | a scanner version that emits the evidence (project-file 0.4.2 or later) saw none |
| `partial` | some was truncated, omitted or unattributed — the counts say how much |
| `unknown` | no claim carried the evidence: an older scan, a CI-only claim, no project named. Read the dependency set as unknown, not empty |

```json
    {
      "repo": "core",
      "provenance": "ci-defined",
      "provenances": [
        "ci-defined",
        "project-declared"
      ],
      "producedVersion": "1.4.0",
      "publicationStatus": "published",
      "projectPaths": [
        "src/Lib/Lib.csproj"
      ],
      "workflowPaths": [
        ".github/workflows/release.yml"
      ],
      "identityProvenance": [
        "declared-id",
        "interpolated"
      ],
      "claimSources": [
        "build-file",
        "ci-pack-step"
      ],
      "packDependencyEvidence": {
        "status": "evidenced",
        "unresolvedCount": 0,
        "omittedCount": 0
      }
    }
```

## 8. Release units — the planner's model, reported and unchanged

`releaseUnits[]` shows what the planner schedules today: all packages of one repository as one
unit, `basis: "assumed-same-repo"`. It is reported so the assumption is visible next to the finer
evidence. **It is not changed by this contract** — the planner does not consume this graph.

`versioning` describes version numbers and nothing else. `unevidenced`: fewer than two packages
declare a version. `uniform`: every declared version shares one major. `differs`: at least two
majors. A `differs` unit is not thereby a set of independently published packages (§6).

## 9. Snapshot identity and source provenance

- **`digest`** — sha256 of the JCS (RFC 8785) serialization of
  `{"domain":"io.ua.dependency-graph.v0","record":<document minus digest>}`: the same envelope
  shape as task packets and the campaign manifest. Two graphs with one digest derive from one
  input snapshot through one planner.
- **`snapshot.repos`** — every repo the engine knows, normalized as the planner resolves it.
- **`snapshot.inputSha256`** — raw-byte sha256 of each present input the graph derives from. Two
  graphs with equal snapshot blocks derive from equal bytes. A replan that changes any input is a
  visible new revision.
- **`snapshot.otherInputs`** — other top-level files under `input/`: present, not read, not hashed
  (flag-passed truth files live there in some fixtures). `ua graph` never refuses on them; this
  differs from `export-campaign`'s typed refusal on purpose — a read-only report must not fail
  because a feed file sits beside the inputs.
- **Per-record provenance.** Producers: claim provenance, identity provenance, claim source,
  project and workflow paths. Edges: evidence kind, site path and line, commit, lockfile path,
  upstream deps.json placeholders passed through untouched, extractor version on producer-side
  edges.
- **`generator`** — the ua assembly version: same inputs and a changed graph builder give a
  different digest, nameably.
- **Not carried:** the scanner's fact id and rule id do not reach fixture inputs today. Provenance
  is at the level of evidence kind + input file + site + commit. Fact-level traceability is a
  separate, larger change to the consumer-fact contract and is not smuggled in here.

## 10. Unknowns

`unknowns[]` names every place the document declines to conclude:

| `kind` | Subject | Meaning |
|---|---|---|
| `structure-absent` | repo | no project or solution evidence (older ingest, or no project facts) |
| `solution-membership` | repo | solution files are declared; which projects they contain is not evidenced |
| `closure-absent` | repo | something is consumed but there is no closure evidence — transitive exposure unknown |
| `closure-not-provable` | repo | closure rows exist but none is usable as proof |
| `scan-coverage` | repo | package-relevant evidence was lost, or no coverage record exists |
| `producer-contradiction` | package | two or more repos claim it |
| `producer-unknown` | package | consumed, produced nowhere, declared nowhere |
| `pack-dependency-unevidenced` | producer | no claim carried pack-dependency evidence |
| `pack-dependency-partial` | producer | some pack-dependency evidence was bounded out |

An observed edge is never downgraded by an unknown: a repo with scan gaps and a declared edge is
consumed *and* carries additional unknown work. That is the planner's rule and it holds here.

## 11. Reading rules for deferral impact (normative)

Let P be the package whose upgrade is deferred.

1. **Direct consumers** — distinct `from.repo` over `declared` and `resolved` edges to P. (`resolved`
   includes rows whose directness the closure could not state.)
2. **Closure-evidenced transitive consumers** — distinct `from.repo` over `transitive` edges to P
   with `provable: true`.
3. **Every other repo** — if `coverage.closureKinds` is non-empty, `coverage.provableClosure` is
   true and the repo has no edge to P: no closure-evidenced path to P (positive evidence, on the
   planner's terms). Otherwise: **unknown**.
4. **Siblings in the producer's repo** are affected only through evidence, and each kind of
   evidence is a different consequence: a `pack-dependency` edge in either direction (a
   declaration — see §4), a shared `publication` group (release coupling), shared
   `buildMembership` (build coupling). No evidence: unknown, never "unaffected".
5. **Ripple through an internal package Q** — repo C consumes Q. Whether Q carries P is known only
   from a `pack-dependency` edge Q → P or from C's own closure (a `transitive` edge C → P with
   `via: Q`). Otherwise: unknown.
6. **Never parse prose and never infer from wave order** — this document has neither.

Known limit, stated: the planner treats the presence of a lockfile as a complete closure. It cannot
tell a repo whose lockfile covers one project from one whose lockfile covers all of them, and
neither can this graph.

## 12. Ordering and identity

- Ordinal: `snapshot.repos`, `snapshot.inputSha256` keys, `otherInputs`, `repos` (by repo),
  `repos[].projects` (by path), `tfms`, `solutions`, `packages` (by package id), producers (by
  repo), `publication` (by repo, then package id), `releaseUnits` (by repo).
- Fixed order: `coverage.closureKinds` `[lockfile, deps.json]`; `provenances`
  `[operator-declared, ci-defined, project-declared]`; producer `claimSources`
  `[build-file, ci-pack-step, ci-hint-workflow]`; coordination `claimSources`
  `[ci-pack-step, ci-hint-workflow]`; `buildMembership` by basis
  `[repository, project-reference, central-package-management, solution]`; `unknowns` by kind in
  the schema's listed order.
- `dependencies` by the tuple (from repo, from package id, from project path, to package id,
  relation in the order declared / resolved / transitive / pack-dependency, evidence kind,
  evidence path, lockfile, framework, line, `via`, version).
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
        { "line": 7, "includeHash": "2222222222222222222222222222222222222222222222222222222222222222",
          "targetProjectPath": "src/Abstractions/Abstractions.csproj",
          "packageId": "Contoso.Core.Abstractions", "packageIdSource": "PackageId", "packageIdProvenance": "declared",
          "targetStartLine": 4, "targetEndLine": 5 } ],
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
| `packDependencyEvidence` | `packDependencyEvidence` | parsed; property names verbatim |
| `packDependencyCount`, `packDependencyUnresolvedCount`, `packDependencyEvidenceCount`, `packDependencyEvidenceOmittedCount`, `packDependencyReferenceOmittedCount` | same names | integers |
| `packDependencyCoverage` | `packDependencyCoverage` | `partial` |

- The pack-dependency family passes through with the scanner's own property names (the SPEC-019 §4
  precedent: upstream evidence is never renamed or rewritten); counts become integers.
- The key is omitted entirely when no scan claim exists, so every fixture without producer facts
  keeps its bytes.
- **Why a list and not fields on `producers[]`:** fusion collapses claims — a CI claim outranks a
  project claim, an operator sidecar overrides both — and only the project claim carries pack
  dependencies. Structure on the collapsed entry would be lost, or need merge rules for every
  precedence case. `claims[]` is lossless: nothing is merged, a project packed under several ids
  stays visible, and operator entries are never edited.
- The planner, registry, drift, audit and the upgrade-plan layer do not read `claims[]`.
- A malformed value (a non-string where a string is expected, a non-numeric or negative count, an
  unknown coverage value) is skipped with a warning naming the fact. Never guessed.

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
- Real-ingest fixture inputs regenerate: `F-ci` gains `claims[]` and the structure file. Its
  planner-visible content does not change, and every golden — plan, report, registry — stays
  byte-identical, asserted by the selftest pins that already exist.
- An older fixture yields `coverage.structure: "absent"`, `projectPaths: []`,
  `packDependencyEvidence.status: "unknown"` — never an error, never an empty-looking fact.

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
  "independent".

## 16. Fixture coverage — synthetic, neutral names

Each fixture is hand-written inputs plus a `golden/plan.json` and a
`golden/dependency-graph.v0.json`, checked for bytes, determinism and input-order invariance:

| Fixture | Covers |
|---|---|
| `F-graph-multi-package` | one project packed under two ids (two CI claims, one `projectPath`); sibling projects; pack dependencies with line evidence; an unattributed reference; a truncated list |
| `F-graph-multi-solution` | two solutions and four projects; membership unknown; nothing inferred from the inventory |
| `F-graph-independent-siblings` | the F1b shape — eight packages on one major, two on another: `versioning: differs`, coordination unknown, and no value meaning independent anywhere |
| `F-graph-coordinated-release` | three producers share one workflow definition (one `ci-pack-step`, two `ci-hint-workflow`); a fourth is packed by another workflow: coordination evidenced for the group, unknown for the fourth; one operator-declared `unpublished` |
| `F-graph-partial-evidence` | a transitive-only consumer; stale deps.json rows (`provable: false`); one lockfile across two frameworks; an omitted child list; an unknown producer; a produced-but-unconsumed package; two repos claiming one id; a case-variant site spelling; an archived repo; an externally owned repo; a central-pin fan-out; a repo with scan gaps |

Plus one real-path case: synthetic scans (`facts.ndjson` + `scan-manifest.json` in the current
upstream shape) run through `Ingest.Run`, so the claims and structure files are produced by the
code that will produce them on a real estate — a test that hand-crafts only the input file tests
the loader, not the ingest.

## 17. Out of scope, stated

- Any planner behavior: units stay `assumed-same-repo`; `plan.v1`, `registry.v1`, `drift.v1`,
  `apply`, `push` and their goldens are untouched.
- An impact verb. The reading rules above are the contract; ua computes no closure in v0.
- Allowed maxima, pegs, per-framework ceilings (the upgrade-plan layer) and advisories (audit).
  The graph says who consumes what, never what version they may take.
- Project-to-solution membership and pack scope — both need a scanner slice.
- Publish receipts, feed truth for internal packages, operator-declared publication groups.
- tracemap, HACP, Modernization Kit, execution authority.

## 18. Decisions requested from review

1. **`claims[]` as a separate list** rather than structure fields on `producers[]` (recommended —
   lossless under fusion).
2. **Coordination evidence scoped to the workflow definition**, and no operator-declared
   publication group in v0 (recommended — unknown is valid, and the operator already has
   `publicationStatus`). Does Modernization Kit need a declared group?
3. **Project-to-solution membership stays unknown in v0.** Is the solution inventory enough for
   deferral analysis, or is the scanner slice a prerequisite?
4. **Digest as the JCS envelope**, consistent with packets and the campaign manifest (recommended).
5. **`ua graph` lists unrecognized input files instead of refusing** (recommended for a read-only
   report).
6. **Whether Modernization Kit later wants `ua impact --defer <package>`** computing §11 inside ua,
   so the reading rules have one implementation.
