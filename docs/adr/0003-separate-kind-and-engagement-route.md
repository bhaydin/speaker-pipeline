# 0003. Separate opportunity kind from engagement route

- **Status:** Proposed
- **Date:** 2026-12-31
- **Deciders:** Brian Haydin

## Context

The existing event type mixes venue and format. Older readers parse a fixed
set of values. A podcast invitation and an open conference call have different
next steps even when both are virtual. A review date is an owner reminder.

## Decision

Keep EventType compatible. Add optional opportunity kind, engagement route,
review-by date and review cadence to edition facts. Kinds include conference,
industry conference, executive stage, podcast or show, community call and
workshop. Routes include open call, standing application, organizer inquiry,
invitation and sponsor-only. Missing values on older editions stay unknown.

A route without a CFP uses its own review date and positive cadence in days.
Display it in the dashboard and planning backlog, separate from closing or
overdue deadlines. Score audience fit and recommend an appropriate next step.
Sponsor-only defaults to pass. Outreach and submissions always require the owner.

## Consequences

The API remains the sole storage boundary. Use additive optional properties,
omit missing fields, keep the legacy event type readable and preserve new fields
when old clients refresh facts. Keep review dates out of CFP filters. A rollback
can hide new classification without rewriting history. A rubric revision
invalidates prior decisions and requires bounded rescoring.

## Alternatives considered

Extending the closed legacy enum breaks older readers. Using a fabricated
deadline creates false urgency and unreliable reporting.

## References

- [Opportunity coverage](https://github.com/bhaydin/speaker-pipeline/issues/73)
- [Discovery management](../discovery-management-backlog.md)
