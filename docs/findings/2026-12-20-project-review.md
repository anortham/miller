# Miller project review, December 20, 2026

Reviewed source based on `52b180eb` for the upgrade from Miller v1.30.0.
The [migration guide](../julie-3-migration.md) covers the one-time rebuild.

## Findings and fixes

| User impact | Change |
| --- | --- |
| Opening a schema 7 workspace failed with `schema_migration_required`. Search then rejected the old index. | The shared refresh path recognizes Julie's structured error and retries once through the staged rebuild path. Other incompatibilities do not trigger this retry. The failure journal records a failed repair as a schema repair. |
| Cache cleanup could remove a package still in use by a long-running plugin session. | Each new launcher marks its version while running. Pruning checks live processes across platform directories and skips versions it cannot inspect. Older launchers do not create these markers. |
| Impact analysis could miss files when Git quoted their names. | Decode quoted paths and UTF-8 octal escapes, including mixed rename headers. |
| A wildcard filter with repeated stars could spend excessive time backtracking. | Match glob tokens with bounded work proportional to pattern length times path length. |
| Provider setup exceptions could leave a continuous test run and its cases marked running. | Include setup in the existing failure handler so the run ends and selected cases revert to a retryable state. |
| The tests CLI advertised local selectors it rejected. | Resolve `current` and `primary` locally, including before registration. |
| Manual installation examples pointed to v1.29.1. | Match the [published v1.30.0 archives](https://github.com/anortham/miller/releases/tag/v1.30.0) and distinguish them from source builds. |

## Upgrade evidence

- Downloaded each of Miller's four [Julie 3.13.0 archives](https://github.com/anortham/julie-extractors/releases/tag/v3.13.0) and verified SHA-256 against GitHub release metadata. Executed the Linux x64 binary.
- Built an isolated index with Julie 3.7.2, changed a class in source and imported a document using the old Miller build. Reproduced the open failure, then verified the fixed build created a new artifact ID, reported schema 8, found the changed class and retained the same imported document ID and text.
- Exercised CLI search, inspect, context, trace, impact, patterns, report, symbol and reference exports, incremental refresh and CT status. The MCP server advertised ten tools. Scoped search, inspect and trace returned the updated definition and caller. These smoke checks used lexical retrieval with CT off.
- Scanned Julie's `fixtures/extraction` at `89585ca4`. SQLite grouping by language and symbol kind produced 399 groups. All 42 advertised languages had files and structural facts. The corpus yielded 696,027 symbols across 41 languages (`go.sum` contributed facts only) and 743,732 structural facts. Julie reported zero failed files, two unsupported files and 40 parse diagnostics. It skipped the oversized validation matrix.
- Regenerated the seven-source QML fixture with the release binary, excluding the previous database. The schema, resolution and QML checks passed. Schema 8 allows a null identifier site. Regression coverage checks that graph traversal still works without fabricating an exact source location.

## Verification on Linux x64

| Check | Result |
| --- | --- |
| Release build | 0 warnings, 0 errors |
| Fast suite | 10,535 passed, 9 skipped |
| Scale suite | 208 passed, 64 skipped |
| Continuous testing | Foreground run returned green across all three projects on the existing local index (revision 22) |
| Plugin and site | 107 plugin tests and one site test passed |
| Python scripts | 438 passed, 2 skipped in a fresh environment with the pinned benchmark dependencies |
| NuGet audit | No vulnerable packages reported, including transitive dependencies |

The .NET suites used a temporary directory on tmpfs. Skips include platform-specific cases, retired store workflows, unavailable provider toolchains, optional snapshots and the broker soak. Windows execution and package validation remain release gates. The checksum checks do not exercise the macOS or Windows binaries.

## Opportunities for the next release cycle

1. Measure time and peak disk usage of the first schema rebuild on large user workspaces. The staged rebuild keeps both artifacts until promotion, so a small fixture cannot establish the cost for a monorepo.
2. Repeat the [CT selection replay](2026-10-15-ct-replay.md) before broadening automatic test selection. This review fixes stuck runs. It does not establish how often selection finds a failing test.
3. Compare task completion time and accuracy for search, inspect and trace on representative user projects. The [October review](2026-10-29-revival-review.md) describes a matched evaluation. Correct smoke results alone cannot establish a productivity improvement.
4. Show logical cache size separately from allocated space in continuous testing diagnostics. A local run logged about 77 GB against the 20 GiB budget, while `du` measured 4.4 GiB for the largest build root and 167 GiB when counting hard links repeatedly. The measurements have different scopes and timing. The warning alone cannot establish how much space cleanup would reclaim.
