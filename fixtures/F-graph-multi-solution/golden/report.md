# Impact plan: Contoso.Plat.A 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.Plat.A updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 2 affected · 0 not-affected · 0 unknown
- Waves: 2 (2 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **plat** (publishes Contoso.Plat.A, Contoso.Plat.B) · assumed-same-repo
  - note: shared compilation observed; shared-release NOT evidenced (no publication/versioning evidence per package)

### Wave 2 — ready
- Prerequisites:
  - plat publishes Contoso.Plat.A >= 1.1.0 (stated, not verified live)
- **app** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| plat | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Plat.A (delta target) via producer-evidence.v0; release unit plat = Contoso.Plat.A..Contoso.Plat.B |
| app | affected | self | executable | package-evidence.v0 | declared ×1 | direct reference to Contoso.Plat.A (src/App/App.csproj) |

## Uncertainty
None.
