# Impact plan: Contoso.Core 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.Core updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 1 affected · 1 not-affected · 0 unknown
- Waves: 1 (1 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.Core) · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Core (delta target) |
| svc | not-affected | self | none | package-evidence.v0, lockfile-rows.v2, scan-coverage | declared ×2 | positive evidence: complete scan coverage AND svc's own lockfile closure (Contoso.Bus direct, no Contoso.Core row) — transitive exposure ruled out by lockfile evidence, not by absence-of-match |

## Uncertainty
None.
