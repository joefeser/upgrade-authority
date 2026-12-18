# Impact plan: Contoso.Core 2.0.0 → 2.1.0

## Summary
- Delta: Contoso.Core updated 2.0.0 → 2.1.0 (nuget)
- Repositories: 2 affected · 0 not-affected · 0 unknown
- Waves: 2 (2 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.Core, Contoso.Core.Compat, Contoso.Infra, Contoso.Text) · assumed-same-repo
  - note: ASSUMPTION FLAGGED: versioning evidence differs within this unit (Contoso.Infra = 1.x; Contoso.Core = independent 2.0.0 line; Contoso.Text = independent 3.2.0 line) — single-unit grouping is an assumption, not evidenced shared release
  - note: changing the unit later is a deliberate golden-file change

### Wave 2 — ready
- Prerequisites:
  - core publishes Contoso.Core >= 2.1.0 (stated, not verified live)
- **api** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Core (delta target); release unit core = Contoso.Core..Contoso.Text (one unit, assumption flagged) |
| api | affected | self | executable | package-evidence.v0 | declared ×1 | direct reference to Contoso.Core (src/Api/Api.csproj) |

## Uncertainty

### Gaps
- **core release coupling**: Contoso.Core carry independent 2.0.0 versioning; Contoso.Text carry independent 3.2.0 versioning; per-package shared-release semantics unevidenced in V0 inputs (see wave 1 notes)
