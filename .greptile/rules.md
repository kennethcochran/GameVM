# Review rules

- Silent miscompilation is the worst defect class in this project. A change
  that can make the compiler emit wrong code without an error — dropped
  carries, silent narrowing, wrong branch selection, caller state
  overwritten — outranks every other finding.
- Semantics are defined once in the IR and are identical on every backend.
  Flag backend-specific semantic divergence and any lowering that narrows a
  value where the result is not provably within the narrower width. The
  compiler may warn about cost; it must never silently narrow or veto.
- Comments express only what the code cannot: why something is written a
  certain way, or why one design was chosen over another. Flag comments
  that restate the code, and do not ask for XML documentation comments.
- Documentation must not describe behavior that is not implemented.
  Architecture Decision Records under `docs/adr/` are exempt: they record
  decisions and guidance for future work, so forward-looking content is
  their purpose. For ADRs, restrict findings to factual errors, broken or
  non-relative links, and internal inconsistencies. A non-ADR doc whose
  subject is an approved decision or guidance for future work may describe
  the decided behavior, provided it states plainly at the top that the
  behavior is not yet implemented; flag a forward-looking doc only when
  that notice is missing.
