# Miller revival review

Date: 2026-10-29 (America/Chicago). Scope: agent usefulness, runtime complexity, and a practical
recovery direction. Reviewed `main` at `5f244c85795a` in `/home/murphy/source/miller`, including the
existing uncommitted tool-discovery metadata and October CT replay evidence. Those changes were
preserved. Recommendations below are proposals, not approved changes to public contracts.

## Recommendation

Give Miller one primary job: help an agent find the right implementation, understand its immediate
context, and check references before a change. Keep structural evidence that shell search cannot
reliably provide. Make that workflow faster and easier than repeated search/read calls, and prove
the benefit against an agent using its normal tools. Pause expansion of the surrounding platform.

The project has substantial working infrastructure. The problem is an unproven return on that
infrastructure, overlapping workflows, and a costly automatic-testing feature whose selection
strategy has failed its own evaluation. A rewrite would discard valuable correctness work before
establishing which parts agents actually need.

## Evidence and its limits

| Evidence | Finding | Interpretation |
| --- | --- | --- |
| [August agent calibration](2026-08-25-miller-vs-bare-agent-v1.22.1-calibration.md) | Frozen-budget A: 11/15 Miller vs 5/15 bare; neutral tasks 7/10 vs 5/10; both Run A efficiency gates failed. | Promising structural capability, not proof against a current native agent. The baseline was an MCP grep/read adapter; five tasks required product-issued identities. |
| Same calibration | Frozen-budget medians on both-correct tasks: 6 vs 1.5 calls; 4,468 vs 1,062 tool-output tokens. | Call selection and output cost matter. These are historical, subset-conditioned results, not current latency measurements. |
| [October CT replay](2026-10-15-ct-replay.md) | Unknown on 46/48 measured Flask commits and every measured Miller decision; no tests executed for those decisions. | Automatic selection did not deliver the intended feedback. Idle drain is a later, broader escape path. |
| Same replay | Deeper static hints still missed 29% of failing Flask files and 71% of failing Miller tests; zero bugs fully missed at deeper settings in those small samples. | Impact hints remain useful leads. They cannot justify treating an unselected test as safely unaffected. Coverage is a candidate signal, not a demonstrated solution. |
| [October project verification](2026-10-02-project-review.md) | Broad build, test, migration, language, and platform verification was recorded. | Miller is not an empty prototype. This evidence verifies behavior; it does not establish agent productivity. |
| Current tracked source inventory | 205,454 physical C# lines; 51,351 in Miller.Testing, or 25.0%. | CT carries a large maintenance footprint. Line count is a scope indicator, not proof that particular code is unnecessary. |
| Current local registry | 111 registered roots; 61 missing. | Lifecycle residue is real on this machine. It is not fleet adoption evidence, and removal remains user-triggered. |
| Current CT build cache | One project root has 128 directories, 177.37 GB apparent size, but 4.62 GB unique allocated blocks after inode deduplication. Latest file modification was September 8. | Hard links prevent a 177 GB physical-storage claim. Retention and ownership cost still deserve measurement; nothing was deleted. |
| Current telemetry | Only 21 retained rows before the audit's tool calls, despite a much larger database file. | Insufficient to rank current feature adoption. Do not extrapolate old maintainer telemetry into present demand. |

## Ranked changes

### 1. Establish whether the core saves an agent work

**Strength: strong. Risk: low for evaluation.** Existing evaluation is explicit about its limitations.
The first release criterion should be a demonstrated task benefit, not more tools or languages.

Use three matched arms: native agent alone, native agent with focused Miller guidance, and native
agent with current Miller guidance. Native shell/read/edit/test tools remain available in every arm.
Do not require Miller usage or grade Miller-specific IDs. Use real bug fixes, finding entry points,
following references, and checking a proposed change across several repositories and languages.
Hold repository snapshots, models, budgets, and tasks fixed; use multiple repetitions and held-out
tasks. Grade correct completed work and incorrect edits independently of the chosen tools.

Record success, wall time, total tokens including schemas/instructions, calls, unnecessary file
reads, workspace setup errors, and recovery from stale results. Separate cold install/index cost,
warm queries, refresh after edits, memory, allocated disk, and child-process cost. An initial
proposed gate is no observed correctness regression and at least a 20% median task-time or total-token
improvement on comparable successful tasks, with repeated-run uncertainty and all failures shown.
The 20% target is a proposed decision threshold, not a result or significance claim.

This follows the task-based evaluation approach in Anthropic's primary guidance on
[writing tools](https://www.anthropic.com/engineering/writing-tools-for-agents) and
[agent evaluations](https://www.anthropic.com/research/demystifying-evals-for-ai-agents).

### 2. Reduce the choices an agent must make

**Strength: strong for guidance consolidation; worth exploring for schema changes. Risk: medium.**
The [README](../../README.md) teaches a search-first sequence, while
[orientation](../../.agents/skills/miller-orientation/SKILL.md) teaches context first for unfamiliar
areas. Search has separate interpretation and retrieval modes; inspect has depth/view choices;
trace and impact each combine several workflows. Ten tool names understate the decision surface.

Teach three recipes consistently: unfamiliar task → context; known symbol/file → inspect;
references/change checking → trace or impact. Use search when the target is unknown and the question
is a lookup. Preserve native literal search for literal questions. Make default responses include
the evidence needed for the next decision, with paths, locations, freshness, and bounded limitations.
Measure repeated inspect calls after context before changing either output.

Verify the existing `anthropic/alwaysLoad` change in actual clients; schema tests alone do not prove
adoption. Measure its context cost too. Keep one authored routing source and generated delivery
copies where feasible; distinct discovery and usage channels still have distinct jobs under
[ADR-0001](../adr/ADR-0001-guidance-delivery-channels.md).

Keep explicit workspace targeting. Registered absolute paths are already valid selectors; prefer
them when the harness already knows the checkout. Do not replace this with mutable session binding
or implicit cwd. New MCP tools still require explicit approval; no tool rename or removal is
proposed as an immediate patch.

### 3. Stop expanding automatic CT until its place in the product is decided

**Strength: strong. Risk: medium for de-emphasis; high for changing selection semantics.**
The replay traces failure to bounded impact reads and the fail-closed truncation gate in
[`CtFactAdapter`](../../src/Miller.Indexing/Testing/CtFactAdapter.cs) and
[`ContinuousTestImpactSelector`](../../src/Miller.Testing/Selection/ContinuousTestImpactSelector.cs).
Increasing graph depth did not meet the reliability bar. More runner integrations do not address it.

Maintain current explicit runs, status, result freshness, and supported users while freezing provider
expansion. Keep impact as an incomplete test recommendation. Decide whether automatic test selection
belongs in Miller before funding per-test coverage, another daemon redesign, or more provider code.
If retained, require the existing replay gate: at most 1% missed failing tests, median selection at
most 20% of the suite, and time to verdict at most 50% of a full run. No-verdict cases must count.
Do not weaken Unknown handling to manufacture activity or fresh greens.

The README and operating doc were corrected in this review to disclose the observed limitation;
runtime selection policy is unchanged.

### 4. Remove the unsupported live family-store writer mode in a bounded follow-up

**Strength: strong. Risk: high until call sites and migration contracts are reconciled.**
The current pin is Julie 3.7.2. `JulieExtractVersionProbe.SupportsStoreCli` accepts the supported
2.x store range; `WorkspaceReadSessionFactory.StoreEnabledFromEnvironment` refuses explicit store
mode under the current producer. Yet `IndexBootstrapService.RunBootstrap` retains `RunStoreBootstrap`,
and `CrossWorkspaceRefreshService.Refresh` retains `RunStoreScan` and its coordinator.

These are dormant product paths under the current pin, not simply unreferenced symbols. Remove
unsupported writer dispatch and APIs used only by that mode after mapping callers and registrations.
Keep the smaller migration/recovery boundary: detect pointers, refuse stale standalone artifacts,
rebuild from source, preserve external imports, validate exact membership, and finish owed reclaim.
`StoreRollbackExporter.DeletePointerAfterSourceRebuild` and its preservation tests remain essential.

The related store/read/coordinator footprint is roughly 8,885 lines; that is not a deletion estimate.
Acceptance: current standalone startup/refresh/search works across supported languages; legacy migration
preserves imports and shared data; failed migrations retain pointers; unrelated members are untouched.
Retain historical recovery fixtures. Reconcile [ADR-0005](../adr/ADR-0005-validated-store-pointer-adoption.md)
and [migration documentation](../julie-3-migration.md) explicitly rather than erasing history.

### 5. Freeze optional expansion and make its cost visible

**Strength: worth exploring. Risk: medium.** Keep the dashboard for diagnostics, existing content
imports, and indexed edits while measuring whether they help real tasks. Avoid expanding each into
a separate product during revival. Do not split everything into plugins: that adds packaging and
interface work before a benefit is known.

Keep local semantic retrieval and its existing default pending a current on/off evaluation.
Earlier results neither prove a stable benefit nor justify deleting it. A changed default requires
revisiting [ADR-0003](../adr/ADR-0003-semantic-retrieval-ownership.md). Preserve its zero-work off switch.
Keep extractor ownership, query-time reference resolution, exact/fallback provenance, atomic rebuild
promotion, bounded scanning, and source-freshness guards. These protect the evidence agents rely on.

## Sequence and decision boundary

1. Verify installed tool discovery, preserve the existing metadata fix, and publish honest CT limits.
2. Run the native-agent evaluation before choosing a new interface. Use its traces to simplify the
   most expensive core workflow, then repeat only the affected comparisons.
3. Retire unsupported writer paths through the migration checks above. This can proceed independently
   once that removal is approved; it need not wait for a CT redesign.
4. Decide whether to retain automatic CT based on demonstrated benefit. Until then, maintain it
   without expanding its scope. Decide other removals from task evidence, not historical call counts.

These changes need product agreement where they remove capabilities or revise accepted contracts.
This review does not approve a new MCP surface, change semantic defaults, prune registries/caches,
remove legacy recovery, or release the existing dirty tree.

## Verification of this review

- `dotnet build Miller.slnx -c Release --no-restore`: succeeded, zero warnings/errors (48.57 s).
- Focused Release tests for `McpToolSchemaTests`, `AgentInstructionsTests`, and
  `HostStartupRegistrationTests`: 84 passed, zero skipped/failed. This verifies discovery metadata,
  guidance contracts, and startup wiring; it does not prove agent adoption or CT selection quality.
- Live registered-workspace discovery and a natural-language search returned results. The search
  returned migration-related code and documentation with `freshness: unconfirmed`; it is a smoke
  observation, not a freshness or relevance benchmark.
- Additional batched health/navigation diagnostics were canceled after not completing promptly.
  Their location of delay was not isolated; no latency or health conclusion is drawn from them.
- Current inventory uses tracked `.cs` files only; cache allocation uses unique `(device,inode)`
  identities and `st_blocks`, avoiding double-counted hard links. No cleanup was performed.
- No broad suite or replay rerun was performed for these documentation changes. Historical results
  retain their original version, sample, and methodological limits.
- All seven existing worktrees were inventoried. Main had the previously listed edits;
  `v1.26.0-mcp-dogfood` had an untracked `.tools` path; the other five were clean. No branch changed.
