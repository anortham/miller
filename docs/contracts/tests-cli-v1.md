# Tests CLI JSON v1

Status: active Miller CLI JSON contract.

Commands:

```bash
miller tests status --json [--workspace-id SELECTOR] [--workspace DIR]
miller tests failures --json [--limit N] [--offset N] [--project PATH] [--group error_class] [--workspace-id SELECTOR] [--workspace DIR]
miller tests run --json [--wait] [--workspace-id SELECTOR] [--workspace DIR]
miller tests enable [--project PATH] [--json]
miller tests disable [--project PATH] [--json]
miller tests serve [--json]
miller tests stop [--json]
```

On the CLI, `--workspace-id current` and `--workspace-id primary` select the
current checkout without a registry lookup. MCP callers must supply a registered workspace ID.

Miller owns continuous-test execution and verdicts. `tests status` is a cheap honest read: it
never creates `ct.db`, never creates `.miller/ct/`, and never starts the daemon. Start is
explicit (`tests serve` / MCP `start`).

`capabilities --json` advertises this contract as `tests_status` (`schema_version` 1) and lists
`tests status --json` plus `tests run --json` in `json_commands`.

## MCP `tests` tool

The existing `tests` MCP tool uses the same schema-1 status, run, failure, and start/stop result
objects as the CLI. Its `operation` values are `status` (default), `failures`, `start`, `stop`,
`enable`, `disable`, and `run`; `format` is `compact` or `json`; `workspace_id`, `project`,
`group`, `limit`, and `offset` retain their CLI meanings. `group` is accepted only with
`operation=failures` and only as `error_class`; any other pairing is refused with `invalid_group`.

`wait` is accepted for `operation=run` and defaults to `false`. When `wait=true`, it observes
daemon activity completion, not a verdict value. `wait_seconds` is an optional integer accepted
only with `operation=run` and `wait=true`; it defaults to **240 seconds** and must be in the
inclusive range **1-240**. A supplied value outside that range, or supplied for another operation
or with `wait=false`, is refused with `invalid_wait_seconds`. The CLI keeps its independent
600-second (`10` minute) completion default and has no `wait_seconds` option.

The MCP `run` response uses the `tests run --json` shape. With `wait=true`, its `wait` object
reports `wait_complete`, one of the six typed states (`completed`, `queued_timeout`,
`not_picked_up`, `wait_timeout`, `daemon_stopped`, or `lease_lost`), elapsed/timeout seconds,
the accepted command id, and the observed run id. Only `completed` has `wait_complete: true`.
When the wait observed a non-null activity snapshot, the response also carries an optional top-level
`run` object with the bounded provider, selection, elapsed, requested/chunk/current-part counts,
case-name samples, truncation flag, and name digest described under `tests run --json` below. This
retained object remains available after the final daemon snapshot becomes idle.
The MCP `start` response carries the optional publication readiness object with `ready`,
`not_published_within_grace`, or `daemon_exited_before_publish`. Status, run, and failure
responses retain the bounded activity/provider and correlation fields documented below. Failure
responses expose only correlation facts available on their status rows; they do not expose or infer
provider, selection, or chunk facts. Absent optional facts remain absent for compatibility.

## `tests status --json`

```json
{
  "schema_version": 1,
  "miller_version": "1.20.1+def5678",
  "enabled": false,
  "kill_switch": false,
  "projects": [],
  "daemon": {
    "state": "stopped",
    "reason": "stopped",
    "running": false,
    "paused": false,
    "auto_runs_paused": false,
    "pause_reason": null,
    "activity": "idle",
    "run": null,
    "miller_version": null,
    "version_match": "none",
    "version_mismatch": false,
    "version_reason": "no live daemon",
    "loop_stalled": false,
    "loop_stall_seconds": null
  },
  "verdict": "unknown",
  "selected": null,
  "stale_count": 0,
  "selected_count": 0,
  "last_run": null,
  "budget_holder": null
}
```

### Required fields

| Field | Type | Meaning |
|---|---|---|
| `schema_version` | number | This contract version. Currently `1`. |
| `miller_version` | string | The Miller build that produced this output. |
| `enabled` | bool | Workspace is opted in (`<workspace>/.miller/ct.enabled`, or inherited from the main checkout on a linked worktree — see "Worktrees" below) or has enabled project rows. |
| `kill_switch` | bool | `true` when `MILLER_CT=off` (also `0`/`false`/`no`). |
| `projects` | array | Enabled projects when the workspace is opted in. On a workspace that is NOT opted in, a filesystem scan of the tree instead — see `projects_discovered`. |
| `projects_discovered` | bool | `true` when `projects` came from a filesystem scan rather than recorded CT state. Those rows have no verdicts, no watermarks, and no `ct.db` rows behind them; never read them as coverage. ADDITIVE at `schema_version` 1. |
| `daemon.state` | string | `running`, `paused`, or `stopped`. |
| `daemon.reason` | string | Why the daemon is in that state. Wording is not a contract. |
| `daemon.running` | bool | `true` only when `state` is `running`. |
| `daemon.paused` | bool | `true` only when `state` is `paused`. LIFECYCLE state only (for example the execution budget is held elsewhere); it says nothing about automatic runs — a `running` daemon can have auto-runs paused. See `daemon.auto_runs_paused`. |
| `daemon.auto_runs_paused` | bool | `true` while the daemon has paused AUTOMATIC runs — its poll cannot read the change delta, so no auto-run will fire until the pause clears. Independent of the lifecycle state: typically reported with `state: "running"`. ADDITIVE at `schema_version` 1, like the loop-stall pair. |
| `daemon.pause_reason` | string \| null | Why auto-runs are paused, for example `impact unavailable (moving_cursor)`. Wording is not a contract. `null` whenever `auto_runs_paused` is `false`, and for a daemon build that predates the field — absence of the pair in an old record reads as not paused, never as an error. |
| `daemon.miller_version` | string \| null | The build the LIVE daemon runs, read from its `daemon.lease.json`. `null` when no live daemon. |
| `daemon.version_match` | string | `none`, `same`, `daemon_older`, `daemon_newer`, `build_differs`, or `unknown`. |
| `daemon.version_mismatch` | bool | `true` when a live daemon runs a build that is not this one. |
| `daemon.version_reason` | string | Plain-English explanation. Wording is not a contract. |
| `daemon.activity` | string | `idle`, `queued`, or `executing`. What the daemon is DOING, which the lifecycle state does not answer: a `running` daemon may have nothing to do, and a `paused` one may still hold accepted work. |
| `daemon.run` | object \| null | The run in flight, or `null`. |
| `daemon.run.project_path` | string | The project the daemon is executing. |
| `daemon.run.run_id` | string | The run's id in `ct.db`. |
| `daemon.run.selected_case_count` | number | Cases this run selected. |
| `daemon.run.started_at` | string | ISO-8601 UTC start time of the run. |
| `daemon.loop_stalled` | bool | `true` only when the daemon's MAIN LOOP is provably wedged — see "Daemon loop-stall detection" below. `false` covers healthy, unproven, and no-daemon alike; a reader that needs the difference reads `loop_stall_seconds` too. |
| `daemon.loop_stall_seconds` | number \| null | How long the loop has stood still, in whole seconds, as the DAEMON measured it on its own monotonic clock (`loop_age_seconds` in the status record). For a record from a build that published no age it falls back to `updated_at_utc` minus `loop_tick_at_utc`. `null` when the lag cannot be measured — no live daemon, no status record, or a record with no `loop_tick_at_utc`. Never `0` for an unmeasurable lag. |
| `daemon.run.child` | string | `starting`, `active`, `quiet`, or `stalled` — the daemon's own reading of how lively the test process is, so a reader can separate a slow suite from a wedged one without comparing timestamps. `stalled` means the silence bound has passed and the kill is due; it is never reported when `MILLER_CT_STALL_TIMEOUT=off`, because nothing will act on it. |
| `verdict` | string | Aggregate verdict: `green`, `red`, `partial`, or `unknown`. |
| `selected` | object \| null | The LIVE index freshness key the verdict was judged at, or `null` when no readable index exists. It is never derived from stored `ct.db` rows. |
| `selected.index_identity` | string | The index generation identity: `ctgen1:store:<family>:<view>:<generation>` (family store mode) or `ctgen1:artifact:<id>:<hash-algorithm>` (legacy artifact mode). Present when `selected` is an object. See "Freshness key" below. |
| `selected.revision` | number | The live index revision counter at that identity. Present when `selected` is an object. |
| `stale_count` | number | Cases that need a run to be green at `selected` — watermark-aware: a green case whose fresh watermark covers the live key is NOT stale. When `selected` is `null`, falls back to the rows the store itself marked `stale`. `0` when the sidecar is absent. |
| `selected_count` | number | Stored case rows. `0` when the sidecar is absent. |
| `last_run` | string \| null | Latest `test_runs` timestamp, or `null`. |
| `budget_holder` | object \| null | User-global execution-budget owner, or `null` when idle. |

When a run is in flight, these optional bounded facts are present when the daemon published them. Older
daemon records omit them, which preserves the older response bytes:

| Field | Type | Meaning |
|---|---|---|
| `daemon.run.provider` | string | Provider identity selected for this run, as resolved by the daemon. |
| `daemon.run.selection` | object | Bounded selection facts captured when the run was admitted. |
| `daemon.run.selection.scope` | string | `unknown`, `impacted`, `known_empty`, or `workspace_scope`. |
| `daemon.run.selection.lane` | string | `foreground`, `backfill`, or `maintenance`. |
| `daemon.run.selection.known_count` | number | Known test cases at selection time. |
| `daemon.run.selection.pre_trim_selected_count` | number | Selected cases before fresh-result trimming. |
| `daemon.run.selection.post_trim_selected_count` | number | Selected cases after fresh-result trimming. |
| `daemon.run.selection.retained_red_count` | number | Red cases retained in the selection. |
| `daemon.run.selection.covers_every_known_case` | bool | Whether the selection covers the complete known inventory. |
| `daemon.run.selection.eligible` | bool | Whether the selection passed the provider execution gate. |
| `daemon.run.selection.reason_code` | string | Bounded reason for the selection decision. |
| `daemon.run.selection.selection_digest` | string | Deterministic digest of the selected case IDs. |
| `daemon.run.elapsed_seconds` | number | Seconds since the daemon started the run. |
| `daemon.run.requested_unique_unit_count` | number | Distinct provider units requested for this run. |
| `daemon.run.chunk_count` | number | Total provider chunks for the run. |
| `daemon.run.current_part` | number | One-based current chunk number. Compact output renders it as `part=current_part/chunk_count` when both are present. |
| `daemon.run.current_part_unit_count` | number | Provider units in the current chunk. |
| `daemon.run.case_names` | string[] | At most eight bounded provider case-name samples. |
| `daemon.run.names_truncated` | bool | `true` when the provider had more case names than the bounded sample. |
| `daemon.run.name_digest` | string | Deterministic digest of the provider case-name manifest. |

The compact renderer prints the same facts as bounded nested run lines. It never expands
`case_names` beyond eight entries. Optional facts are omitted when absent; no provider or selection
facts are inferred from project paths or private database state.

When the daemon is actively selecting tests in the background (`daemon.activity: "selecting"`), `daemon.selection` is present:

| Field | Type | Meaning |
|---|---|---|
| `daemon.selection.workspace_id` | string | Workspace ID undergoing selection. |
| `daemon.selection.project_path` | string | Project file path whose tests/impact are being selected. |
| `daemon.selection.phase` | string | Current selection phase (`collect_tests`, `query_impact`, etc.). |
| `daemon.selection.started_at_utc` | string | ISO-8601 UTC start time of selection computation. |
| `daemon.selection.progress_timestamp_utc` | string | ISO-8601 UTC timestamp of latest progress update. |
| `daemon.selection.items_processed` | number | Number of items processed so far. |
| `daemon.selection.freshness` | object | Index freshness key `{ index_identity, revision }` selection is targeting. |

When continuous testing is disabled on a workspace that contains supported test projects, `tests status --json` includes a static direct-run recipe in `recipe`:

| Field | Type | Meaning |
|---|---|---|
| `recipe.primary_command` | string | Direct CLI command to run tests immediately without CT enablement. |
| `recipe.workspace_id` | string | Workspace ID. |
| `recipe.project_path` | string | Primary test project path. |
| `recipe.framework` | string | Test framework (`xunit`, `cargo`, `pytest`, `vitest`, etc.). |
| `recipe.working_directory` | string | Working directory for the runner invocation. |
| `recipe.scope` | string | `singletest`, `testfile`, `projectsuite`, or `wholesuite`. |
| `recipe.target_selector` | string \| null | Targeted test selector, or `null`. |
| `recipe.is_exact` | bool | Whether the selector is exact. |
| `recipe.unavailable_reason` | string \| null | Why a recipe could not be generated, or `null`. |
| `recipe.steps[]` | array | Ordered execution steps. |
| `recipe.steps[].executable` | string | Tool binary to invoke (e.g. `dotnet`, `cargo`). |
| `recipe.steps[].arguments` | string[] | Array of CLI arguments. |
| `recipe.steps[].working_directory` | string | Directory to execute step in. |
| `recipe.steps[].step_kind` | string | Step category (`test`, `build`, etc.). |
| `recipe.steps[].display_command` | string | Formatted command line string. |

`projects[]` rows:

| Field | Type | Meaning |
|---|---|---|
| `id` | string | Stable project id (`ct-project:` + workspace-relative path). |
| `project_path` | string | Absolute project file path. |
| `framework` | string \| null | Provider framework (`xunit`, `xunit-v2`, `nunit`, `mstest`, `dotnet`, `cargo`, `vitest`, `jest`, `pytest`, …). |
| `command` | string \| null | Optional whole-command override. Unused for dotnet projects. |
| `enabled` | bool | Always `true` in status output (disabled rows are omitted). |
| `unsupported_reason` | string \| null | Why CT cannot run this project, or `null` when it can. |
| `exclude_traits` | string[] | Trait exclusions (`Name=Value`). |
| `case_count` | number | This project's stored case rows. Present only on a projected row — see below. |
| `stale_count` | number | This project's cases that need a run to be green at the live key, judged watermark-aware exactly as the workspace `stale_count` is. Present only on a projected row. |
| `red_count` | number | This project's red cases. Present only on a projected row. |
| `verdict` | string | This project's own verdict (`green`, `red`, `partial`, or `unknown`), projected over its rows at the SAME live key and watermark set the workspace verdict uses, so the two never disagree about what fresh means. A project with zero rows reads `unknown`, visibly distinct from a green one. Present only on a projected row. |
| `last_run_at` | string \| null | Newest stored result time across this project's rows, ISO-8601 UTC. `null` means the project never reported a result. Present only on a projected row. |

The five per-project status fields are ADDITIVE at `schema_version` 1 and appear only on a row a
STATUS read projected — a status read always projects them, while `enable`/`disable` result rows
carry none (writing zeros there would claim a count nobody measured; the whole block appears
together or not at all). They exist because a flat project list could not answer "which project is
missing a run and why": a project with a green baseline was indistinguishable from one that never
ran. Compact status renders the same facts on each project line
(`verdict=… cases=… stale=… red=… last_run=…`, with `last_run=never` for a null `last_run_at`).
Compact run lines label per-project selection coverage as `covers_all(<project file name>)=` —
the bare `covers_all=` label read as a workspace claim beside the workspace-scoped counts. The
JSON key `covers_every_known_case` is unchanged.

`framework: "xunit-v2"` is a project that references xUnit v2 rather than `xunit.v3`. CT runs the
built self-executing test assembly, which only xUnit v3 / Microsoft.Testing.Platform produces, so
such a project carries `unsupported_reason: "xUnit v2 detected; CT needs the v3 self-executing
assembly"` and is never enabled. It is still REPORTED by a discovering status read, because a reader
has to be able to tell an unsupported project from one nobody looked for. See
[`../continuous-testing.md`](../continuous-testing.md) for the classification rules.

`budget_holder` when present:

| Field | Type | Meaning |
|---|---|---|
| `pid` | number | Recorded holder process id. |
| `workspace_root` | string | Workspace that holds the execution budget. |
| `reason` | string | Why the budget was taken, for example `run`. |

A never-enabled workspace reports `enabled: false`, `daemon.state: "stopped"`,
`verdict: "unknown"`, and null `selected` / `last_run` / `budget_holder`. The command creates no
files — no `ct.db`, no `.miller/ct/`, and no daemon.

`projects` is NOT empty on a workspace that has never DECIDED about continuous testing. CT being off
means nothing ever ran discovery, so a count of what CT recorded would report `0` on a tree plainly
full of test projects, and a reader cannot tell "none exist" from "nobody looked". The status
therefore runs the same `ContinuousTestProjectInventory` scan the daemon would, writes nothing, and
sets `projects_discovered: true`.

"Never decided" is the whole rule. A workspace carrying an opt-out tombstone
(`.miller/ct.disabled`) or ANY recorded project row — including disabled ones — has already answered
"no", and reports `projects: []` with `projects_discovered: false` and no `next:` line. Re-listing
projects someone turned off, under an invitation to enable them, argues with a decision the
workspace already made. An opted-in workspace keeps reading its recorded rows. Measured at about 85 ms on a 3,500-file tree, so status stays cheap. A workspace
with genuinely no test projects still reports `projects: []`, and that now means what it says.

Compact output adds a `next:` line here naming the cheap path first — run the tests directly for a
one-off answer, enable and start only for ongoing verdicts. That line is compact-only; the JSON
carries facts, not advice (ADR-0001). `selected` is also `null` — and the verdict honest `unknown` — whenever the workspace has
no readable live index, whatever `ct.db` holds.

`daemon.state` is PROBED, not merely published. A daemon that dies without a clean shutdown —
killed to free the locked binary, crashed, or taken down with the process that spawned it — leaves
its last `running` record in `.miller/ct/daemon.status.json`, and nothing rewrites that file once
the writer is gone. Status probes the identity the record names (its pid plus process start time,
falling back to the lease for a record written before that field existed) and reports
`daemon.state: "stopped"` with `daemon.reason: "daemon gone"`, `activity: "idle"`, and null `run`
when that process is gone. Only an ACTIVE published state — `running` or `paused` — is probed this
way: a clean shutdown publishes `stopped` and THEN exits, so that record is already honest and keeps
its own reason. An adopted worktree's record names the family daemon, so a dead family daemon reads
as stopped from every worktree it served. (Why: observed live on 2026-08-21 — the
process was gone, `tests stop` answered `already_stopped`, and status still reported
`daemon: running, idle`.)

### A paused automatic run says why

`daemon.reason` names the cause when the daemon has stopped running tests by itself. The case that
needs it: the poller reads the impact of each index interval, and an interval it cannot read (a
change too widely used for the impact bound, a bridge error) answers `unavailable_delta`. That
answer is correct and it is a fail-safe — nothing is selected and nothing is absorbed — but it is
STICKY, because the poller must not step over an interval it could not read. So the same unreadable
interval comes back on every 250 ms tick, and automatic runs stop.

After eight such answers in a row the daemon slows that poll to the same jittered cadence a degraded
index gets, and publishes a reason of the form `auto-runs paused: impact unavailable
(<delta reason>)`. Work already accepted at an earlier, readable base still drains: the unreadable
interval says nothing about it. Selection, watermarks, and the never-enqueue-on-unknown rule are
unchanged — this only bounds the poll and reports the cause. `tests run` still executes on request.

No key is added: `daemon.reason` already carries the daemon's reason and its wording is not a
contract.

### Daemon build version

`daemon.miller_version` is the build the LIVE daemon runs, read from its `daemon.lease.json`. The
lease has always recorded it; nothing read it until now, so an upgraded Miller kept the old daemon
and status called it healthy while it watched the tree with old code.

Two rules decide `daemon.version_match`:

- SAMENESS compares the whole build string, character for character. Concurrent agents run one
  build, so their strings are identical, the match is `same`, and nothing warns and nothing
  contends.
- DIRECTION compares `major.minor.patch` numerically, because version strings are not orderable as
  text — as text `1.13.0` sorts BELOW `1.9.0`, and a text comparison would call a newer daemon older.

A pair with the same release and different commits reads `build_differs`; that is the
rebuild-from-source case, where direction cannot be proven. A daemon whose build is unrecorded or
unparseable reads `unknown` and never authorizes a replace.

`daemon.version_mismatch` is `true` whenever a live daemon runs a build that is not this one. It is
what a reader acts on; `version_match` says which way.

Under the kill switch (`MILLER_CT=off`, also `0`/`false`/`no`), status is a zero-WORK
short-circuit: it opens no `ct.db`, reads no live index, and reads no daemon-status or budget
file. The payload is the never-enabled shape above with `kill_switch: true`,
`daemon.reason: "disabled"`, and `daemon.activity: "idle"` — whatever state the workspace holds
on disk. The payload keeps the top-level `miller_version`, and reports `daemon.version_match: "none"`
with a null `daemon.miller_version`: the switch guarantees there is no daemon, so no lease is read. For the
same reason it reports `daemon.loop_stalled: false` with a null `daemon.loop_stall_seconds`.

## Daemon loop-stall detection

The daemon publishes `daemon.status.json` from two writers: the MAIN LOOP, on every poll, and a pulse task
on a 15-second timer. The pulse exists so the file keeps moving while a long drain blocks the loop, which
means it survives a wedged loop BY DESIGN, and the liveness probe above proves only that the process is
there. A daemon whose loop had stopped scanning therefore read as `running` for as long as the process
lived.

The loop stamps `loop_tick_at_utc` every time it moves — at the top of each pass and when a drain returns —
and the pulse copies that value verbatim; it never stamps one of its own. The writer also subtracts that
stamp on its own MONOTONIC clock and publishes the result as `loop_age_seconds`. That age is the number the
rule uses. The reader's own clock never enters the comparison, and a loaded machine slows both writers
together, so load cannot fake a stall.

The daemon subtracts rather than publishing a raw monotonic count because the reader is a different process,
and monotonic counts are not comparable across processes — an age is. The two wall-clock stamps stay in the
record and remain the fallback for a build that published no age, but they are only a fallback: both come
from the daemon's WALL clock, so a forward correction landing between them (an NTP step, a laptop waking)
fabricates a lag the loop never had, and a backward one hides a real stall.

- Judged only when `daemon.activity` is `idle` or `queued`. Default bound: **90 seconds**.
- Override with `MILLER_CT_LOOP_STALL_TIMEOUT`: whole seconds (`120`) or a TimeSpan (`00:02:00`).
  `off` / `0` / `false` / `no` disables the WHOLE detection, hung supervision included; `loop_stalled` is
  then always `false`. An unparseable value falls back to the default.
- `executing` is NEVER judged by loop lag: the loop legitimately blocks for the whole drain, so the lag is
  the run's own elapsed time. The separate rule for a run in flight is a kill that was OWED and did not
  happen — `daemon.run.child` is `stalled` AND the child has stayed silent for longer than the daemon's own
  kill bound plus a **60-second** grace. Both numbers come from the record: the daemon measures the silence
  on its own monotonic clock and publishes the bound it resolved, so the reading process never judges the
  daemon against a `MILLER_CT_STALL_TIMEOUT` the daemon never used. The grace exists because a child reads
  `stalled` the instant its silence passes the bound, which is the same instant the kill fires — without it
  the report named a fault while the daemon was correctly handling it. The drain's own elapsed time is not
  used: one drain runs every ready project, so a chatty 40-minute suite that has only just gone quiet has a
  long drain and a kill that is not late.
- `executing` with `run: null` reports as executing, never as hung — an ACCEPTED gap, not an oversight. A
  drain names no run while it is discovering a project's test inventory, and discovery spawns a real provider
  process whose duration is legitimate and unbounded (a large solution's list-tests pass takes minutes). No
  bound over that window could separate slow from wedged, so none is applied. The window is not unsupervised:
  every provider process, discovery included, runs through the one shared runner that kills a child which
  passes `MILLER_CT_STALL_TIMEOUT` in silence. What stays unreported is a daemon wedged in its OWN code
  between two projects of one drain; `daemon.activity` still reads `executing` there, so the state is honest
  even though the loop cannot be judged. Compact status names the gap —
  `run: none selected yet (project discovery or between projects)` — so `executing` with no run block
  reads as the accepted window, not a rendering hole. The line is compact-only; JSON keeps
  `"run": null` byte-identical.
- Absence proves nothing. A record with no `loop_tick_at_utc` — a build that predates the field, or the
  transition record a family daemon writes for an adopted worktree — reports `loop_stalled: false` with
  `loop_stall_seconds: null`, never a stall. A `stalled` child on a record that carries no silence
  measurement is reported as executing, for the same reason.
- On an adopted worktree the reader resolves the FAMILY endpoint first and judges the daemon that runs the
  loop. A worktree's own record is written on transitions only, so judging it would report every adopted
  worktree as wedged.

Detection is REPORT ONLY. Miller never kills a daemon over it and runs no watchdog; `daemon.state` keeps
its three values. Compact output adds a `daemon_loop:` line only when the loop is provably wedged, and the
MCP `tests` tool nudges `tests operation=stop` followed by a start — `stop` escalates to a process-tree
kill after a short unacknowledged wait, so the recovery already exists.

These two keys are ADDITIVE at `schema_version` 1, like the `daemon.version_*` keys before them: they are
always present in this build's output, and a consumer reading an older build's output must treat their
absence as "unknown", never as an error.

## Freshness key

CT freshness is the composite `(index_identity, revision)` taken from the live
`WorkspaceReadSnapshot` (`IndexGenerationIdentity` + the index revision; single construction path
`CtIndexCursor.FromSnapshot`). The identity is generation-scale on purpose:

- It does NOT change on routine index writes. The store log sequence, the revision counter, the
  manifest hash, and the manifest generation number are all excluded from it.
- It DOES change on every event that can restart or reuse the revision counter: a generation
  promotion, a view replan, a family recreate, an extractor upgrade / schema heal. An identity
  change makes EVERY stored result stale — the rebuild fail-safe.

Within one identity, a revision advance moves a per-case fresh watermark instead of staling
everything (`ContinuousTestStore.ApplyRevisionAdvance`, one transaction, staleness first):
currently fresh GREEN cases the change cannot reach carry forward to the new revision; impacted
cases go stale and lose their watermark rows; red and skipped results never ride the watermark; a
case whose reachability is unknown reads stale. An impacted RED keeps its state string and its
committed key while the stamped `stale_since_revision` (and its deleted watermark rows) records
that a rerun is owed — see "What an explicit run selects" below.

Watermark seeding is committed-key-tolerant on purpose: a GREEN committed on the SAME index
identity seeds a fresh watermark at the advance target regardless of its committed revision,
because staleness lands FIRST in the same transaction, so every green that survives it is one the
interval provably cannot reach. The invariant that makes this safe is the poller's: it never saves
its poll cursor past a revision interval whose staleness consequences were not applied (zero
materialized work items means nothing landed, so the cursor stays put). Without the
revision-tolerant seed no watermark ever seeded on live workspaces and every revision advance read
the full selected set as stale until runs recomputed it down. A run executes the stale set (the impacted set
plus the already-owed backlog) as an explicit test-ID list; a user-requested run adds every red case
on top of it (see "What an explicit run selects"). Truncated, degraded, or unavailable
impact data yields the Unknown outcome: everything goes stale and NOTHING executes — never a
whole-suite fallback. One bounded exception: an Unknown selection on a project whose store holds
NO test cases at all (nobody ever ran discovery) enqueues a discovery-owed pending instead of
silence — the drain runs provider discovery, rebuilds the selection from the discovered cases, and
executes that owed backlog as the project's first baseline. The attempt happens once per project
per daemon lifetime, so a discovery that finds nothing never respawns a provider on every save.
Green requires complete results at the selected composite key.

## Auto-run debounce

The daemon debounces automatic runs on the trailing edge: each newly observed change restarts the
timer, and the run starts after a quiet period. Changes that arrive during a run queue a follow-up
run; they never kill a healthy run in flight.

- Default: **2 seconds**.
- Override with `MILLER_CT_DEBOUNCE`: whole or decimal seconds. `0` means run immediately.
- Invalid, negative, or absurd (over 3600) values fall back to the default rather than wedging or
  disabling the auto-run loop.

## Enablement

`miller tests enable` refuses, with exit `3`, when it finds no supported test project AND the workspace
has never decided about continuous testing. It writes nothing in that case — no opt-in marker, no
`ct.db`, no `.miller/`. The error names the supported toolchains: .NET (xunit/nunit/mstest), Rust
(cargo), Python (pytest), JavaScript and TypeScript (vitest/jest/node --test), and Qt/QML (CTest).
An enable that reverses an opt-out tombstone is always allowed, because a linked worktree of an
enabled main checkout has no projects of its own to discover and refusing would strand it opted out.
The authoritative supported matrix, the per-ecosystem discovery rules, and the known limits live in
[`../continuous-testing.md`](../continuous-testing.md); support for more languages is ongoing.
`--project` on a file with no identifiable framework is refused the same way; a `.csproj` whose
contents name no test package is still accepted, because it runs under `dotnet test` regardless.

A project whose framework CT classified and cannot run — today `xunit-v2` — takes the SAME refusal:
`tests enable` exits `3` and writes nothing when every discovered project is one of these, and
`--project` on one is refused directly. Both errors name the reason, the project paths, and the
migration. A MIXED repository is not refused: it enables the supported projects and reports the rest
in `unsupported_projects` with `unsupported_reason`, so a project that stopped being a candidate is
never dropped in silence.

A workspace already opted in with no projects reports `enabled: true` and `projects: []`, and the
compact output says plainly that CT will never report a verdict there and how to turn it back off.

`miller tests enable` discovers test projects through `ContinuousTestProjectInventory` and writes
per-project rows to `<workspace>/.miller/ct.db` (path, framework, command, exclusions). It also
writes `.miller/ct.enabled`. `--project PATH` scopes one file. `disable` mirrors: `--project`
disables one row; omitting it disables every stored row and removes the opt-in marker when none
remain enabled.

A disabled project's CASES stop counting everywhere, for every case source: they leave the
workspace `verdict`, `stale_count`, and `selected_count`, the `failures` listing and its
`total`/`truncated`, and the error-class groups. A disabled project's standing reds must not hold
the workspace verdict red forever — that is the whole point of turning it off. The rows are never
DELETED: `ct.db` keeps every case row and its verdict, and re-enabling the project restores them
exactly as they stood, so disable/re-enable is a visibility toggle, not a reset.

Discovery accepts a dotnet project only on a real test signal: an xunit/NUnit/MSTest reference,
`Microsoft.NET.Test.Sdk`, `Microsoft.NET.Sdk.Test`, or `Microsoft.Testing.Platform`. A test-like
file name alone does not qualify. When the project sets `VSTestTestCaseFilter` to a pure
conjunction of `Name!=Value` terms (for example `Category!=Scale`), enable seeds the row's
`exclude_traits` with the matching `Name=Value` exclusions, so a continuous run honors the same
default suite as a bare `dotnet test`. Any other filter shape seeds nothing. Re-running enable
refreshes stored exclusions.

Enable and disable do not start the daemon.

### `tests enable --json` / `tests disable --json`

| Field | Type | Meaning |
|---|---|---|
| `operation` | string | `enable` or `disable`. |
| `enabled_count` | number | Projects enabled AFTER the call. |
| `projects` | array | The projects enabled after the call, in the `projects[]` row shape above. |
| `changed_count` | number | Projects whose enabled state THIS call flipped. |
| `changed_projects` | array | Those projects, in the same row shape. `enabled` is `true` for an enable and `false` for a disable. |
| `unsupported_count` | number | Projects discovery found and this call deliberately did not enable. |
| `unsupported_projects` | array | Those projects, in the same row shape, each carrying `unsupported_reason`. |
| `error` | string | Present only on a refusal (exit `3`), for example under `MILLER_CT=off`. |

`changed_*` reports what the call DID; `enabled_count` / `projects` report what is left enabled. The
two differ on a project-scoped disable: disabling 1 of 3 projects gives `changed_count: 1` and
`enabled_count: 2`. Re-disabling an already disabled project gives `changed_count: 0`. Compact
`tests disable` output heads the projects it turned off, then names the remainder:

```
disable 1 project(s)
  - /repo/tests/One.Tests/One.Tests.csproj
remaining enabled: 1
  - /repo/tests/Two.Tests/Two.Tests.csproj
```

`unsupported_*` is empty on every call that enabled everything it found. It is populated by a MIXED
enable, and compact output prints the same facts under an `unsupported:` heading:

```
enable 1 project(s)
  - /repo/tests/New.Tests/New.Tests.csproj
unsupported: 1 project(s)
  - /repo/tests/Old.Tests/Old.Tests.csproj — xUnit v2 detected; CT needs the v3 self-executing assembly
```

## `tests run --json`

| Field | Type | Meaning |
|---|---|---|
| `execution` | string | `daemon` when a live daemon holds the lease; otherwise `foreground_one_shot`. |
| `verdict` | string | `green`, `red`, `partial`, or `unknown`. |
| `reason` | string \| null | Channel or one-shot reason. |
| `waited` | bool | `true` when `--wait` was supplied. |
| `paused` | bool | `true` when another workspace held the user-global execution budget, so this run executed nothing. |
| `selected` | object \| null | Same shape as status `selected`. |
| `wait` | object \| absent | Present when `--wait` was requested. Reports activity completion and correlation, not a verdict transition. |

`wait`, when present, has this shape:

| Field | Type | Meaning |
|---|---|---|
| `wait.wait_complete` | bool | `true` only after the daemon observed the accepted run executing and then observed the live daemon idle. |
| `wait.state` | string | Lower-snake wait outcome: `completed`, `queued_timeout`, `not_picked_up`, `wait_timeout`, `daemon_stopped`, or `lease_lost`. |
| `wait.elapsed_seconds` | number | Time spent observing the daemon activity. |
| `wait.timeout_seconds` | number | Bound used by this caller. The CLI default is 600 seconds. |
| `wait.command_id` | string \| null | Accepted command-channel id. `null` when the wait JOINED a run already in flight — the ack window expired before the daemon read the command file, so no ack ever named an id (see "Unacknowledged or rejected" below). Compact output renders `command=-`. |
| `wait.run_id` | string \| null | Run id observed in daemon activity, or null when the run was never identified. |

When the wait observed a run snapshot, the top-level optional `run` object carries only bounded
activity facts; it does not duplicate project paths, command-line arguments, or other unbounded
provider data:

| Field | Type | Meaning |
|---|---|---|
| `run.provider` | string | Provider identity resolved for the run. |
| `run.selection` | object | Bounded selection facts in the same shape as `daemon.run.selection`. |
| `run.elapsed_seconds` | number | Daemon-reported elapsed time for the run. |
| `run.requested_unique_unit_count` | number | Distinct provider units requested. |
| `run.chunk_count` | number | Total provider chunks. |
| `run.current_part` | number | One-based current chunk number from the retained snapshot. |
| `run.current_part_unit_count` | number | Provider units in the retained current chunk. |
| `run.case_names` | string[] | At most eight bounded provider case-name samples. |
| `run.names_truncated` | bool | Whether the provider had more case names than the bounded sample. |
| `run.name_digest` | string | Deterministic digest of the provider case-name manifest. |

A live daemon receives `run` on the file command channel. With no daemon, Miller runs a foreground
one-shot in the calling process.

Exit `0` on the daemon path requires an ACKNOWLEDGEMENT from that daemon. The channel gives three
answers and each picks a different branch:

- **Acknowledged.** The daemon holds the request. `execution: "daemon"`, exit `0`, and the verdict is
  the one that is true when the submit returns (`--wait` waits for the run to finish first).
- **No daemon.** The lease died between the disposition read and the submit, so nothing holds the
  request. Miller falls through to the foreground one-shot — the same run the caller would have
  gotten had the disposition seen no lease — and reports `execution: "foreground_one_shot"` with that
  run's own verdict, reason, and exit code.
- **Unacknowledged or rejected.** The five-second ack wait expired (`reason: "unacked"`), or the
  daemon refused the request (`reason` carries its own words). This process knows nothing about a
  run, so the payload reports `execution: "daemon"`, exit `3`, `verdict: "unknown"`, `waited: false`,
  and `selected: null` — never the standing store verdict, which would describe a run that may never
  have started. There is no foreground retry here: an unacked request has most likely reached the
  daemon, and a duplicate would run the suite twice.

  A missed ack window is not proof of a dead daemon: the daemon reads command files only between
  drains, so a submit that lands mid-drain acks one loop pass later by design. An expired ack wait
  therefore probes the LIVE status record (through the liveness probe, so a dead daemon's stale
  record answers stopped, never busy). A BUSY daemon — `executing`, `queued`, or a named run — turns
  the reason into `run already active (run <id>, project <path>)` (bare `run already active` when no
  run is named). Without `wait` that is still the exit-`3` refusal above, just with an honest cause.
  With `wait=true` the caller JOINS the in-flight work instead: the queued command file is picked up
  on the daemon's next loop pass, the settle wait observes the daemon to idle, and the response
  reports exit `0`, `waited: true`, the SETTLED verdict and `selected`, `reason: "run already
  active…"`, and a `wait` object whose `command_id` is JSON `null` — no ack ever named one. A dead
  or idle daemon keeps the plain unacked failure.

### What an explicit run selects

An explicit run (`miller tests run`, MCP `tests operation=run`, the daemon `run` command) executes
the current stale set PLUS every RED case. A user-requested run means "prove it again", so a failing
test is re-run even when nothing in the tree has changed. Every red is added, whatever key its row
carries: a red recorded at an older identity or revision is not fresh at the live key anyway, so the
rule is "every red" and not "every red at the live key". A GREEN case that is fresh at the live key —
committed there, or riding a covering watermark — is neither re-marked stale nor re-run: it has
nothing to prove, and the run travels as an id list rather than a whole suite whenever the selection
is a strict subset of the inventory.

A SKIPPED case fresh at the live key is left alone too. Skipped is committed-fresh by the same rule
green and red are, and the explicit run's exception covers red only: a skipped test skips again, so
"prove it again" has nothing to prove about it. A workspace whose only stale-able cases are skipped
therefore executes nothing on an explicit run and reports its standing verdict unchanged.

Automatic runs are unchanged: they select the impacted set plus the owed backlog and never add reds.
A debounced run that re-ran every failing test on every save would be a red loop on every save.

A red that passes on the retry is committed green at the live key, so the next revision advance
carries it forward on its own fresh watermark like any other green. A red that fails again stays
red at the live key, and the next explicit run selects it once more.

Reds are added to what EXECUTES, never to what is marked stale. Marking a red stale would erase the
standing verdict for the whole length of the run that is about to replace it. That preservation is
UNIVERSAL, not an explicit-run special case: EVERY staling path — an automatic revision advance as
much as an explicit run — keeps a red's state string and its committed key, and records the owed
rerun by stamping `stale_since_revision` (and deleting the red's watermark rows). So `failures`
listings and totals hold steady across automatic advances instead of collapsing to only the
freshly-red cases. A stamped red is OWED: the selector's backlog and the drain's fresh-trim both
treat it as work, so an impacted red still executes on the next automatic run. An UNSTAMPED red at
the live key is still trimmed from automatic selections — a run commit clears the stamp — so no
automatic red loop opens.

`--wait` waits for the daemon to FINISH the accepted run, then reports whatever verdict is true at
that moment. It does not wait for a verdict VALUE: accepting a run marks the selected cases stale,
which makes the verdict `partial` immediately, so a wait on the value returned within milliseconds
and reported a mid-run answer as the result. The wait tests `daemon.activity` instead. The CLI keeps
its ten-minute (`600` second) completion bound and ends with one of six typed outcomes: the daemon
observed execution followed by live-daemon idle (`completed`), queued work exceeded its queue bound
(`queued_timeout`), the run was never picked up (`not_picked_up`), the wait bound expired
(`wait_timeout`), the daemon stopped (`daemon_stopped`), or its lease disappeared (`lease_lost`).
Only `completed` has `wait_complete: true`; every other state is an in-progress or early-exit report,
never a final verdict claim. Queued work that another workspace's execution budget is blocking is
waited on for 30 seconds and then reported as still queued, rather than holding the caller for the
whole timeout.

At most one workspace executes tests at a time. When another workspace already holds that budget,
this run executes NOTHING and reports `paused: true`, `verdict: "unknown"`, `waited: false`,
`selected: null`, and exit code `0` — a held budget is a deferral, not a failure. The verdict is
`unknown` rather than the stored one because a run that executed nothing holds no results at the
selected key, and green requires complete results at that key. `selected` is `null` because the
key is the LIVE index cursor and a total deferral opens no index at all. Retry the run once the
holding workspace finishes.

## `tests failures --json`

One page of the red cases, ordered by test-case id so paging is stable between calls.

```json
{
  "failures": [
    {
      "test_case_id": "xunit:Sample.Tests.Adds",
      "state": "red",
      "index_identity": "ctgen1:store:abc:view-1:gen-3",
      "revision": 42,
      "failure_summary": "Assert.Equal() Failure"
    }
  ],
  "truncated": 0,
  "total": 21,
  "offset": 20
}
```

The example above is the LAST page: 21 red cases, 20 skipped, one row returned, nothing after it.

| Field | Type | Meaning |
|---|---|---|
| `failures` | array | This page of red cases. |
| `truncated` | number | Red cases remaining AFTER this page. |
| `total` | number | All red cases at the current key. |
| `offset` | number | Cases skipped before this page. |

Failure rows may also carry these bounded correlation facts when the status row has them. They are
correlation only: the failure renderer does not query private daemon or provider state and does not
invent provider metadata.

| Field | Type | Meaning |
|---|---|---|
| `failures[].running_run_id` | string | Run currently associated with the case, when one is active. |
| `failures[].running_revision` | string | Revision associated with the active run. |
| `failures[].last_run_revision` | string | Revision recorded for the latest completed run. |
| `failures[].last_result_status` | string | Last stored provider result status. |
| `failures[].last_result_at` | string | ISO-8601 UTC time of the last stored result. |

When project discovery fails, synthetic failure test cases are recorded with `classification: "project_discovery_failure"`:

| Field | Type | Meaning |
|---|---|---|
| `failures[].classification` | string | Optional failure classification. `project_discovery_failure` for synthetic discovery failure rows. |
| `failures[].project_path` | string | Path of the project that failed discovery. |
| `failures[].artifact_path` | string | Path to diagnostic attempt artifact (`.miller/ct/discovery-attempts/<attemptId>.json`). |
| `failures[].outcome` | string | Discovery failure outcome (`failed`, `refused`, `timed_out`). |
| `failures[].remedy` | string \| null | Actionable remedy to fix discovery or run tests directly. |

`--limit` defaults to 20 and is clamped to 1-200; `--offset` defaults to 0. The ceiling is a page
size, not the end of the list — `--offset` reaches everything past it. Compact output names the next
offset (`truncated: 10 (next: offset=20)`) so a reader can ask for the rest.

`--project PATH` (MCP `project=`) filters the red set to one project's cases before paging or
grouping — the path is workspace-relative or absolute, and a path that resolves to no known project
is refused (`invalid_project`; CLI exit `2`).

A stored `failure_summary` is a two-part summary shaped at write time: the first line of the
provider's failure text, plus the first later error-shaped line — one carrying a dotted exception
type, the word `error`, or an assertion marker — joined with ` | `, bounded to **400 UTF-8 bytes**
with a trailing `…` when cut. The first line alone is stored when nothing later qualifies. This is
what keeps the real cause visible when a framework banner ("OneTimeSetUp: dotnet failed.") leads a
multi-line message whose actual error sits below it. Every rendered `failure_summary` — row listing
and group sample, compact and JSON alike — is additionally bounded to the same **400 UTF-8 bytes**
with a trailing `…`, so one oversized row can never blow a whole page.

The MCP `tests` tool additionally pages `failures` output within a **12 KiB** byte budget: the page
is cut to the longest row prefix whose render fits, and the shed rows join `truncated`, so the
`next: offset=N` footer and the JSON counters stay honest continuation points (the stable
test-case-id ordering is the continuation identity). A payload that cannot fit even bounded is
refused with `output_metadata_too_large`, naming `limit`/`offset`/`project`/`group=error_class` as
the narrowing levers. The CLI renders the full requested page; only the summary bound applies there.

### `tests failures --group error_class`

`--group error_class` (MCP `group=error_class`) returns `groups` INSTEAD of `failures`: the same
(optionally project-filtered) red set, grouped by an error class DERIVED from each row's
`failure_summary` — the dotted-type-name prefix before the first `: `, or `unclassified` when the
prefix is not a dotted type name. It is a reading of the stored text, not a stored column. Group
mode summarizes the whole red set, so `limit`/`offset` do not apply.

```json
{
  "groups": [
    {
      "error_class": "System.IO.DirectoryNotFoundException",
      "count": 87,
      "infra_shaped": true,
      "sample": {
        "test_case_id": "xunit:Sample.Tests.FindsRepoRoot",
        "failure_summary": "System.IO.DirectoryNotFoundException: Could not find…"
      }
    }
  ],
  "total": 140,
  "truncated_groups": 0
}
```

| Field | Type | Meaning |
|---|---|---|
| `groups` | array | One entry per error class, ordered by `count` descending, then class name. |
| `groups[].error_class` | string | The derived class, or `unclassified`. |
| `groups[].count` | number | Red cases in this class. |
| `groups[].infra_shaped` | bool | The class's last dotted segment is one of `DirectoryNotFoundException`, `FileNotFoundException`, `DllNotFoundException`, `UnauthorizedAccessException`, `IOException` — errors that in dogfood practice meant the CT environment, not the code under test. `unclassified` is never infra-shaped. |
| `groups[].sample` | object | One representative case: `test_case_id` plus its bounded `failure_summary` (or null). |
| `total` | number | All red cases in the grouped set. |
| `truncated_groups` | number | Classes the MCP byte budget dropped from this render. `0` on the CLI. |

Compact group output prints each class with its count and sample, and adds a one-line
infra-shaped advice nudge ("often an environment difference under CT — verify with a plain
provider run"). That advice is compact-only; the JSON carries only the `infra_shaped` fact
(ADR-0001).

## `tests serve` / `tests stop`

`serve` is the only start path: `CtDaemonLauncher.SpawnDetached` launches `miller ct-daemon`, which
runs `ContinuousTestDaemonHost.RunAsync`. It refuses when the workspace is not enabled or when
`MILLER_CT=off`. `stop` signals the leased daemon, waits, then kills that process tree. No daemon
returns `already_stopped` and creates nothing.

`serve --json` reports `status` (`started`, `alreadyrunning`, `replaced`, `failed`, `refused`),
`reason` (string or null), and `pid` (number or null). A successful process launch may also carry
`publication`, an object with `readiness` (`ready`, `not_published_within_grace`, or
`daemon_exited_before_publish`) and `elapsed_seconds`. Publication lag is an accepted start; it is
not rendered as a confirmed dead daemon. `stop --json` reports `status` and `reason`.

An explicit start from a build the live daemon is NOT running replaces that daemon: Miller stops it
through the same stop command channel, starts this build in its place, and reports
`status: "replaced"` with exit `0`. An equal build reports `alreadyrunning` and changes nothing. A
NEWER daemon is never replaced by an older build; the reason names both builds. A replace whose stop
fails reports `status: "failed"` and exit `3` — one stale daemon is better than two daemons on one
root. A daemon whose build cannot be ordered against this one is left alone.

A takeover kills any suite in flight, on the daemon's own root and on every worktree it adopts.
Nothing is lost: `ct.db` keeps those cases stale and the next change re-runs them. On a linked
worktree the replace targets the FAMILY daemon on the main checkout, and the replacement re-adopts
every registered, opted-in worktree on its next scan — including a worktree an earlier
`tests stop` had detached, exactly as any daemon restart does.

## Worktrees: one family daemon

A linked git worktree inherits enablement from its main checkout's `.miller/ct.enabled` through
the git worktree link (a filesystem read, no `git` subprocess). Precedence, strictest first:
`MILLER_CT=off` → a local `.miller/ct.disabled` tombstone (written by a full `tests disable` on
that root) → a local `.miller/ct.enabled` → the inherited main-checkout marker → off. A
never-enabled repo's worktree stays fully off, and status reads still create nothing.

One daemon serves the whole repo family. `tests serve` on a worktree whose main checkout is opted
in anchors the daemon at the MAIN checkout; the `reason` names it (`family daemon at <main root>`).
The running family daemon adopts every registered, opted-in worktree of its own repo — each gets a
context bound to that worktree's own index and `ct.db` — and writes the worktree's own
`.miller/ct/daemon.status.json` on transitions with reason `adopted by <main root>`. The
user-global execution budget is shared: N worktrees never mean N concurrent suites.

An ATTACH record may CREATE `<worktree>/.miller/ct/` when it is absent. A DETACH or STOP record only
REPLACES an existing `daemon.status.json`, and never creates the file or the directory: a record
saying nothing serves this root must not re-mint the control plane it is tearing down. A worktree
whose control plane is already gone therefore gets no record, and its absence reads as `stopped`.
(Why: observed live on 2026-08-21 — the detach write recreated `<worktree>/.miller/ct/` under a root
that had just been removed, which left the worktree untracked-dirty and defeated
`git worktree remove` twice.) An attach record that FAILS to land is retried on later scan passes,
because the record names the serving daemon and status probes that identity: a worktree left holding
a dead predecessor's record reports `daemon gone` while a live family daemon is serving it.

On an adopted worktree, `tests run` routes to the family daemon and reaches that worktree's own
queue and `ct.db`. `tests stop` detaches that worktree only — it never stops the family daemon —
and reports `status: "detached"` (or `"not_adopted"` when the daemon does not serve that worktree;
both exit `0`). An unacknowledged detach request reports `status: "failed"` and exit `3`. A root
with its own live daemon keeps the full-stop semantics above.

## Run stall bound

A test process that goes SILENT is treated as wedged: Miller kills its process tree and fails the run.
The bound is on silence, not on total duration — a suite may legitimately run for an hour, but it prints
something far more often than every ten minutes. A wedged provider previously held the CT daemon
indefinitely (36 minutes in one dogfood run) because nothing was cancelling it.

- Default: **10 minutes** without output on stdout or stderr.
- Override with `MILLER_CT_STALL_TIMEOUT`: whole seconds (`900`) or a TimeSpan (`00:15:00`).
- `off` / `0` / `false` / `no` disables the bound and restores the unbounded wait.
- An unparseable value falls back to the default rather than failing the run.

A killed run reports a non-zero exit code, and the reason appears both in the run's stderr and in the CT
daemon log. The exit code is forced, never read from the killed child: a child that exits cleanly in the
same instant as the kill would otherwise report success for a run that never finished.

## Exit codes

Same process-level contract as [`cli-eros-v1.md`](cli-eros-v1.md): `0` success, `2` usage, `3`
operational refusal (not enabled, spawn failed, stop failed, run submit not acknowledged), `1`
unexpected.
