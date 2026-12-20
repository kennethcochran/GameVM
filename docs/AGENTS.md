# GameVM Agent Instructions — docs/

For agents working under `docs/`. Supplements the
[root AGENTS.md](../AGENTS.md).

## Rules

1. **No aspirational docs.** `docs/` describes what exists. Behavior
   that does not exist yet is specified as failing tests (NUnit for
   unit behavior, Reqnroll for acceptance/end-to-end) and tracked as
   GitHub Issues — never as a doc describing it as if it existed.
   Exception: ADRs in `docs/adr/` record decisions, which are often
   about future behavior; that is their job. A non-ADR doc recording
   an approved decision may describe the decided behavior if it
   states plainly at the top that it is not yet implemented.
2. **Glossary changes only on vocabulary change** — a new term, a
   sharpened definition, a synonym to avoid. API, pipeline, and
   invariant changes go in `docs/` and ADRs, never the glossary.
3. **Use glossary terminology exactly** (root rule); documentation
   is where synonym drift does the most damage.
4. **Keep docs current** with semantic code changes — see
   [DOC-IMPACT.md](DOC-IMPACT.md).

Style: [architecture/DocumentationStandards.md](architecture/DocumentationStandards.md).
Update [README.md](README.md) when adding a section. Decisions:
[adr/](adr/). Vocabulary: [../GLOSSARY.md](../GLOSSARY.md).
