# Impact plan: Contoso.X 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.X updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 2 affected · 0 not-affected · 0 unknown
- Waves: 2 (2 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.X, Contoso.Y) · assumed-same-repo
  - note: shared compilation observed; shared-release NOT evidenced (no publication/versioning evidence per package)

### Wave 2 — ready
- Prerequisites:
  - core publishes Contoso.X >= 1.1.0 (stated, not verified live)
- **app** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.X (delta target) via producer-evidence.v0; release unit core = Contoso.X..Contoso.Y |
| app | affected | self | executable | package-evidence.v0 | declared ×1 | direct references to Contoso.X and Contoso.Y; the delta targets Contoso.X |

## Uncertainty
None.
