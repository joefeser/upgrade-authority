# Impact plan: Contoso.Core 3.0.0 → 3.1.0

## Summary
- Delta: Contoso.Core updated 3.0.0 → 3.1.0 (nuget)
- Repositories: 7 affected · 1 not-affected · 1 unknown
- Waves: 2 (2 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.Core, Contoso.Orphan) · assumed-same-repo
  - note: ASSUMPTION FLAGGED: versioning evidence differs within this unit (Contoso.Orphan = 1.x; Contoso.Core = independent 3.0.0 line) — single-unit grouping is an assumption, not evidenced shared release
  - note: changing the unit later is a deliberate golden-file change
- **tcon** · assumed-same-repo

### Wave 2 — ready
- Prerequisites:
  - core publishes Contoso.Core >= 3.1.0 (stated, not verified live)
- **cpx** · assumed-same-repo
  - note: edit sites: Directory.Packages.props (central, fans out to A.csproj/B.csproj)
- **ext** · assumed-same-repo
  - note: external — request/await
- **gappy** · assumed-same-repo
  - note: scheduled on the observed edge; unscanned area may surface additional work — tracked as a gap, not a blocker
- **multi** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Core (delta target); release unit core = Contoso.Core..Contoso.Orphan (one unit, assumption flagged) |
| tcon | affected | self | executable | package-evidence.v0, lockfile-rows.v2 | declared ×1 | transitive path tcon -> Contoso.Bus -> Contoso.Core reconstructed from tcon's own lockfile (Contoso.Bus direct; Contoso.Core transitive via Contoso.Bus) |
| cpx | affected | self | executable | package-evidence.v0 | declared ×1 | central package management: single pin edit in Directory.Packages.props fans out to A.csproj + B.csproj |
| ext | affected | external | external-request-await | package-evidence.v0, ownership.v0 | declared ×1 | direct reference to Contoso.Core (src/Vendor/Vendor.csproj); ownership.v0 declares ext = team-other (external to team-graph): rendered as coordination, NOT executable work for our team |
| gappy | affected | self | executable | package-evidence.v0, scan-coverage | declared ×1 | OBSERVED direct reference to Contoso.Core (src/G/G.csproj) — an observed reference is positive evidence of affected-ness; coverage gaps qualify HOW MUCH work is uncertain, they do not erase the observed edge |
| multi | affected | self | executable | package-evidence.v0, producer-evidence.v0 | declared ×1 | direct reference to Contoso.Core (same release unit as the delta target — unit-level republish affects Contoso.Core consumers) |
| arch | affected | self | archived-excluded | package-evidence.v0 | declared ×1 | ARCHIVED (operator annotation archived.v0) — this remote cannot take PRs, so no wave work is scheduled; classification and evidence are unchanged; the pin edit is an operator decision (restore, fork, or leave pinned); direct reference to Contoso.Core (src/Legacy/Legacy.csproj) |
| stale | unknown | self | unknown | package-evidence.v0 | declared ×1 | build evidence stale: deps.json closure is not verified for the current commit — neither exposure nor safety can be proven from it; classification unknown: coverage gaps or unresolved exposure — never not-affected without positive evidence |
| closed | not-affected | self | none | package-evidence.v0, lockfile-rows.v2, scan-coverage | declared ×2 | positive evidence: complete scan coverage AND closed's own lockfile closure (Newtonsoft.Json direct, no Contoso.Core row) — transitive exposure ruled out by lockfile evidence, not by absence-of-match |

## Uncertainty

### Gaps
- **core release coupling**: Contoso.Core carry independent 3.0.0 versioning; per-package shared-release semantics unevidenced in V0 inputs (see wave 1 notes)
- **gappy coverage**: scan gaps on packages-lock-group-unsupported: src/G/packages.lock.json target-framework group is unsupported — gappy still affected (observed edge) and scheduled; additional edges/work in the unscanned area remain unknown
