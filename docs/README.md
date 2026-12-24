# GameVM Documentation

GameVM is a high-performance **cross-compiler toolchain** for retro gaming development. It compiles modern, high-level languages (Pascal, C#, …) down to optimized native binaries for 2nd–5th generation gaming consoles.

## Documentation model

GameVM documentation keeps agents and humans on the same page and prevents aspirational drift:

| Where | What it holds |
|---|---|
| [`GLOSSARY.md`](../GLOSSARY.md) | Shared vocabulary: canonical term definitions and avoided synonyms. Vocabulary only, no implementation detail. |
| [`docs/adr/`](adr/) | Architectural Decision Records — immutable `why` records (e.g. SoA over OOP AST). |
| GitHub Issues | In-flight planned work — one issue per feature or slice. (A behavior slice's spec is the failing test files; a nonfunctional slice's spec states acceptance criteria and how the result will be observed, with no failing tests.) |

> `docs/` is strictly **what exists**, with two exceptions: ADRs, and documents recording an approved decision that state plainly at the top that the behavior is not yet implemented. Planned work otherwise lives as failing test files for a behavior slice (tracked as GitHub issues) until implemented; a nonfunctional slice's spec instead states acceptance criteria and how the result will be observed, with no failing tests. See [`docs/AGENTS.md`](AGENTS.md) and [`docs/DOC-IMPACT.md`](DOC-IMPACT.md).

## Documentation in this directory

- **`adr/`** — Architectural Decision Records.
- **`agents/`** — agent/skill configuration (`issue-tracker.md`, `triage-labels.md`, `domain.md`).
- **`api/`** — API reference. (Currently empty of live content; the implemented API is stated by the code and its XML doc comments.)
- **`architecture/`** — cross-cutting reference & process guides (behavior spec, documentation standards, SDD workflow).
- **`compiler/`** — reference notes on the IR pipeline and platform implementation reality.
- **`platforms/`** — hardware capability catalog and the per-console system reference specs (`specs/`).

## Where to look first

- **What the code is today** → the code and its tests; vocabulary in [`GLOSSARY.md`](../GLOSSARY.md)
- **What's planned** → GitHub Issues
- **Why a decision was made** → [`docs/adr/`](adr/)

## Key references

- **Architecture reality** → [`architecture/`](architecture/) and [`compiler/`](compiler/).
- **Platform hardware specs** → [`platforms/specs/`](platforms/specs/) (NES, PS1, Atari, Sega, …).
- **Error handling** → stated by the code (`GameVmException` and the semantic analyzer); decisions in [`adr/`](adr/).

## Contributing

Follow the [Documentation Standards](architecture/DocumentationStandards.md) and the mandatory rules in [`docs/AGENTS.md`](AGENTS.md). Every code change that touches public surface must update the relevant documentation in the same commit.