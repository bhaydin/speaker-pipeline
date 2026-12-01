# Speaker Pipeline — Go-Forward Plan (v2)

_Current priority updated 2026-11-30. The July audit and phases below record the earlier delivery sequence. The architecture and constraints in [BUILD_PLAN.md](BUILD_PLAN.md) still apply._

## Current priority — Speaker Pipeline in ChatGPT

Deliver a private Speaker Pipeline plugin for ordinary ChatGPT conversations and the **Conference Planning** project. The first release covers the read and write workflows below and brings the existing inventory into the live pipeline for day-to-day use.

The private Site plugin is deployed in Personal Pro and connects to the Azure pipeline using the Microsoft dashboard owner's identity. The owner tested typed requests in Conference Planning. A live plugin lookup and an edition decline were verified against the API, including the saved reason and a single history entry. [Connection and release runbook](chatgpt-planning.md)

The historical inventory has been imported. The frozen production comparison verified every reviewed edition, all nine data tables and zero further changes on a repeat preview. The owner can now use the reconciled inventory in ChatGPT. Remaining checks include a dictated request, a spoken lookup and update in Voice Live, and saving the project instructions in Conference Planning.

### First-release workflows

| Request in chat or voice | Expected behavior |
| --- | --- |
| “What's open in the next two weeks?” | Search live opportunities and show confirmed open CFPs with deadlines, time zones, board status and organizer links. Label unknown or rolling cutoffs and flag conflicting deadline evidence. |
| “Help me work through my backlog.” | Filter and sort by owner priority, status and deadline. Show why a lead is on the board and surface its notes, proposed talk angle and next action. |
| “Make this priority 1 and use the agent evals talk.” | Save an owner priority and proposed talk angle that are visible in both chat and the dashboard. Keep an unranked option and preserve the pipeline's separate recommendation. |
| “Pass on this edition because the travel is too far.” | Move the identified edition to Not pursuing, record the owner's reason and show the saved result. Use permanent suppression only when explicitly requested. |
| “Let's do this next year.” | Defer the current edition and record the target year or edition. Keep the revisit visible on the backlog while dates are unknown and surface it when the next CFP opens. Preserve the current edition's history. |
| “Add this CFP from its URL.” | Use the existing ingestion path. Identify the event edition, extract the dates and CFP details, check for a duplicate and report whether the lead was added, matched or needs review. |
| “Save this note,” “I'm drafting it,” or “I submitted this talk.” | Save notes and update the applicable backlog state. Record a factual per-talk submission or outcome when explicitly confirmed and the required details are present. Preserve the distinction between intent and an actual submission. |

Support typed requests, dictation and conversational [ChatGPT Voice Live](https://help.openai.com/en/articles/20001274-chatgpt-voice) where the connection is available. Voice requests use the same tools and validation. If ChatGPT requires approval on web or mobile, complete it on screen. Verify Voice Live with this particular plugin in the target workspace during the first release.

### Connection and shared state

- Provide a private, authenticated MCP endpoint through the existing API boundary. Use the current `/v1/opportunities` model and API clients for reads and writes. Reuse the local [MCP adapter](../src/SpeakerPipeline.Mcp/README.md) and ingestion code where applicable. Follow the [API boundary ADR](adr/0001-consumers-reach-data-through-the-api.md).
- Install the private Site plugin in the Personal Pro workspace that contains Conference Planning. Link the existing Microsoft dashboard owner using the account chooser. Verify that the owner can save a change through the plugin and that a different Microsoft account is denied. [Hosting a plugin with ChatGPT Sites](https://help.openai.com/en/articles/20001547-hosting-a-plugin-with-chatgpt-sites)
- Keep board updates, priorities, notes and follow-ups in one authoritative pipeline. Resolve ambiguous names or editions before writing. Carry the owner identity into the audit record and use the API's concurrency and idempotency protections for retried or stale requests.

### One-time inventory reconciliation

- Start with the private planning workbook and the reconciliation against the live pipeline. Use the workbook as the baseline for owner priorities, talk angles, decisions and historical coverage. Include workbook-only leads and retain genuine new pipeline leads absent from the workbook.
- Preserve recorded owner passes, deferrals, engagements and newer explicit decisions. Flag genuine conflicts where the chronology or intent is unclear. Treat a closed CFP, an automated recommendation and an owner decline as distinct facts. Keep closed and declined history searchable.
- Match by event edition using organizer URLs, dates, location and confirmed aliases. Preview additions and updates, resolve ambiguous matches, and verify retained data and repeatability before applying the import. Keep the source workbook and real records out of Git.

### Implementation order for the first release

| Order | Deliverable | Verification |
| --- | --- | --- |
| 1 | Extend the opportunity model, shared storage, API and dashboard with owner priorities, notes, talk angles, edition decisions and next-year follow-ups. Record confirmed submissions against a specific talk. | A dashboard edit is visible through the API. Stale and repeated writes preserve the saved decision and its history. |
| 2 | Reuse edition matching and organizer evidence for manual URL intake and scheduled discovery. Add backlog, open-CFP, history and revisit queries. | A rolling URL can identify a later edition. An ambiguous match requires a choice. Repeating a completed intake returns its original result. |
| 3 | Expose the workflows through the private Site plugin and add Microsoft account selection. Build the private import preview and recovery tools alongside the API. | Verify owner and wrong-account cases, replay and recovery using synthetic data, and preview the private workbook against the live board. |
| 4 | Promote the tested API and Functions packages through the existing release workflow, publish the matching private Site, then apply reviewed inventory changes from a fresh frozen backup. | Verify a real plugin write in the dashboard, all retained records, repeatability, and recovery evidence. Keep unresolved workbook rows for review. |
| 5 | Test ordinary and project chats on the owner's Personal Pro account. Add the instructions to Conference Planning after those checks pass. | Complete the typed, dictated and Voice Live acceptance scenarios below. |

### Release acceptance

1. In a new ordinary chat and a new Conference Planning chat, sign in as the owner and verify the open CFP list, deadlines and board statuses against the dashboard.
2. Verify spoken lookup and a spoken backlog update through Voice Live on the intended surface. Verify typed and dictated requests as well, including any on-screen approval ChatGPT presents.
3. Set priority and a talk angle, decline an edition, schedule a revisit, save a note, add a lead from a URL and record a confirmed submission. Verify each result in the dashboard or API. Test an ambiguous match, duplicate URL, stale write and retry with controlled records.
4. Reconcile the import preview against both sources, verify a repeat run creates no duplicates, and confirm owner decisions and new leads remain visible after import.
5. Update the Conference Planning project's instructions once the connection and end-to-end checks pass.

---

## 1. Audit verdict

Milestones 1–2 of `docs/BUILD_PLAN.md` are **complete**. Milestone 3 is **built but underperforming**. Milestone 5 assets (evals, goldens, OTel, ADRs, CI/CD) are **ahead of schedule**. Milestone 4 (calendars) is **not started, as planned**.

The observed symptoms — "not picking up new engagements" and "recommendations don't make sense" — trace to three code-level root causes, not missing capability:

| # | Root cause | Where | Effect |
|---|---|---|---|
| RC1 | Watchlist unconfigured; all discovery flows through 10 Google PSE snippet queries biased to `site:sessionize.com` | `infra/functions.settings.json`, `DiscoveryOptions.Watchlist` | Stale/duplicate/closed CFPs; violates the project's own "never trust snippets" rule |
| RC2 | Whole-page regex strip + 12K char cap starves the extractor; sub-floor candidates dropped silently | `WatchlistSource.Normalize()`, `MinConfidence` | Real events discarded invisibly; system looks dead |
| RC3 | Scoring prompt receives event + talks only — no committed engagements, blackouts, or load | `ScoringRubric.BuildUserPrompt()` | Rubric demands calendar/congestion awareness the model cannot have; verdicts feel arbitrary |

**July sequencing:** Improve discovery (Phase A) and scoring context (Phase B), then resume the original Milestone 4 (Phase C).

---

## 2. Phase A — Fix the fuel line  _(July estimate: 3–4 evenings)_

### A1. Structured-feed adapter: confs.tech  _(highest signal, zero fragility)_

- New `ConfsTechSource : ISourceAdapter` in `SpeakerPipeline.Agents.Discovery`.
- Data: raw JSON from GitHub `tech-conferences/conference-data`, path pattern
  `conferences/{year}/{topic}.json`. **Verified live 2026-07-05.** Fields include
  name, url, startDate/endDate, city, country, online, and (on many entries)
  `cfpUrl` + `cfpEndDate`.
- Topics to pull: `dotnet`, `ai` (or `data` + `devops` as configured), current year + next year.
- Client-side filters (config-driven):
  - Geo bias: US default; weight Midwest metros up; exclude non-US unless `online: true`.
  - Drop events with `startDate` in the past or CFP already closed.
- Because the payload is structured, **bypass LLM extraction entirely** — map JSON → `ExtractedEvent` with confidence 9. Zero tokens, zero scraping risk.
- Add `SourceSeenOn.ConfsTech` enum value; trust level between Sessionize and official page.
- Same reconcile path as today (idempotent, DoNotResurface honored).

### A2. Manual ingestion lane  _(answers "can I feed it external searches?")_

- **MCP tool** `ingest_event(url, note?)` in a new `EventTools.cs`:
  1. Fetch URL via existing `WatchlistSource` fetch/normalize path.
  2. Run existing LLM extraction with a **lower floor (2)** — a human vouched for it.
  3. Reconcile into tracker; queue for scoring; return the extracted summary so the calling AI session can confirm.
- **Telegram command** `/track <url> [note]` → same path via the API.
- **API endpoint** `POST /events/ingest { url, note }` — both surfaces call this; logic lives once.
- Usage pattern this unlocks: any Claude/ChatGPT research session ("find me AI CFPs closing this month") ends with the assistant calling `ingest_event` per keeper. External research becomes pipeline state instead of chat scrollback.

### A3. Funnel visibility  _(kill the silent drops)_

- Extend `DiscoveryResult`/digest to a per-run funnel: `targets → fetched → extracted → passedFloor → new/updated`, with per-drop reason codes (`fetch_failed`, `not_event`, `low_confidence:N`, `do_not_resurface`, `unchanged`).
- **Quarantine tier:** candidates scoring `floor-2 .. floor-1` are written with `DecisionCategory=Quarantine` instead of dropped. Weekly digest lists them; Telegram `/promote <slug>` re-runs extraction at low floor and sends to scoring.
- Digest gains one line: token + search-query spend for the run (cost lever visibility).

### A4. Search & extraction tuning

- PSE queries: add `dateRestrict=m2` via `SearchOptions`; retire the three pure-snippet (non-`site:`) queries; add 2–3 aggregator-targeted queries (e.g. `site:sessionize.com inurl:cfs "2026"`).
- `Normalize()`: prefer `<main>`/`<article>` content when present before whole-page strip; raise cap 12K → 24K chars (still cheap on a nano-class model).
- Keep one-attempt/no-retry degradation posture — unchanged.

**Phase A exit test:** a scheduled run produces ≥5 genuinely new, currently-open, topic-relevant candidates in the digest, with a funnel report showing where the rest went; `/track` on a pasted Sessionize URL lands a scored event in under a minute.

---

## 3. Phase B — Make recommendations make sense  _(~2 evenings)_

### B1. Pipeline context in the scoring prompt

- Extend `BuildUserPrompt(event, talks, context)` with a `PipelineContext` block:
  - Committed engagements within ±8 weeks of the candidate (name, dates, EffortClass).
  - Blackout ranges within ±4 weeks.
  - Count of NewTopic-class preps currently in flight this month and next.
  - Existing DecisionLabel if the event was scored before, with date.
- API: `GET /pipeline/context?window=...` assembles this server-side (one query set, cached per run).
- **Update goldens** in `SpeakerPipeline.Agents.Scoring.Evals` to include context blocks — the eval suite is the safety net for this prompt change; treat a goldens diff as part of the PR.

### B2. Re-score triggers

- Tracker-maintenance timer re-queues scoring when: CFP deadline enters 14-day window; event fields materially change; a new Blackout overlaps a `SubmitNow`/`Monitor` event.
- Scoring digest distinguishes **new verdicts** from **changed verdicts** (verdict flips are the interesting signal).

### B3. Deadline urgency wiring

- Urgent notification path (already present in `NotificationPolicy`) fires on: `SubmitNow` + deadline <7 days. Confirm policy covers verdict-flip-to-SubmitNow.

**Phase B exit test:** a synthetic event colliding with a committed engagement scores `Pass/Monitor` with a rationale naming the conflict; the same event with a clear calendar scores `SubmitNow`. Both as eval goldens.

---

## 4. Phase C — Conflict engine  _(original Milestone 4, resequenced)_

1. **C1 Blackouts-first conflict check** (no new auth): Conflict evaluation inside tracker maintenance using the existing Blackouts table + committed engagements. Sets `FamilyConflictFlag`/`PrepConflictFlag` consumed by B1's context block.
2. **C2 Google Calendar** read-only OAuth connector (thin/disposable — the Workspace→M365 migration will delete it).
3. **C3 Concurrency M365** delegated Graph `Calendars.Read` + daily health probe + urgent re-auth alert. Documented upgrade path to app permissions.
4. **C4 Import-suggestion flow:** detected vacation blocks in work calendar → Telegram suggestion → approved entries written to Blackouts (portable system of record).

---

## 5. Phase D — Polish & optional lanes

- Azure Monitor workbook: scan health, funnel trends, token/search spend, decision distribution.
- Quarantine review UX improvements based on real use.
- TeamsLane (Haydin.ai) after domain migration; OpenClaw/local surface as Phase-2 demo.
- MVP evidence capture: screenshot funnel dashboards, eval diffs, and cost data as you go — this phase writes the Foundry MVP submission for you.

---

## 6. July feature scope

**July scope:** structured feeds (confs.tech), manual URL ingestion (MCP + Telegram), funnel/quarantine visibility, context-aware scoring, re-score triggers, blackout/calendar conflict engine, digest + urgent notifications, evals as change-gate.

**Explicitly out (unchanged from v1):** CFP submission automation; WhatsApp; automated AI-memory export (monthly reminder + MCP injection instead); per-site scraping frameworks; anything that couples state or identity to the Concurrency tenant.

---

## 7. Claude Code kickoff prompts (one per phase)

Phase A:

```text
Read docs/BUILD_PLAN.GO_FORWARD.md Phase A and docs/BUILD_PLAN.md constraints. We are
building A1–A4 only. Before code: give me the commit plan, the new
ISourceAdapter surface for ConfsTechSource, the ingest endpoint contract, and
the funnel/quarantine model changes. Note: confs.tech JSON maps straight to
ExtractedEvent — no LLM call for that source. Stop after the plan.
```

Phase B:

```text
Read docs/BUILD_PLAN.GO_FORWARD.md Phase B. We are adding PipelineContext to scoring.
Before code: show the PipelineContext record, the BuildUserPrompt change, the
/pipeline/context endpoint, and the goldens you will add/modify in
SpeakerPipeline.Agents.Scoring.Evals. Goldens diff ships in the same PR.
Stop after the plan.
```
