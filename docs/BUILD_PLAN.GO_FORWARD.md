# Speaker Pipeline — Go-Forward Plan (v2)

_Iteration assessment updated 2026-12-04. Discovery management assessment added 2026-12-08. The July audit and phases below record the earlier delivery sequence. The architecture and constraints in [BUILD_PLAN.md](BUILD_PLAN.md) still apply._

## Discovery management assessment — December 8, 2026

A read-only review of the production board, run records and source settings on December 8 asked what kinds of speaking opportunity the pipeline misses. The tasks are in the [discovery management backlog](discovery-management-backlog.md), identified DM-01 to DM-18. The edition-level analysis is private.

- **Scoring does not keep pace.** The December 7 run had 234 candidates and scored 20, all declined records with closed calls. Of 12 in-play opportunities due within 14 days, one has a scoring decision. Never-scored records are ordered by earliest deadline, including expired ones, and a calendar change or month rollover invalidates every cached decision. [Scoring agent](../src/SpeakerPipeline.Agents.Scoring/ScoringAgent.cs) · [Scoring input](../src/SpeakerPipeline.Agents.Scoring/ScoringInput.cs)
- **Discovery loses candidates without a record.** Seven runs logged 75 edition-review drops as a counter, with no name or URL kept. All 54 discovery runs since mid-October report `Degraded`. Directory-created records carry no source. [Discovery agent](../src/SpeakerPipeline.Agents.Discovery/DiscoveryAgent.cs)
- **Imported records lack evidence.** Of 125 in-play records, 94 have no CFP URL and 83 have CFP status `Unknown`. Three rechecks a run cannot confirm the 42 in-play deadlines inside 60 days.
- **Two kinds of opportunity are absent.** The board holds no manufacturing, financial-services or legal industry stage and no rolling community call. `EventType` has no value for either, and the rubric has no audience factor. [Enums](../src/SpeakerPipeline.Core/Enums.cs) · [Rubric](../src/SpeakerPipeline.Agents.Scoring/ScoringRubric.cs)
- **Regional conferences reach the board by hand.** One tracked series was first recorded 49 days after its call closed. Restoring search under [issue 62](https://github.com/bhaydin/speaker-pipeline/issues/62) addresses part of this; a series calendar addresses the rest.

### Effect on the December 7–18 iteration

Item 1 continues under issue 62; DM-08 and DM-11 add to it. Item 2 gains the imported-record scope in DM-06. Item 3 is unchanged and feeds DM-16. DM-01 and DM-04 are small and should enter this iteration, because in-play deadlines pass each week they wait.

### Proposed order

| Order | Work | Tasks | Acceptance |
| --- | --- | --- | --- |
| 1 | Score what the owner can still act on. Order the queue by live deadline and owner priority, add a daily pass for new and soon-due records, stop unrelated calendar changes from clearing the cache, and report deadlines at risk. | DM-01, DM-04, DM-02, DM-03 · [issue 70](https://github.com/bhaydin/speaker-pipeline/issues/70) | Every in-play record due within 14 days has a current decision. A new record is scored within 24 hours. The health message states the count at risk. |
| 2 | Account for every candidate and keep evidence current. Keep edition-review drops for review, give imported records organizer evidence, record the discovering source, raise an incident on a failing source, and make the review repeatable. | DM-05, DM-06, DM-07, DM-08, DM-18, DM-09, DM-11 · [issue 71](https://github.com/bhaydin/speaker-pipeline/issues/71) | No candidate is declined without a reviewable record. Every in-play record due within 14 days has organizer evidence no more than 7 days old. Yield is reported per source. |
| 3 | Find the next edition of known series before its call closes. | DM-10 · [issue 72](https://github.com/bhaydin/speaker-pipeline/issues/72) | A tracked series' next edition is recorded within 7 days of its call opening, or the owner is told it was not found. |
| 4 | Represent opportunities that have no call for papers. Decide the model in an ADR, revise the rubric with new goldens, add a curated private list of standing opportunities, and backfill classification. | DM-12, DM-13, DM-14, DM-15 · [issue 73](https://github.com/bhaydin/speaker-pipeline/issues/73) | A standing application and a community call can be recorded, scored and reviewed without a deadline. Industry stages match the business-audience talks in the catalog. |
| 5 | Close the loop on outcomes and plan by month. | DM-16, DM-17 · [issue 74](https://github.com/bhaydin/speaker-pipeline/issues/74) | Yield from discovery to delivery is reported by source and kind. A month with nothing committed is visible. |

The backlog also lists three operator steps that need no code, including working down the never-scored queue with the existing manual scoring trigger.

## Current state and outstanding work — December 4, 2026

The owner accepted the private ChatGPT release on December 1. Discovery, scoring, tracker maintenance, the talk catalog, the dashboard and notifications already run on the shared API. At the start of this assessment the production release used commit `404fcec`. Two subsequent documentation merges recorded voice and ordinary-chat acceptance. Main CI passed at `769adef`. The December discovery work is tracked in [issue 62](https://github.com/bhaydin/speaker-pipeline/issues/62). [Baseline production release](https://github.com/bhaydin/speaker-pipeline/actions/runs/46572223315) · [Release acceptance](https://github.com/bhaydin/speaker-pipeline/pull/61)

- **Discovery continuity.** The discovery and tracker timers succeeded each day from November 30 through December 4. All ten configured Google queries returned HTTP 403 on each of those five days. Six queries specify 2026. Google gives existing Custom Search JSON API customers until January 1, 2027 to switch. Structured feeds, organizer watchlists and manual URL intake already exist. Their coverage when search is unavailable needs measuring. [Discovery settings](../infra/functions.settings.json) · [Google transition notice](https://developers.google.com/custom-search/v1/overview?hl=en)
- **CFP evidence and suggested actions.** An edition can carry fresh organizer evidence that its call is open while the pipeline still suggests that it closed. The planning API returns both fields. The scheduled recheck rotates through eligible pages by slug, with a default allowance of three per run. Owner priority and an approaching deadline currently have no effect on that order. [Planning search](../src/SpeakerPipeline.Api/Endpoints/PlanningSearch.cs) · [Recheck selection](../src/SpeakerPipeline.Agents.Discovery/TrackedCfpRechecks.cs) · [Discovery limits](../src/SpeakerPipeline.Agents.Discovery/DiscoveryOptions.cs)
- **Rollout evidence.** On Monday, November 30, scheduled scoring produced decisions and the email provider accepted the weekly health message. Delivery receipts for the configured channels still need review. Nightly catalog sync ran. Retained Functions request telemetry from October 18 through the December 4 check contains no catalog webhook invocation, so a source push through reconciliation remains unverified. [Rollout checklist](../.azure/deployment-plan.md#current-rollout) · [Notification operations](actionable-notifications.md) · [Catalog operations](talk-catalog.md)

## Proposed iteration — December 7–18, 2026

| Order | Work | Acceptance |
| --- | --- | --- |
| 1 | Preserve discovery through the Google transition. Review the last seven scheduled runs by source. Before comparing sources, select current- and next-year CFPs that discovery must find across the target topics. Try the existing feeds and organizer watchlists first. Add a source for any uncovered requirement and remove fixed years from retained searches. | With Google disabled, the selected automated sources find every required edition within the existing budgets. Record misses from the broader comparison, duplicates, failures and usage. December/January fixtures pass, followed by a successful scheduled cycle on the selected sources. |
| 2 | Refresh organizer evidence first for owner-prioritized CFPs due soon. Reserve some of the bounded rechecks for older records. Trace how an extended deadline leaves a stale pipeline action, then correct the affected read or update path. | Synthetic cases cover an extension, a genuine closure, conflicting sources and a date without a published time. Chat and dashboard agree on the current evidence and distinguish uncertainty. An obsolete pipeline action no longer directs the owner to skip an open call. Owner placement, notes, next action and submission history survive the refresh. |
| 3 | Reconcile the rollout checklist with the November 30 scoring and health evidence. Use the December 7 cycle to resolve missing delivery receipts. Trace a genuine source push by delivery ID through reconciliation when one is available. | Account for delivery on each configured channel. For a push, record the webhook receipt and resulting catalog generation or verified no-change result. Keep the observation open if no push occurs. |

### December 4 discovery selection

The seven-run baseline showed 70 denied Google requests across ten configured queries per day. We froze six required calls before evaluating sources, comprising three known organizers and three previously unseen organizers. The sample spans December and January and includes standing user-group calls. The edition-level comparison is private.

1. Keep the current- and next-year confs.tech .NET, data and DevOps feeds. Remove the unavailable AI topic and deduplicate editions across feeds. Keep private organizer watchlists for repeat series. The watched pages covered three of six after a page-extraction fix.
2. Add CallingAllPapers for open conference calls and the public Sessionize user-group directory for monthly series. CallingAllPapers supplied the missing conference, and organizer verification supplied its precise cutoff. Sessionize supplied both previously unseen group calls on different days of its rotation. A published meeting date stays separate from the series CFP deadline.
3. Leave Community Days disabled. It added no required edition in this comparison. The public alternatives covered the target without a new paid search provider. The release configuration disables Google and removes fixed years from the retained queries.
4. The selected sources produced 59 observations and 57 local records in the frozen replay. All six required calls had a single matching record and fresh organizer evidence after one ordinary tracked recheck. All 33 nonempty CFP URLs were distinct. One unrelated location mismatch went to edition review. The group replay used the same published listing across simulated selection dates. Verify the actual timer's source counts, zero Google queries, issues and budget use after production promotion. [Diagnostic change](https://github.com/bhaydin/speaker-pipeline/pull/63)

The single diagnostic query from production returned Google's project-access denial. The first source release passed authenticated readiness and the private watchlist read-back on December 4. [Production diagnostic](https://github.com/bhaydin/speaker-pipeline/actions/runs/47414274459) · [Source release](https://github.com/bhaydin/speaker-pipeline/actions/runs/47416387338)

A separate replay against all 199 existing opportunities showed that an ordinary rotation could leave the unfamiliar conference unconfirmed through its cutoff. One of the three daily rechecks now serves approaching directory-reported deadlines, giving precedence to calls that could close by the next scheduled run. It follows the organizer's submission link and requires fresh organizer evidence before showing the call as confirmed. On the full-board replay with successful organizer checks, the new selector reached that conference more than four days before its cutoff. Owner-priority ordering remains a separate backlog item.

Rechecks select from the board at the start of each run. A newly listed call that closes before the following timer can stay advisory. An unavailable organizer page also leaves confirmation outstanding.

Carry forward external calendar connectors and owner-approved blackout suggestions. The tracker already checks stored blackouts and committed engagements. The Azure Monitor workbook, quarantine review improvements, Teams and OpenClaw remain later options. [Conflict evaluator](../src/SpeakerPipeline.Agents.TrackerMaintenance/ConflictEvaluator.cs) · [Calendar and later roadmap](#4-phase-c--conflict-engine--original-milestone-4-resequenced)

## Released — Speaker Pipeline in ChatGPT

The private Speaker Pipeline plugin is available in ordinary ChatGPT conversations and the **Conference Planning** project. The first release supports the read and write workflows below using the live inventory.

The private Site plugin is deployed in Personal Pro and connects to the Azure pipeline using the Microsoft dashboard owner's identity. The owner verified typed requests in Conference Planning and confirmed that dictation and Voice Live work with Speaker Pipeline. A live plugin lookup and an edition decline were verified against the API, including the saved reason and a single history entry. [Connection and release runbook](chatgpt-planning.md)

The historical inventory has been imported. The frozen production comparison verified every reviewed edition, all nine data tables and zero further changes on a repeat preview.

On December 1, 2026, the owner confirmed that an ordinary ChatGPT chat could look up an open CFP and save a backlog change. The owner also confirmed that the updated instructions were saved in the Conference Planning project. This completes first-release acceptance.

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

Support typed requests, dictation and conversational [ChatGPT Voice Live](https://help.openai.com/en/articles/20001274-chatgpt-voice) where the connection is available. Voice requests use the same tools and validation. If ChatGPT requires approval on web or mobile, complete it on screen.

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
