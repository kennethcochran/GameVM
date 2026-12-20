# GameVM Agent Instructions

## Project Overview

**GameVM** is a cross-compiler toolchain designed for retro video game development. It enables developers to write games in modern, high-level languages (Pascal, C, etc.) and compile them to optimized **native machine code** for 2nd-5th generation gaming consoles (NES, SNES, Genesis, N64, PlayStation, Atari 2600, etc.).

### Key Characteristics
- **Host/Target Philosophy**: Complex analysis/optimization happens on modern hosts; output is tailored binaries (ROM)
- **Multi-stage IR Pipeline**: HLIR (High-Level) → MLIR (Mid-Level) → LLIR (Low-Level)
- **Platform-Agnostic**: Single codebase supports multiple retro hardware platforms
- **Early Development**: Project is in active development, not production-ready

## High-Level Rules (MUST ALWAYS FOLLOW)

1. **Update documentation** with every semantic code change. See [docs/DOC-IMPACT.md](docs/DOC-IMPACT.md) for a checklist on *which* documentation to update.
2. **Follow code standards** and architecture conventions. See [src/AGENTS.md](src/AGENTS.md).
3. **Add tests** for any functional change. See [test/AGENTS.md](test/AGENTS.md).
4. **Run SonarQube checks** after making changes. See the SonarQube section below.

### Nested Agent Instructions

- [src/AGENTS.md](src/AGENTS.md) — compiler architecture, development guidelines, code standards, common tasks
- [docs/AGENTS.md](docs/AGENTS.md) — documentation update rules, spec workflow, documentation references
- [test/AGENTS.md](test/AGENTS.md) — testing strategy

## SonarQube Integration — Practical Usage (MUST FOLLOW)

### GUIDE Phase — Before Generating Code
On **free tier SonarCloud**, Context Augmentation tools (`get_guidelines`, `get_current_architecture`) are unavailable. Instead:
1. **Reference project standards manually** - Review `/docs/compiler/` and `/docs/platforms/specs/` for language/platform guidance
2. **Check recent commits** for patterns - Use `git log -p -S "<pattern>" -- src/` to find similar implementations
3. **Locate existing code with grep/glob** - Use file search for similar functionality before implementing
4. **When changing architecture/dependencies** - Focus on architecture-independent optimizations first (MLIR level)

### VERIFY Phase — After Generating Code
Use a **combined MCP + CLI approach** based on what's available:

1. **Read Phase**: Load current state of relevant source files

2. **Analysis Phase** (use what's available):
   - **If MCP `run_advanced_code_analysis` is available** (paid tier):
     * Call with: filePath, branchName, fileScope (MAIN/TEST)
   - **Always available via CLI** (free tier):
     * `sonar list issues -p kennethcochran_GameVM --format table` - See all open issues
     * `sonar analyze --staged` - Analyze staged changes (secrets, deps, local analysis)
     * `sonar list issues -p kennethcochran_GameVM --resolved=false --format table` - Unresolved issues only
     * For specific files: `sonar analyze src/path/to/changes.cs` (analyze local changes)

3. **Evaluation & Remediation**:
   - **For HIGH/BLOCKER severity or SECURITY quality** (from any source):
     * Call `sonar show rule <RULE_KEY>` to get remediation guidance
     * Fix the issue according to rule description
   - **For CLI-detected secrets or dependency risks**:
     * Remove hardcoded secrets immediately
     * Update vulnerable dependencies per `sonar analyze dependency-risks` output

4. **Verification**:
   - Re-run `sonar analyze --staged` or `sonar list issues` to confirm fixes
   - Check quality gate: `sonar show quality-gate -p kennethcochran_GameVM`

### Nudge Coaching — Dogfooding (MUST FOLLOW)
We are dogfooding `nudge`, our .NET global tool that turns build diagnostics into coaching guides (`Why / Do this / AVOID`) for AI agents. It is installed via the repo tool manifest (`dotnet tool restore`):
1. After building, run: `dotnet tool run nudge -- --sln GameVM.sln` — or pipe a build log: `dotnet build 2>&1 | dotnet tool run nudge -- --stdin`.
2. For each rule in the report, read the **Why** (the rationale), follow **Do this**, and heed **AVOID** — it names the metric-gaming dodges (suppression, rule-dodging restructures) explicitly. Do not use them.
3. Fix the underlying issue the guide describes, then rebuild to confirm the diagnostic is gone because the code changed.
4. If a guide's advice is wrong, unhelpful, or missing for a rule you hit, file it at `kennethcochran/nudge` — that feedback is the point of dogfooding. (Current version: 0.0.0-alpha.0.6; expect rough edges.)

### WORKFLOW EXAMPLES
**Before implementing a feature**:
- Review similar implementations in codebase
- Check platform-specific constraints in `/docs/platforms/specs/`
- Implement following existing patterns

**After making changes**:
1. Run `sonar analyze --staged` to catch secrets, dependency risks, and basic issues
2. If MCP available: run `run_advanced_code_analysis` for deep analysis
3. For any findings: use `sonar show rule <RULE>` to understand fix
4. Fix HIGH/BLOCKER/SECURITY items before considering work complete
5. Verify with `sonar analyze --staged` again

### AVAILABLE TOOLS BY TIER
**Free SonarCloud (your current)**:
- CLI: `sonar analyze`, `sonar list issues`, `sonar show rule`, `sonar show quality-gate`, `sonar analyze secrets`, `sonar analyze dependency-risks`
- MCP (limited): `projects` toolset (basic project info), `rules` toolset (via `show_rule` if exposed), basic issue querying
- **NOT available**: `get_guidelines`, `get_current_architecture`, `run_advanced_code_analysis`, Sonar Vortex analysis

**Paid SonarCloud (Team/Enterprise)**:
- All CLI tools above
- Full MCP toolsets: `cag` (Context Augmentation), `analysis` (Agentic Analysis), plus all free-tier tools
- Enables full Guide/Verify workflow from the original article

### TROUBLESHOOTING
If SonarQube MCP shows "failed":
1. Verify `SONARQUBE_TOKEN` is exported in shell: `echo $SONARQUBE_TOKEN`
2. Restart opencode after exporting token
3. Check container logs: `docker logs sonarqube-mcp` (if running manually)
4. The server requires ~30-60s to initialize analyzers on first start

**Note**: The SonarQube MCP Server must be running (via Docker) for MCP directives to work.

## Common Pitfalls to Avoid
1. **Assuming 32-bit architecture**: Remember, targets range from 8-bit (Atari 2600) to 32-bit (N64)
2. **Ignoring memory constraints**: ROM/RAM is severely limited on retro platforms
3. **Forgetting register allocation**: Physical registers are scarce on 8/16-bit targets
4. **Platform-specific optimizations too early**: Focus on architecture-independent optimizations in MLIR first
5. **Missing width specifiers**: LLIR instructions require explicit width types
6. **Skipping documentation updates**: See [Documentation Update Rules](docs/AGENTS.md)
7. **Suppressing compiler warnings**: NEVER use `#pragma warning disable`, `#pragma warning restore`, or `.editorconfig` severity overrides for compiler warnings or SonarQube rules. There are two exceptions. First, ANTLR-generated parser/lexer/visitor/listener code in `src/*/ANTLR/` directories, where warnings 0162, 0219, 1591, 419, 1591 may be suppressed. Second, a tightly scoped `#pragma warning disable S1135` / `#pragma warning restore S1135` pair wrapped around a single TODO comment that names the slice that owns removing it; the pragma is permitted only until that slice lands (the MLIR-transition TODOs, for example, until that transition completes), and an unscoped or unnamed S1135 suppression is not permitted. All other suppression is forbidden — fix the root cause instead.

## Quick Links
- **GitHub Repository**: https://github.com/kennethcochran/GameVM
- **Main README**: [README.md](README.md)
- **License**: [Unlicense](LICENSE)
- **Code of Conduct**: [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)

## Getting Help
- Check existing documentation in `/docs/` directory
- Review test cases for usage examples
- Look at existing backend implementations for patterns
- Consult the issue tracker for known problems and discussions

## Agent skills

### Issue tracker

Work is tracked as GitHub Issues. The spec is the failing test files — NUnit (`test/GameVM.Compiler.*.Tests/`) for unit behavior, Reqnroll (`test/GameVM.Compiler.Specs/`) for acceptance and end-to-end — and failing spec tests are committed red: the spec requirement supersedes any local guard that runs tests or coverage checks, and the full-suite guard is enforced by the GitHub workflow, not locally. GitHub Issues is the tracker for external intake and the project's own work alike. See `docs/agents/issue-tracker.md`.

### Triage labels

Five canonical roles mapped 1:1 to label strings: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `GLOSSARY.md` + `docs/adr/` at repo root. See `docs/agents/domain.md`.

`GLOSSARY.md` is the project's ubiquitous language: every agent uses its terms, with its meanings, in code, tests, issues, and discussion, and does not drift to synonyms it lists under `_Avoid_`. It is a glossary and nothing else — no implementation detail, no spec, no scratch pad. The component that designs or proposes work (the domain-modeling step, before spec-writing) owns updating it: when a term is resolved or sharpened during design, update `GLOSSARY.md` inline at that moment, in the same change. Format: under `## Language` (grouped under subheadings when natural clusters emerge), each entry is `**Term**:` followed by a one-or-two-sentence definition of what the term IS, bolding other glossary terms it mentions, then an `_Avoid_:` line listing rejected synonyms. Only terms specific to this project belong; general programming concepts do not. There is deliberately no checker or test suite for this file — the format is enforced by these instructions and by review.

### Idea generation

Brainstorm features, improvements, and research topics for the compiler. See `.opencode/skills/idea-gen/SKILL.md`.


## Mandatory Pre-Commit Hooks (DO NOT DISABLE)

This repository uses client-side Git pre-commit hooks managed by [Husky.Net](https://github.com/alirezanet/Husky.Net). These hooks enforce critical quality gates before any code is committed. **You MUST NOT bypass or disable these hooks.**

### Pre-Commit Tasks (`.husky/task-runner.json`)

1.  **`nudge-coaching`**: Runs the `nudge` coaching guides over the build diagnostics. Fix the underlying issue each guide describes; do not use the metric-gaming dodges the guides name.

### Where the test and coverage guards live

The full test suite and the CRAP score check are **not** local pre-commit hooks. They run in the GitHub `Build & Test` workflow on pull-request events (opened, synchronize, reopened) and pushes to `main`, on all three platforms. A feature-branch push with no open pull request receives no test or CRAP check. A failing spec (red test files committed as the spec) is never blocked by a local test or coverage guard; the workflow reports it, and the pull request cannot merge until the suite is green. **The failing-spec requirement supersedes any local instruction or guard that runs tests or coverage checks.**

### Consequences of Disabling Hooks

Attempting to disable or bypass these hooks (e.g., using `git commit --no-verify`) will be considered a severe violation of project guidelines. The CI/CD pipeline will still enforce these checks, leading to build failures and requiring manual remediation. Your commits will be rejected.

### Purpose

These hooks exist to ensure:
- Code quality and test coverage are consistently high.
- Architectural decisions are recorded in `docs/adr/`; `GLOSSARY.md` holds shared vocabulary only and changes only when vocabulary does — implementation detail in it is a defect.
- The `docs/` folder accurately reflects the implemented state, not aspirational features.

If a hook fails, you **MUST** address the underlying issue by fixing the code or documentation, and then re-attempt the commit. Do not assume the hook is faulty; it reflects a real quality gap.
