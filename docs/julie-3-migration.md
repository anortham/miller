# Julie 3.x migration

Miller v1.31.0 and source builds pin julie-extract 3.17.1 (SQLite schema 9).
Miller v1.30.0 release archives bundle julie-extract 3.7.2 (schema 7).
Moving from schema 7 or 8 to 9 requires a full rebuild from source into a new database.
Miller starts that rebuild itself; the steps below describe what to expect.
Keep the existing workspace and its imported content in place during the upgrade.
Miller v1.29.1 and earlier archives bundle the older extractor and storage backend.

Julie 3.0 removed the `store` and `export` commands. Its standalone SQLite
artifact remains compatible with Miller's readers. Miller uses a separate
`.miller/symbols.db` in each checkout; it does not recreate the removed upstream
storage backend. Existing MCP tools and CLI workflows remain available.

## Upgrade

Upgrade every client that opens the same workspace. Miller v1.30.0 and earlier cannot read a schema 9
index, and v1.30.0 replaces it with a schema 7 index when it starts. Two versions on one workspace
therefore rebuild the index in turn. Miller v1.31.0 does not replace an index that a newer extractor wrote;
it reports that Miller must be upgraded. There are two exceptions: a project folder that was moved or copied
with its `.miller` folder is indexed again, and `MILLER_ALLOW_EXTRACTOR_DOWNGRADE=1` permits the replacement.

1. Stop existing Miller MCP servers and CT daemons before switching builds.
   Restart every client using Miller so an older store writer cannot recreate a
   workspace pointer during migration.
2. Remove an explicit `MILLER_INDEX_STORE=on` setting. The pinned Julie runtime
   does not support store mode. `MILLER_INDEX_STORE=off` remains usable.
3. Install the v1.31.0 release archive or update the agent plugin. For a source
   checkout, restore and build:

   ```bash
   bash scripts/restore-julie-extract.sh
   bash scripts/restore-semantic-sidecar.sh
   dotnet build Miller.slnx -c Release
   ```

   On Windows, use the corresponding `.ps1` restore scripts.
4. Run `miller workspace refresh` from the checkout or open the workspace with
   the new build. When Julie reports an old schema, Miller retries once with
   a full rebuild. Allow space for both indexes until the new one replaces
   the old one. Leave `MILLER_FULL_REBUILD_INPLACE` unset because Julie cannot
   write schema 9 into an older database. Store-backed workspaces also
   require a full source rebuild before Miller can serve the standalone index.
   If an older Miller session still holds the writer lock, v1.31.0 asks it to release the lock and
   waits for up to 30 seconds. Close the older session if the workspace stays unavailable.
5. Check `workspace status` and `workspace health`, then search for a known
   symbol and any imported document. CT verdicts from the old index generation
   become stale; start the new CT daemon explicitly if testing is enabled.

## Data safety

Migration holds the workspace writer lock and rebuilds into the normal staging
artifact before promotion. The workspace's old store pointer remains until the
rebuild and import preservation succeed. A failed or cancelled migration must
not expose an old standalone artifact as current.

External and web imports are copied from the old per-view content sidecar into
the workspace content corpus. If a damaged pointer cannot be resolved through
the exact registered family/view, migration refuses to discard it; recover the
pointer before retrying. Unreadable imported-content databases also block the
switch. The original shared family store is retained;
migration does not delete its databases or other workspaces' sidecars. Source,
search, and semantic projections are rebuilt for the new artifact identity.

Historical family-store contracts and tests describe older Miller builds and
recovery fixtures. They do not imply that Julie 3.x supports the removed CLI.
