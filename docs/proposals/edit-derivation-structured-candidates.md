# Proposal — structured candidates for edit derivation

**Status: proposal.** Written 2026-12-20 for two independent reviews. Nothing here is implemented
and nothing here is on the wire. The shapes below change public contracts (`apply.v1`,
`repo-update.v0`, `push.v1`), so they take effect only after both reviews agree and the owner
says so. Until then what ua writes is what `docs/contracts/ua-dependency-graph-v0.md` §26.3
describes: the same shapes as before, with a changed meaning.

## 1. Why

§26 made one rule decide what a site is for every consumer of edit derivation: a site is an edit
only when a checkout verified for its repository at the evidence revision establishes it. Without
one nothing is an edit; the sites are named as advisory with the reason.

That changed the meaning of two members under their existing names:

- `edits` now holds only actionable edits. A manifest written without a verified checkout has
  none, where it used to hold one per site below the target.
- Sites that are not edits — advisory, refused, kept — ride the free-text `note` members: the
  `apply.v1` unit's `note`, the `repo-update.v0` package row's `note`, the `push.v1` report's
  `observed[].failure`, and the packet's `expectedEvidence` lines.

No `schemaVersion` moved, because no member was added, removed or renamed. That is defensible
once and not twice: a tool that needs to know *which* sites are waiting on a checkout, and *why*,
has to parse prose. A `note` is for a human. This proposal puts the three states on the wire as
data.

## 2. Proposed shapes

One candidate record everywhere, so a consumer learns it once:

```json
{
  "path": "src/Worker/Worker.csproj",
  "line": 2,
  "constraint": "0.9.0",
  "packageId": "Contoso.Core",
  "kind": "E3",
  "state": "refused",
  "reason": "stale evidence: src/Worker/Worker.csproj line ~2: no occurrence of VersionOverride=\"0.9.0\" naming Contoso.Core within the evidence window (expected 0.9.0)"
}
```

| Member | Meaning |
|---|---|
| `path`, `line` | the site as the evidence names it; `line` is `null` for an unlocated pin |
| `constraint` | the version the evidence states at the site, `""` when it states none |
| `packageId` | the site's own evidenced spelling — always present here, not only when it differs (`edits[].packageId` stays conditional, SPEC-021 §2(d)) |
| `kind` | `E1`–`E4` as for an edit |
| `state` | `advisory` — no verified checkout for the repository; `refused` — a verified checkout does not establish the site; `kept` — another site of the same project is the one its resolution goes through |
| `reason` | the same words the `note` carries today; prose, for a human — a tool branches on `state`, never on `reason` |

### 2.1 `apply.v2`

```json
{
  "schemaVersion": "apply.v2",
  "delta": { },
  "checkout": { "repo": "svc", "revision": "34ef184b…", "how": "git HEAD 34ef184b551d, origin …" },
  "waves": [
    { "index": 1, "status": "ready", "prerequisites": [], "units": [
        { "repo": "svc", "action": "edit", "edits": [ ], "candidates": [ ], "note": "not edited: … | audit only, never consumer evidence: …" }
    ] }
  ]
}
```

- `checkout` is run-level and `null` when the run verified none. It names the one repository a
  reader can be bound to; a unit of any other repository has `checkout: false` in effect and
  advisory candidates, as today.
- `units[].candidates` lists every site of the unit's repository and the wave's package that is
  below the target and is not an edit. Sites at or above the target are not candidates — the N3
  and N4 notes still name them.
- `edits` is unchanged in shape. **Invariant: every entry of `edits` is verified against
  `checkout`**, so `action: "edit"` implies a non-null `checkout`.
- `note` stays, verbatim, for what is not a site: audit rows, and the N1–N4 templates. Nothing
  that is a candidate is only in `note`.

### 2.2 `repo-update.v1`

```json
{
  "schemaVersion": "repo-update.v1",
  "repo": "svc",
  "mode": "plan",
  "checkout": { "verified": true, "revision": "34ef184b…" },
  "tfms": ["net8.0"],
  "packages": [
    { "packageName": "Contoso.Core", "status": "would-update", "allowedMax": "1.1.0",
      "edits": [ { "path": "Directory.Packages.props", "line": 2, "attribute": "Version", "fromVersion": "1.0.0", "toVersion": "1.1.0", "constraintSource": "Directory.Packages.props" } ],
      "candidates": [ { "path": "src/Worker/Worker.csproj", "line": 2, "constraint": "0.9.0", "packageId": "Contoso.Core", "kind": "E3", "state": "refused", "reason": "…" } ],
      "note": null },
    { "packageName": "Contoso.Legacy", "status": "compat-blocked", "allowedMax": null,
      "edits": [ ], "candidates": [ ], "note": "unsupported on net472: 2 probed version(s) and none carries an asset this framework can run (…)" }
  ]
}
```

- `checkout` is `{ "verified": true, "revision": … }` or `{ "verified": false, "why": "…" }`.
- `edits` is unchanged in shape. With `mode: "applied"` it lists only what was written and every
  entry carries `"applied": true`; a write that failed is a candidate with `state: "refused"`.
- `packages[].note` keeps the resolution's own account of a blocked or unknown status, as today;
  what a site came to leaves it and becomes a candidate.

### 2.3 `push.v2`

- Run-level `derivedFrom`: `{ "kind": "commit", "repo": "svc", "revision": "…", "ref": "main" }`
  or `null`. This is what the edits were derived from — the base branch's commit (§26.2).
- Run-level `advisory`: one `{ "repo": "svc", "candidates": [ ] }` per repository with candidates
  and no verified tree. `observed` goes back to what it was for: shas, URLs and failures.

### 2.4 The task packet — no change proposed

`expectedEvidence` is a `stringSet` in a contract ua does not own alone
(`docs/contracts/hacp/task-packet.schema.json`). A structured member there is a change to that
contract, with its own review. Today's lines are stable and complete (§26.2); whether the packet
should carry candidates as data is a question for its owner, not a decision of this proposal.

## 3. Versioning and migration

1. Both reviews agree on the shapes; the owner approves.
2. ua emits `apply.v2`, `repo-update.v1`, `push.v2`. Each document is self-describing by
   `schemaVersion`, so v1 documents already on disk stay readable by any reader that dispatches
   on it.
3. No flag, no fallback, no dual write. A document is one version. Nothing is inferred from a
   missing member: a reader that meets `apply.v1` reads `apply.v1`, with the meaning §26.3
   states.
4. `tools/validate-fixtures.mjs` gains the new shapes; the two goldens §26.3 names move once
   more, to the new shape.
5. `docs/schemas/` gains a JSON Schema for each of the three, as `plan.schema.v1.json` is today.

## 4. Companion changes, for the same two reviews

Each was found in the rounds behind §24–§26 and is too small to carry alone. None depends on the
shapes above; each changes a contract, so each is listed rather than done.

| Change | Contract | Why | Whose decision |
|---|---|---|---|
| A row carries the `scanId` and the extractor id and version it came from | `package-evidence.v0` (additive) | Two source rows of one site are kept apart today by their content; a reader cannot say which scan or extractor a row is from without it | ua — additive, fail-closed |
| A lock row carries the revision it was taken at | `package-evidence.v0` / `lockfile-rows.v2` (additive) | A lock row proves nothing about a revision it does not name (§25.2) | producer and ua — **TraceMap #1026 decides what the scan states; ua does not assume it** |
| A named unknown for a repository taken at several revisions | `dependency-graph.v0` (additive kind) | Today such a repository shows a scan-coverage unknown only; the reason is in its detail, not its kind (§25.6) | ua — additive to a closed key set, so it needs the graph's review |
| A command that writes a snapshot descriptor, and an anchor for one | new | `.ua-snapshot.json` is written by hand or by an exporter and ua has no second source for it (§24.1, §24.6) | ua and the owner |
| `ua update` against an immutable snapshot | `repo-update.v0` | A snapshot can be planned against but never applied to (§26.2); whether a patch output belongs there, as `ua apply --repo` has, is undecided | ua |

Where a producer-side fact is involved, a disagreement with the producer is reported before any
assumption is made.

## 5. Alternatives considered

- **Keep the notes.** No version moves, nothing to review. Rejected as an end state: the states
  are the contract's point and a note is not a contract. Accepted as the interim, because it
  changes no shape while the reviews run.
- **Refuse when there is no checkout** — exit 6 for `ua apply` without `--repo` and for every
  `ua update` plan. Rejected: a checkout-less overview is worth having (statuses, pegs, ceilings,
  and now the candidate sites with the reason there is no edit), and a refusal would hide it.
- **Bump `apply.v1` in place to carry candidates** without a version. Rejected: that is the
  silent contract change this proposal exists to avoid.

## 6. Questions for the reviewers

1. Is `packageId` right as always-present on a candidate, where `edits[].packageId` stays
   conditional? One rule for both is simpler; the conditional form is byte-stable for the
   variant-free corpus.
2. Should `kept` sites be candidates, or stay only in `note`? They are not waiting on anything —
   another site supersedes them — but a consumer that reconstructs "every site below the target"
   needs them.
3. Is a run-level `checkout` enough for `apply.v2`, given one run verifies at most one
   repository? The per-repo sweep (`--all-max`) verifies many, one per document — there the
   member is per document, which is why `repo-update.v1` carries its own.
4. For the packet (§2.4): lines as today, or open the HACP contract?
5. Of the companion changes (§4), which belong in this review and which wait?
