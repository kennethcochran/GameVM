# Issue tracker: GitHub Issues

Issues and tickets for this repo live on GitHub Issues (kennethcochran/GameVM) — for external intake and for the project's own work alike. A behavior slice's spec is the failing test files, not markdown; a nonfunctional slice's spec instead states acceptance criteria and how the result will be observed, with no failing tests. (Decision, 2026-11-12: GitHub is the tracker for more than outside requests and bug reports; this supersedes the former local-markdown tracker under `.scratch/`.)

## Conventions

- One feature or slice per issue. A slice issue carries the slice's narrative: what it delivers, its status, and its spec (failing tests for a behavior slice; acceptance criteria and how the result will be observed for a nonfunctional slice).
- State is carried by the `kind:` / `state:` label taxonomy on the repo; triage roles use the label strings in `triage-labels.md`.
- Blocking is recorded in the issue body under a "Blocked by" heading listing the blocking issues; only those count as blockers. A ticket is unblocked when every issue in its Blocked by list is closed or merged with the dependency it blocked on actually delivered. A blocker closed without resolving the dependency (for example, closed as not planned) does not unblock the ticket: reassess it first — a new blocker, a scope change, or an explicit decision that the dependency is no longer needed. Links included for context (for example, to the map issue) are not blockers.
- Comments and conversation history live on the issue.

## Publishing to the issue tracker

Create the issue on GitHub with `gh issue create` (or the web UI), with the appropriate labels.

## Fetching a ticket

Read the GitHub issue (`gh issue view <number>`). The user will normally pass the issue number or link.

## Map operations

The **map** is a GitHub issue with one **child issue** per ticket.

- **Map**: a single issue whose body carries the Notes / Decisions-so-far / Fog and a task list of its child issues.
- **Child ticket**: its own GitHub issue, with the question in the body.
- **Blocking**: recorded in the child issue's body with links to the blocking issues.
- **Frontier**: scan the map's open child issues for ones that are open, unblocked, and unclaimed.
- **Claim**: say so in a comment on the child issue before starting work.
- **Resolve**: record the answer on the child issue, close it, and append a context pointer (gist + link) to the map issue's Decisions-so-far.

## External intake

External reports — user-reported bugs and suggested ideas — arrive as GitHub Issues too, and are triaged in place:

1. User files bug / idea → GitHub issue (unlabeled or `needs-triage`).
2. Triage categorises it (bug/enhancement) and applies state labels; if `wontfix`, the issue is closed.
3. If real, the issue itself becomes the tracked artifact for the work; a behavior slice's spec is failing test files (NUnit for unit behavior, Reqnroll for acceptance and end-to-end), committed red; a nonfunctional slice's spec instead states acceptance criteria and how the result will be observed, with no failing tests.

The GitHub issue is the live truth; there is no second local copy to drift.
