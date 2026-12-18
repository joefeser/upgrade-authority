# Impact plan: Contoso.C1 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.C1 updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 2 affected · 0 not-affected · 0 unknown
- Waves: 2 (1 ready, 1 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.C1, Contoso.C2, Contoso.C3, Contoso.C4) · assumed-same-repo
  - note: current publication state cited from producer-evidence.v0 (fixture-declared)
  - publication: Contoso.C3=unpublished

### Wave 2 — conditional
- Prerequisites:
  - core publishes Contoso.C3 (cite: producer-evidence.v0 Contoso.C3 publicationStatus = unpublished; stated, not verified live)
- Condition: awaiting publication of Contoso.C3: producer-evidence.v0 declares Contoso.C3 publicationStatus = unpublished — app's wave can never be 'ready' while the sidecar says unpublished
- **app** · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.C1 (delta target); release unit core = Contoso.C1..Contoso.C4 (one unit, assumption flagged) |
| app | affected | self | executable | package-evidence.v0 | declared ×1 | direct references to Contoso.C1 and Contoso.C2 and Contoso.C3; the delta targets Contoso.C1 |

## Uncertainty

### Gaps
- **core release coupling**: Contoso.C4 carry independent 2.0.0 versioning; per-package shared-release semantics unevidenced in V0 inputs (see wave 1 notes)
