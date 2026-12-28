# Impact plan: Contoso.Core 1.0.0 → 1.1.0

## Summary
- Delta: Contoso.Core updated 1.0.0 → 1.1.0 (nuget)
- Repositories: 1 affected · 0 not-affected · 1 unknown
- Waves: 1 (1 ready, 0 conditional, 0 provisional)

## Waves

### Wave 1 — ready
- Prerequisites: none
- **core** (publishes Contoso.Core) · assumed-same-repo

## Repositories
| Repo | Classification | Ownership | Action | Evidence | Confidence | Why |
|---|---|---|---|---|---|---|
| core | affected | self | executable | producer-evidence.v0 | fixture-declared ×1 | produces Contoso.Core (delta target) |
| svc | unknown | self | unknown | package-evidence.v0 | declared ×1 | build evidence stale: deps.json closure is not verified for the current commit — neither exposure nor safety can be proven from it; classification unknown: coverage gaps or unresolved exposure — never not-affected without positive evidence |

## Uncertainty
None.
