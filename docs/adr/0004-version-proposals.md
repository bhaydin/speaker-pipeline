# 0004. Version proposals by edition and keep reviewer exports separate

- **Status:** Proposed
- **Date:** 2026-12-31
- **Deciders:** Brian Haydin

## Context

A speaker can consider several topics for one event or submit two variations
of the same talk. Feedback must identify the exact draft reviewed, and the
owner's private strategy must stay out of the material prepared for reviewers.
The existing submission record preserves confirmed actions.

## Decision

Keep edition-scoped proposal packages behind the owner planning API. Store
immutable revisions, feedback, owner decisions and explicit revision approval
in private Operations partitions using conditional writes and replayable
receipts. Generate public copy and reviewer briefs from separate allowlists
of shareable fields chosen for that revision.

## Consequences

Each package can refer to existing talk identities or a provisional concept.
Editing approved copy creates a fresh draft. Older reviews and approvals
remain attributable to the original revision. Factual submission recording
continues through the separate confirmation workflow.

Research files can remain private and be referenced from a revision.
Reviewers receive only the requested export. The API never sends messages
or publishes drafts. Backup and recovery must retain the private Operations
partitions along with the proposal history.

## Alternatives considered

- A single mutable opportunity note loses the approved wording and the
  evidence available to each reviewer.
- Private files remain useful for research and portable drafts. They cannot
  alone enforce shared version checks or link decisions to exact revisions.
- Treating drafts as submissions would mix speculative work with factual
  outcomes and distort planning reports.

## References

- [Planning identities and owner evidence](0002-preserve-planning-identities.md)
- [Proposal revisions and feedback](https://github.com/bhaydin/speaker-pipeline/issues/85)
