# Platform Documentation [implemented]

This directory holds the **hardware capability catalog** for the retro platforms GameVM targets.

## Contents [implemented]

- **`specs/`** — per-console hardware reference specifications (Atari, Nintendo, Sega, NEC, SNK, and obscure systems). Each is a factual hardware/feasibility reference.
- **`specs/TEMPLATE.md`** — template for authoring new platform reference specs.
- [CapabilityProfiles.md](CapabilityProfiles.md) — the capability profile system: provisional L1/L2 levels (ADR-010), how levels are settled, and ISA mobility across levels.
- **`CapabilityProfilesReport.md`** — hardware capability comparison / analysis.

## Status [implemented]

The hardware catalog is reference material: it stays in `docs/`. The **Capability Profile *system*** (the L1–L7 `GV.Spec` hardware-contract mechanism) is planned work.

## Current implementation reality [implemented]

Only the **Atari 2600** backend is implemented today. All other systems in `specs/` are researched hardware targets — not yet generating ROMs.

## Adding a platform [implemented]

1. Add/have a reference spec in `specs/`.
2. Track the target's build as planned work in GitHub Issues.
3. Implement the backend; update this catalog when it ships.

See [Compiler docs](../compiler/README.md) for how the pipeline produces platform binaries.