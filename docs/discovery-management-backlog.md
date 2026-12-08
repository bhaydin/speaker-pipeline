# Discovery management backlog

_Opened 2026-12-08 from a read-only review of the production board, agent run records, source settings and current public CFP pages. Figures are aggregates as of that date. The edition-level analysis and the candidate list are private. Sequencing and status live in the [go-forward plan](BUILD_PLAN.GO_FORWARD.md#discovery-management-assessment--december-8-2026)._

Each task below is written to be picked up on its own. IDs are stable; reference them in issues, branches and pull requests. Five GitHub issues, 70 to 74, track the tasks by workstream.

## What the review found

1. **Scoring does not keep pace with the board.** The weekly run scores 20 records. On December 7 it had 234 candidates and scored 20 declined records whose calls had already closed. 151 candidates have never been scored. Of 12 in-play opportunities due within 14 days, one has a scoring decision.
2. **Discovery loses candidates without a record.** Seven runs logged 75 edition-review drops as a counter only. The search source failed every query for at least seven weeks while each run reported the same status. 26 discovered records carry no source.
3. **Two kinds of opportunity have no representation and no source.** The board holds no manufacturing, financial-services or legal industry stage and no rolling community call. 219 of 243 records are typed `Conference`, including a podcast and monthly meetups.
4. **Most in-play records arrived by hand.** Of 125 in-play records, 87 came from manual entry or the November 30 inventory import. 94 have no CFP URL and 83 have CFP status `Unknown`.

"In-play" means any status other than not pursuing, dropped, rejected or delivered.

## Operating targets

The backlog exists to meet these. [DM-04](#dm-04-report-unscored-and-unconfirmed-deadlines) and [DM-18](#dm-18-repeatable-gap-report) make them measurable.

| # | Target | December 8 |
| --- | --- | --- |
| T1 | Every in-play opportunity due within 14 days has a current scoring decision. | 1 of 12 |
| T2 | Every in-play opportunity due within 14 days has organizer evidence checked in the last 7 days. | 4 of 12 |
| T3 | A new record is scored within 24 hours of reaching the board. | Weekly run; 151 never scored |
| T4 | Every candidate discovery declines can be reviewed by name and URL. | 75 edition-review drops, none recorded |
| T5 | The next edition of a tracked series is found within 7 days of its call opening. | Not measured; one tracked series was first recorded 49 days after its call closed |
| T6 | Each kind of opportunity the owner pursues has a type, a route and at least one source. | No industry-stage or community-call records |
| T7 | Every record names the source that found it, and outcomes link back to it. | 26 records without a source; one accepted and no submitted or delivered records on the board |

## Operator steps that need no code

These reduce the immediate exposure. They are production actions for the owner.

1. **Work down the never-scored queue.** `POST /api/scoring/run` on the Functions app is function-key protected and scores the next 20 candidates. The queue still starts with closed and declined records, so several runs pass before in-play deadlines are reached. About eight runs clear it. A run used about 65,000 input tokens. Check what each run notifies before repeating it.
2. **Remove the stale feed topic.** Production carries a fourth `ConfsTech__Topics` entry that duplicates `devops`. The [committed settings](../infra/functions.settings.json) define three.
3. **Add the chosen candidates.** Review the private candidate list and add the ones worth pursuing through URL intake.

## Sequence

| Order | ID | Task | Size | Depends on | Issue |
| --- | --- | --- | --- | --- | --- |
| 1 | DM-01 | Score actionable records first | S | | [70](https://github.com/bhaydin/speaker-pipeline/issues/70) |
| 2 | DM-04 | Report unscored and unconfirmed deadlines | S | | [70](https://github.com/bhaydin/speaker-pipeline/issues/70) |
| 3 | DM-02 | Score new and soon-due records every day | M | DM-01 | [70](https://github.com/bhaydin/speaker-pipeline/issues/70) |
| 4 | DM-03 | Keep cached decisions valid across unrelated calendar changes | S | | [70](https://github.com/bhaydin/speaker-pipeline/issues/70) |
| 5 | DM-05 | Edition review queue | L | | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 6 | DM-06 | Give imported records organizer evidence | M | | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 7 | DM-07 | Record the discovering source | S | | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 8 | DM-08 | Make source failure visible | S | | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 9 | DM-18 | Repeatable gap report | S | | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 10 | DM-09 | Directory precision and shortlist order | S | DM-07 | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 11 | DM-11 | Search and feed configuration | S | Issue 62 | [71](https://github.com/bhaydin/speaker-pipeline/issues/71) |
| 12 | DM-10 | Series calendar and next-edition probe | L | DM-05, DM-07 | [72](https://github.com/bhaydin/speaker-pipeline/issues/72) |
| 13 | DM-12 | Engagement route and opportunity kind | L | | [73](https://github.com/bhaydin/speaker-pipeline/issues/73) |
| 14 | DM-13 | Rubric revision for audience, sector and route | M | DM-12 | [73](https://github.com/bhaydin/speaker-pipeline/issues/73) |
| 15 | DM-14 | Curated standing opportunities | M | DM-12 | [73](https://github.com/bhaydin/speaker-pipeline/issues/73) |
| 16 | DM-15 | Classification backfill | S | DM-12, DM-13 | [73](https://github.com/bhaydin/speaker-pipeline/issues/73) |
| 17 | DM-16 | Link outcomes to opportunities | M | DM-07 | [74](https://github.com/bhaydin/speaker-pipeline/issues/74) |
| 18 | DM-17 | Cadence view | M | DM-12 | [74](https://github.com/bhaydin/speaker-pipeline/issues/74) |

Orders 1 to 4 protect deadlines and should come first. Orders 5 to 12 make losses visible and keep evidence current. Orders 13 to 18 add the missing kinds of opportunity and need an ADR before code.

Every task follows the repository rules: consumers reach data through the API, the [schema](architecture-table-storage.md) changes with the Core models and Storage mapping, fixtures stay fictional, and each agent behavior change records an eval assessment.

## Scoring keeps pace

### DM-01 Score actionable records first

**Problem.** The scoring agent orders pending candidates by never-scored first, then oldest decision, then earliest deadline. The candidate endpoint includes declined records and deadlines already past, so expired records sort to the front. On December 7 all 20 scored records were declined with closed calls, and 15 of the next 20 are declined. Owner priority, set on 66 records, has no effect on the order.

**Change.**

- Rank pending candidates in tiers:
  1. In-play, deadline in the future and within 60 days, never scored or scored before the record's current input revision. Soonest deadline first.
  2. Other in-play records. Never scored first, then oldest decision.
  3. Closed, past or declined records.
- Break ties by owner priority.
- Give tier 3 a small configured allowance per run instead of an equal claim on the cap.
- Confirm why declined records are candidates at all. The filter names them explicitly. Keep only what that purpose needs.
- Report deferred candidates per tier in the run record.

**Where.** [ScoringAgent.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringAgent.cs), [ScoringEndpoints.cs](../src/SpeakerPipeline.Api/Endpoints/ScoringEndpoints.cs), [ScoringAgentOptions.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringAgentOptions.cs).

**Acceptance.**

- With a synthetic queue larger than the cap, every in-play record due within 14 days is scored before any closed or declined record.
- At the same deadline, owner priority 1 is scored before an unranked record.
- A queue of only tier 3 records uses no more than the allowance.
- Unit tests cover tier order, ties, the allowance and the cap.

**Evals.** This changes which records are scored, not how one is scored. Rerun the scoring suite and record that no golden changed.

### DM-02 Score new and soon-due records every day

**Problem.** Scoring runs on Mondays. Discovery runs daily and added 44 records in the latest seven runs. A record added on Tuesday with a deadline the following Monday cannot be scored in time. At 20 a week the never-scored queue takes eight runs to clear if nothing new arrives.

**Change.**

- Add a daily scoring pass after the discovery and tracker timers. Limit it to tier 1 of DM-01.
- Bound the pass by the existing per-run token budgets, not only a record count.
- Keep the weekly full pass and the weekly digest. The daily pass notifies only where the existing policy already would, such as a new submit-now verdict. Confirm that against the notification policy before release.
- Record the pass type in the run record.

**Where.** [ScoringAgentTimerTrigger.cs](../src/SpeakerPipeline.Hosting.Functions/Functions/ScoringAgentTimerTrigger.cs), [PipelineRuns.cs](../src/SpeakerPipeline.Hosting.Functions/Functions/PipelineRuns.cs), [ScoringAgentOptions.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringAgentOptions.cs), `SpeakerPipeline.Notifications`.

**Acceptance.**

- A record created by a discovery run is scored by the next daily pass.
- The pass stops at the token budget and reports what it deferred.
- A repeated or overlapping pass creates no duplicate decision and no duplicate digest.
- Tests cover the schedule selection, the budget stop and notification behavior.

**Evals.** No prompt change. Rerun the scoring suite. Record the assessment.

### DM-03 Keep cached decisions valid across unrelated calendar changes

**Problem.** The input fingerprint includes two global calendar inputs. Every prompt carries the line counting new-topic preparations this month and next, and the calendar revision embeds the current year and month whenever that count is above zero. A new commitment or a month rollover therefore invalidates every stored decision. Cache hits across seven weekly runs were 0, 20, 0, 20, 0, 19 and 0. Stored decisions share one calendar revision per period and change together. 60 of 89 decisions predate their record's current input revision.

**Change.**

- Derive the calendar revision only from inputs that affect the candidate: commitments and blackouts inside its window, and the preparation count only when the candidate's dates fall in the months the count describes.
- Remove the unconditional month stamp, or apply it only to those candidates.
- Keep the deadline band in the event revision.

**Where.** [ScoringInput.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringInput.cs), [ScoringRubric.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringRubric.cs) (`BuildContextBlock`).

**Acceptance.**

- A month rollover with no calendar change inside a candidate's window leaves its fingerprint unchanged.
- A new commitment inside the window changes it. One outside does not.
- Unit tests cover both cases and a candidate with no date.

**Evals.** Removing the preparation line from some prompts is a prompt change. Rerun the scoring suite and add two goldens: a candidate near a commitment and one far from any.

### DM-04 Report unscored and unconfirmed deadlines

**Problem.** Each scoring run reported `Succeeded` while deferring up to 214 candidates. The weekly health message lists run metrics but nothing states that a live deadline will pass without a decision.

**Change.**

- Add scoring run metrics: in-play records due within 14 days without a current decision, in-play records due before the next scheduled run without a decision, and in-play records never scored.
- Add a discovery or tracker metric: in-play records due within 14 days without organizer evidence checked in the last 7 days.
- Raise an incident when an in-play record's deadline falls before the next scheduled scoring run and it has no decision.
- Print these first in the weekly health message.

**Where.** [PipelineRuns.cs](../src/SpeakerPipeline.Hosting.Functions/Functions/PipelineRuns.cs), [RunReporter.cs](../src/SpeakerPipeline.Notifications/RunReporter.cs) (`PipelineHealth`).

**Acceptance.**

- On a synthetic board the metrics match hand counts.
- The incident is raised once per affected run and not when the count is zero.
- The health message shows targets T1 and T2.

**Evals.** Operational reporting only. No agent eval change; record the assessment.

## Evidence and funnel accountability

### DM-05 Edition review queue

**Problem.** When a candidate matches an existing series but the edition cannot be confirmed, discovery increments a counter and moves on. Seven runs logged 75 such drops, between 7 and 16 per run, most likely the same candidates each day. The name and URL are not kept, so nobody can tell whether an open call was lost. Each repeat also spends an extraction call. The opposite failure occurs too: a discovered record and a manual record for the same edition can coexist.

**Change.**

- Persist each edition-review outcome through the API: candidate name, canonical URL, source, extracted dates, the matched records, first and last seen, and a count.
- Deduplicate by canonical URL. Skip extraction while an unresolved item exists and the page is unchanged.
- Offer three resolutions: attach to an existing edition, create a new edition, or dismiss. Reuse the reviewed-intake selection path.
- On create, send a candidate to review when it shares an organizer host and overlapping dates with an existing record.
- Show the open count in the run record, the dashboard and the planning tools.
- Update the schema document with the new entity.

**Where.** [DiscoveryAgent.cs](../src/SpeakerPipeline.Agents.Discovery/DiscoveryAgent.cs) (the `edition_needs_review` branch), [EditionResolver.cs](../src/SpeakerPipeline.Core/EditionResolver.cs), `SpeakerPipeline.Api`, `SpeakerPipeline.Storage`, the dashboard.

**Acceptance.**

- A candidate that needs review appears once, with its URL and the matched records.
- Later runs raise its count without an extraction call.
- Attaching it to a record writes organizer evidence under an ETag check and preserves owner placement, notes and history.
- A dismissed item stays dismissed until the page reports a different edition.

**Evals.** This adds a decision branch. Add discovery goldens for a next-edition page of a series stored without a year, a different event with a similar name, and a candidate that matches two records. Rerun the discovery suite.

### DM-06 Give imported records organizer evidence

**Problem.** The November 30 import added 108 records. Of 125 in-play records, 94 have no CFP URL, 83 have CFP status `Unknown` and 31 have organizer evidence. Of 42 in-play records due within 60 days, 14 are confirmed by the organizer. The scheduled recheck allows three pages a run. The dashboard's closing-soon view lists confirmed organizer deadlines. A watchlist page for a series that was imported without an edition year is a likely source of the edition-review drops.

**Change.**

- Run a reviewed backfill through the migration CLI, previewing by default, that adds the organizer CFP URL and edition year to in-play imported records.
- Extend item 2 of the December 7 to 18 iteration, which orders rechecks by owner priority and deadline, to cover imported records.
- Size the recheck allowance from the measured need: every in-play record due within 14 days on each run, inside the existing page limit.

**Where.** [TrackedCfpRechecks.cs](../src/SpeakerPipeline.Agents.Discovery/TrackedCfpRechecks.cs), [DiscoveryOptions.cs](../src/SpeakerPipeline.Agents.Discovery/DiscoveryOptions.cs), [tools/SpeakerPipeline.Migrate](../tools/SpeakerPipeline.Migrate/).

**Acceptance.**

- After the backfill and one week of runs, every in-play record due within 14 days has organizer evidence no more than 7 days old or a recorded fetch failure.
- The backfill follows the cleanup rules: frozen snapshot, reviewed operations, private backup, restore rehearsal and ETag checks.
- A repeat preview shows no further changes. Owner placement, notes and history survive.

**Evals.** Recheck ordering is selection. Rerun the discovery suite; add a golden only if extraction changes.

### DM-07 Record the discovering source

**Problem.** 26 discovered records have no source. Directory sources deliberately write no source value when creating a record, so that older API and dashboard builds can still read it after a rollback. The cost is that yield per source cannot be measured.

**Change.**

- Store provenance apart from the legacy source field: first-seen source, first-seen time and listing URL, in a field older readers ignore.
- Populate the legacy field once the rollback window for that release has closed.
- Backfill existing records from history where it can be derived.
- Add per-source counts of new, updated and owner-declined records to the discovery run record.

**Where.** [DiscoveryAgent.cs](../src/SpeakerPipeline.Agents.Discovery/DiscoveryAgent.cs) (record creation), `SpeakerPipeline.Core`, `SpeakerPipeline.Storage` mapping, the schema document.

**Acceptance.**

- Every record discovery creates has provenance.
- A contract test proves an older client still reads the record.
- The run record shows new records per source.

**Evals.** No agent behavior change; record the assessment.

### DM-08 Make source failure visible

**Problem.** The search source returned HTTP 403 for all ten queries on every run for at least seven weeks. All 54 discovery runs in the review window have status `Degraded`, so the status carries no signal. After search was disabled the runs stayed `Degraded` because of the edition-review counter.

**Change.**

- Raise one incident when a source fails every attempt for three consecutive runs. Clear it on the first success.
- Raise one when a source that used to yield candidates yields none for a configured number of runs.
- Report pending review items as a metric, not as a degraded run.
- Show failure streaks in the weekly health message.

Search diagnostics are being changed under issue 62. Coordinate with that work before starting.

**Where.** [PipelineRuns.cs](../src/SpeakerPipeline.Hosting.Functions/Functions/PipelineRuns.cs), [DiscoveryDiagnostics.cs](../src/SpeakerPipeline.Agents.Discovery/DiscoveryDiagnostics.cs), [RunReporter.cs](../src/SpeakerPipeline.Notifications/RunReporter.cs).

**Acceptance.**

- A synthetic run history produces one incident at the third consecutive total failure and none on later failing runs in the same streak.
- A run whose only finding is pending review items is `Succeeded`.

**Evals.** No agent behavior change; record the assessment.

### DM-09 Directory precision and shortlist order

**Problem.** The directory source takes 25 events a run and skipped 33 to 36 per run. 16 of the 26 records it created were declined by the owner within three days, several as unrelated to any lane. Each of those also takes a scoring slot until DM-01 lands.

**Change.**

- Measure precision as the share of directory-created records the owner declines within 14 days. Report it in the run record.
- Order the shortlist by topic match strength, then deadline, so the skipped entries are the weakest matches.
- Tighten the topic match to whole words in the title or tags.
- Use owner decline reasons of wrong audience and not my topic as negative examples when tuning.

**Where.** [CallingAllPapersSource.cs](../src/SpeakerPipeline.Agents.Discovery/CallingAllPapersSource.cs), [CallingAllPapersOptions.cs](../src/SpeakerPipeline.Agents.Discovery/CallingAllPapersOptions.cs).

**Acceptance.**

- With fictional directory rows, unrelated events that contain a topic word inside another word are excluded.
- The run record reports precision and the skipped count.

**Evals.** A deterministic filter needs unit tests only. If the extraction prompt changes, add discovery goldens and rerun the suite.

### DM-18 Repeatable gap report

**Problem.** The December 8 review was assembled by hand from API responses. The operating targets cannot be tracked without repeating that work.

**Change.**

- Add a read-only command to the migration CLI that uses ordinary API access and GET requests only.
- Print the operating targets and the board profile: counts by status, verdict, type, lane, source, format and CFP status.
- Write aggregates by default. Write record-level detail only to an explicit output path the operator supplies.
- Share the computations with DM-04.

**Where.** [tools/SpeakerPipeline.Migrate](../tools/SpeakerPipeline.Migrate/), `SpeakerPipeline.Client`.

**Acceptance.**

- The command runs against local sample data and matches hand counts in tests.
- It makes no write request and needs no maintenance role.

**Evals.** Operational tooling; no agent eval change. Record the assessment.

## Coverage

### DM-10 Series calendar and next-edition probe

**Problem.** Recurring series are the most reliable stages; the external deliveries in the talk catalog are recurring community events. The pipeline learns of a new edition only when a feed lists it or someone adds the URL. One tracked conference series first reached the board 49 days after its call closed. The watchlist holds five URLs, two of them edition-specific pages that expire each year.

**Change.**

- Track each series: series key, organizer URL, CFP platform slug pattern, and the open and close dates of earlier calls.
- Forecast the next call window from the previous edition.
- From 30 days before the forecast opening, probe the organizer page and the platform slug for the next edition year, inside the recheck budget.
- Create or update the edition with organizer evidence when found.
- Notify the owner once when the forecast window has been open 14 days and no edition was found.
- Seed from in-play and owner-prioritized records and from the series identifiers on catalog deliveries. Reuse the revisit model where the owner deferred an edition.

**Where.** `SpeakerPipeline.Agents.Discovery` (new source), [EditionResolver.cs](../src/SpeakerPipeline.Core/EditionResolver.cs), [OpportunityRevisits.cs](../src/SpeakerPipeline.Core/OpportunityRevisits.cs), `SpeakerPipeline.Api`, the schema document.

**Acceptance.**

- For a fictional series with a prior edition, probes start inside the forecast window and stop after the edition is recorded.
- A new edition page produces a record with the organizer's deadline and time zone.
- Last year's page is never confirmed as this year's open call.
- An irregular slug falls back to the organizer page. Robots rules and request bounds hold.

**Evals.** Add discovery goldens for a next-edition page and for a prior-edition page that still says the call is open. Rerun the discovery suite.

### DM-11 Search and feed configuration

**Problem.** Nine of the ten [committed queries](../infra/functions.settings.json) are restricted to one CFP platform and the tenth to another, all with Microsoft or AI terms. They cannot surface an AI conference hosted on its own site or an industry event. Replacing the search provider is in progress under [issue 62](https://github.com/bhaydin/speaker-pipeline/issues/62). The 2027 confs.tech feeds for the three configured topics hold 31 unique events and six open calls, none in the United States. The `general` feed would add 18 events and two open calls, neither in the United States.

**Change.**

- When search returns, add generic public-topic queries for AI engineering and agent conferences and for industry events, following the query-authoring rule in [discovery-search.md](discovery-search.md).
- Include at least one AI-native target and one industry target in the private replay acceptance.
- Record the decision not to add the `general` feed, with its measured yield.

**Where.** [infra/functions.settings.json](../infra/functions.settings.json), [discovery-search.md](discovery-search.md).

**Acceptance.** The replay gate in discovery-search.md passes with the widened query set, and query count stays inside the run limit.

**Evals.** Covered by the search evidence goldens under issue 62. Rerun the discovery suite.

## New kinds of opportunity

### DM-12 Engagement route and opportunity kind

**Problem.** `EventType` has six values: conference, code camp, user group, community chapter, workshop and virtual. Nothing represents an industry or executive stage, a podcast or show, or a rolling community call. Nothing represents how a speaker gets on stage when there is no call for papers. 105 of 125 in-play records are typed `Conference` and 54 have no deadline.

**Change.**

- Write an ADR first, as its own pull request. It decides:
  - Whether to extend `EventType` or add separate kind and route fields. The proposal is a route field with open call, standing application, organizer inquiry, invitation and sponsor-only, plus kinds for industry conference, podcast or show, and community call.
  - A review-by date for routes without a deadline, and a cadence for recurring calls.
  - Rollback compatibility for older clients that parse closed enums.
  - How the dashboard and planning views treat routes without a deadline.
- Then implement across the schema document, Core, Storage mapping, API validation, the client and the planning tool descriptions.

**Where.** [docs/adr/](adr/), [Enums.cs](../src/SpeakerPipeline.Core/Enums.cs), [architecture-table-storage.md](architecture-table-storage.md), `SpeakerPipeline.Storage`, `SpeakerPipeline.Api`.

**Acceptance.**

- A standing-application record with no deadline can be created through URL intake, appears in the backlog with its review-by date and never appears as overdue or closing soon.
- An older client reads the record.
- The schema document, Core models and Storage mapping agree.

**Evals.** The model change alone needs none. Classification is covered by DM-13 and DM-14.

### DM-13 Rubric revision for audience, sector and route

**Problem.** The rubric names four lanes, its second factor is deadline urgency, and it defines outreach as a community or user-group target. 118 of 125 in-play records have no lane, because feeds leave the lane to the scorer and the decision has no lane field. 31 of 41 catalog talks list a business or leadership audience, and the rubric has no audience factor to match them to an industry stage.

**Change.**

- Add audience fit as a factor, using the audiences already on catalog talks.
- Add route guidance. For a standing application or organizer inquiry, skip deadline urgency and recommend outreach naming the route. For sponsor-only, recommend pass unless the owner's notes say otherwise.
- Add lane and audience to the decision and persist them on the record.
- Raise the rubric version. Every cached decision is invalidated once; DM-01 and DM-02 order the catch-up.

**Where.** [ScoringRubric.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringRubric.cs), [ScoringAgent.cs](../src/SpeakerPipeline.Agents.Scoring/ScoringAgent.cs), `ScoringDecision` in Core, `tests/SpeakerPipeline.Agents.Scoring.Evals`.

**Acceptance.**

- A scored record carries a lane and an audience.
- The goldens below pass, and existing goldens pass or change with a stated reason in the same pull request.

**Evals.** Add goldens for a standing application with strong sector fit, a sponsor-only summit, a rolling community-call demo, a podcast, and a practitioner AI conference outside the Microsoft ecosystem. Rerun the full scoring suite.

### DM-14 Curated standing opportunities

**Problem.** No source reads industry associations or community-call programs. Their pages change rarely and carry no CFP markup. The board holds no manufacturing, financial-services or legal industry stage and no community-call record.

**Change.**

- Add a private configured list, like the watchlist, of standing opportunities: organizer URL, kind, route and review cadence. Real targets stay out of Git.
- Check each on a slow cadence that the page still offers the route. Create or refresh the record with a review-by date.
- Remind the owner when a review-by date passes.
- Let URL intake accept a kind and route.
- Commit a fictional sample list under `samples/`.

**Where.** `SpeakerPipeline.Agents.Discovery` (new source), [DiscoveryOptions.cs](../src/SpeakerPipeline.Agents.Discovery/DiscoveryOptions.cs), `samples/`.

**Acceptance.**

- A fictional standing-application page produces one record with that route and no deadline.
- A sponsor-only page is classified sponsor-only, not as an open call.
- A repeat check changes nothing when the page is unchanged.

**Evals.** Add discovery goldens for a standing-application page and a sponsor-only page. Rerun the discovery suite.

### DM-15 Classification backfill

**Problem.** Among 125 in-play records, 105 are typed `Conference`, 118 have no lane and 93 have no format.

**Change.**

- Set kind, route and format on in-play records through a reviewed migration operation that previews by default.
- Let lanes and audiences fill as records are rescored under DM-13.

**Where.** [tools/SpeakerPipeline.Migrate](../tools/SpeakerPipeline.Migrate/).

**Acceptance.** The operation follows the cleanup rules, preserves owner state and history, and a repeat preview shows no changes.

**Evals.** Operational tooling; no agent eval change. Record the assessment.

## Outcomes and planning

### DM-16 Link outcomes to opportunities

**Problem.** The board holds one accepted record and no submitted or delivered records. The talk catalog holds 53 deliveries that are not linked to opportunities, and it still lists deliveries as planned after their dates passed. The pipeline cannot say which source leads to accepted talks. Verifying a catalog source push is already item 3 of the December 7 to 18 iteration.

**Change.**

- Link catalog deliveries to opportunity records by series and edition.
- When an event date passes on a record the owner was pursuing, ask for the outcome through the existing notification and planning tools.
- Report yield by source and kind: discovered, pursued, submitted, accepted, delivered.

**Where.** `SpeakerPipeline.Agents.TrackerMaintenance`, `SpeakerPipeline.Api`, [talk-catalog.md](talk-catalog.md).

**Acceptance.**

- A fictional delivery links to exactly one edition, or goes to review when two match.
- The yield report reconciles with hand counts on sample data.

**Evals.** Repeat detection reads delivery history, so rerun the scoring suite. Add a golden if the link changes which deliveries count as repeats.

### DM-17 Cadence view

**Problem.** The owner's goal is a steady monthly cadence that mixes strategic conferences with community talks. The board cannot show a month with nothing committed. Future-dated records cluster in March through June, 87 of 144, and thin out after July.

**Change.**

- Add a planning view by month: committed engagements, submissions awaiting a result, and in-play candidates by kind.
- Flag months in the next two quarters with nothing committed.
- Expose it in the dashboard and the planning tools.

**Where.** [PlanningSearch.cs](../src/SpeakerPipeline.Api/Endpoints/PlanningSearch.cs), the dashboard, the ChatGPT Site plugin.

**Acceptance.** On sample data the view matches hand counts, and an empty month is flagged.

**Evals.** A read view needs none. Using cadence gaps as a scoring factor later is a prompt change and needs goldens.

## Assessed and not proposed

- **Reading the confs.tech `general` feed.** Two open calls, neither in the United States. Not worth an extraction budget share.
- **Automating organizer contact or submissions.** Out of scope, as in the original plan. Standing opportunities end at a recommendation and a reminder.
- **Sponsor-only executive summits as discovery targets.** They are recorded when the owner adds one, and scored as pass by default under DM-13.
