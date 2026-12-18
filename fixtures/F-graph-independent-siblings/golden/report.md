# Impact plan: Contoso.Sib.P1 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.Sib.P1 updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 2 affected · 0 not-affected · 0 unknown
- Waves: 2 (2 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.Sib.P1, Contoso.Sib.P2, Contoso.Sib.P3, Contoso.Sib.P4, Contoso.Sib.P5, Contoso.Sib.P6, Contoso.Sib.P7, Contoso.Sib.P8, Contoso.Sib.P9, Contoso.Sib.P10) · assumed-same-repo
  - note: ASSUMPTION FLAGGED: versioning evidence differs within this unit (Contoso.Sib.P1..Contoso.Sib.P8 = 1.x; Contoso.Sib.P9,Contoso.Sib.P10 = independent 2.5.1 line) — single-unit grouping is an assumption, not evidenced shared release
  - note: changing the unit later is a deliberate golden-file change

### Wave 2 — ready
- Prerequisites:
  - core publishes Contoso.Sib.P1 >= 1.1.0 (stated, not verified live)
- **app** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Sib.P1 (delta target); release unit core = Contoso.Sib.P1..Contoso.Sib.P10 (one unit, assumption flagged) |
| app | affected | self | executable | package-evidence.v0 | declared ×1 | direct reference to Contoso.Sib.P1 (src/App/App.csproj) |

## Uncertainty

### Gaps
- **core release coupling**: Contoso.Sib.P9/Contoso.Sib.P10 carry independent 2.5.1 versioning; per-package shared-release semantics unevidenced in V0 inputs (see wave 1 notes)
