# Impact plan: Contoso.Amb 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.Amb updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 2 affected · 0 not-affected · 1 unknown
- Waves: 2 (2 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.Amb, Contoso.Clash, Contoso.Dual, Contoso.ScanClash) · assumed-same-repo
  - note: ASSUMPTION FLAGGED: versioning evidence differs within this unit (Contoso.Amb..Contoso.Dual = 1.x; Contoso.Clash = independent 2.0.0 line; Contoso.ScanClash = independent 9.9.9 line) — single-unit grouping is an assumption, not evidenced shared release
  - note: changing the unit later is a deliberate golden-file change

### Wave 2 — ready
- Prerequisites:
  - core publishes Contoso.Amb >= 1.1.0 (stated, not verified live)
- **app** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Amb (delta target); release unit core = Contoso.Amb..Contoso.ScanClash (one unit, assumption flagged) |
| app | affected | self | executable | package-evidence.v0 | declared ×1 | direct reference to Contoso.Amb (src/App/App.csproj) |
| other | unknown | self | unknown | package-evidence.v0 | declared ×1 | classification unknown: coverage gaps or unresolved exposure — never not-affected without positive evidence |

## Uncertainty

### Gaps
- **core release coupling**: Contoso.Clash carry independent 2.0.0 versioning; Contoso.ScanClash carry independent 9.9.9 versioning; per-package shared-release semantics unevidenced in V0 inputs (see wave 1 notes)
