using Microsoft.Data.Sqlite;
using Miller.Core.Editing;
using Miller.Core.Resolution;
using Miller.Indexing.Reads;
using Miller.Indexing.Resolution;

namespace Miller.Indexing;

/// <summary>
/// The M2 on-demand detail reader over a julie extract DB. Where <see cref="SqliteSymbolReader"/> does the
/// single bulk startup pass that builds the in-memory index, <see cref="ExtractReader"/> answers the
/// lower-volume per-<c>inspect</c> queries: symbol detail (doc/visibility/body spans), name-based references
/// (the <c>identifiers</c> table), and the body slice re-sourced from DISK. v1 stores no file content in the
/// DB (<c>files</c> has only <c>content_hash</c>/<c>content_bytes</c>), so <see cref="ReadBody"/> reads the
/// on-disk file by the symbol's byte span — but ONLY after verifying the disk file's BLAKE3 still matches the
/// stored <c>files.content_hash</c> (the hard freshness invariant: a drifted file is never sliced; the caller
/// gets <c>null</c>). It opens <c>Mode=ReadOnly</c> like the startup reader, never writes, and parameterizes
/// every query. Offsets are UTF-8 byte indices into decoded source text, while hashes and content byte counts
/// remain over the original on-disk bytes.
///
/// The schema gate already ran at startup (<see cref="SqliteSymbolReader.Read"/>), so these reads do not
/// re-gate — they just re-open the read-only connection. All offsets follow julie's contract: byte offsets
/// are absolute UTF-8 byte indices into the file content; lines are 1-based.
/// </summary>
public sealed class ExtractReader
{
    public static SymbolDetail? ReadDetail(IWorkspaceReadSession session, string symbolId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        return session.Read(connection => ReadDetail(connection, symbolId));
    }

    /// <summary>
    /// Read one symbol's detail by opaque id, or null if no such symbol exists.
    /// </summary>
    /// <exception cref="FileNotFoundException">The DB file does not exist.</exception>
    public static SymbolDetail? ReadDetail(string dbPath, string symbolId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        using var connection = Open(dbPath);

        return ReadDetail(connection, symbolId);
    }

    private static SymbolDetail? ReadDetail(SqliteConnection connection, string symbolId)
    {
        using var command = connection.CreateCommand();
        // v1: keyed by symbol_id (was id). code_context is GONE from v1 symbols (it lives only on identifiers),
        // so it is no longer selected (reconciliation #11). By-name reads (D6) decouple value from SELECT order.
        command.CommandText = """
            SELECT doc_comment, visibility,
                   body_start_byte, body_end_byte, body_start_line, body_end_line, body_hash
            FROM symbols WHERE symbol_id = $id;
            """;
        command.Parameters.AddWithValue("$id", symbolId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        int oDocComment = reader.GetOrdinal("doc_comment");
        int oVisibility = reader.GetOrdinal("visibility");
        int oBodyStartByte = reader.GetOrdinal("body_start_byte");
        int oBodyEndByte = reader.GetOrdinal("body_end_byte");
        int oBodyStartLine = reader.GetOrdinal("body_start_line");
        int oBodyEndLine = reader.GetOrdinal("body_end_line");
        int oBodyHash = reader.GetOrdinal("body_hash");

        return new SymbolDetail(
            DocComment: reader.IsDBNull(oDocComment) ? null : reader.GetString(oDocComment),
            Visibility: reader.IsDBNull(oVisibility) ? null : reader.GetString(oVisibility),
            BodyStartByte: reader.IsDBNull(oBodyStartByte) ? null : reader.GetInt32(oBodyStartByte),
            BodyEndByte: reader.IsDBNull(oBodyEndByte) ? null : reader.GetInt32(oBodyEndByte),
            BodyStartLine: reader.IsDBNull(oBodyStartLine) ? null : reader.GetInt32(oBodyStartLine),
            BodyEndLine: reader.IsDBNull(oBodyEndLine) ? null : reader.GetInt32(oBodyEndLine),
            BodyHash: reader.IsDBNull(oBodyHash) ? null : reader.GetString(oBodyHash));
    }

    /// <summary>
    /// Read one symbol's complexity facts, or null when the extract recorded none (older artifact data, a
    /// language without complexity coverage, or a symbol kind the algorithm skips). Deterministic on the
    /// (theoretical) multi-algorithm case by ordering on algorithm_id.
    /// </summary>
    /// <exception cref="FileNotFoundException">The DB file does not exist.</exception>
    public static SymbolComplexity? ReadSymbolComplexity(string dbPath, string symbolId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        using var connection = Open(dbPath);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT algorithm_id, covered_lines, decision_count, loop_count, max_nesting_depth, parameter_count
            FROM complexity_metrics
            WHERE symbol_id = $id AND scope = 'symbol'
            ORDER BY algorithm_id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", symbolId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return new SymbolComplexity(
            AlgorithmId: reader.GetString(0),
            CoveredLines: reader.GetInt64(1),
            DecisionCount: reader.GetInt64(2),
            LoopCount: reader.GetInt64(3),
            MaxNestingDepth: reader.GetInt64(4),
            ParameterCount: reader.IsDBNull(5) ? null : reader.GetInt64(5));
    }

    public static SymbolComplexity? ReadSymbolComplexity(IWorkspaceReadSession session, string symbolId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        return session.Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT algorithm_id, covered_lines, decision_count, loop_count, max_nesting_depth, parameter_count
                FROM complexity_metrics
                WHERE symbol_id = $id AND scope = 'symbol'
                ORDER BY algorithm_id
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$id", symbolId);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            return new SymbolComplexity(
                AlgorithmId: reader.GetString(0),
                CoveredLines: reader.GetInt64(1),
                DecisionCount: reader.GetInt64(2),
                LoopCount: reader.GetInt64(3),
                MaxNestingDepth: reader.GetInt64(4),
                ParameterCount: reader.IsDBNull(5) ? null : reader.GetInt64(5));
        });
    }

    /// <summary>
    /// Read the byte-span facts an M6 edit operation needs about one symbol, or null if no such symbol exists.
    /// Returns the WHOLE-symbol span (<c>[start_byte, end_byte)</c>) plus the BODY span
    /// (<c>[body_start_byte, body_end_byte)</c>) — so the Server derives the signature span as
    /// <c>[start_byte, body_start_byte)</c> and the body span directly (verified-fact 1). A symbol with no body
    /// (e.g. a field) carries NULL <c>body_start_byte</c>/<c>body_end_byte</c>; those are preserved as null here
    /// so the planner rejects body/signature ops with a clean message rather than splicing garbage. The whole-span
    /// <c>start_byte</c>/<c>end_byte</c> are NOT NULL for a real extract; a defensive 0 is used if julie ever
    /// emits NULL (a degenerate span the planner then rejects as out-of-range).
    /// </summary>
    /// <exception cref="FileNotFoundException">The DB file does not exist.</exception>
    public static SymbolEditSpan? ReadEditSpan(string dbPath, string symbolId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        using var connection = Open(dbPath);
        return ReadEditSpan(connection, symbolId);
    }

    public static SymbolEditSpan? ReadEditSpan(IWorkspaceReadSession session, string symbolId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        return session.Read(connection => ReadEditSpan(connection, symbolId));
    }

    private static SymbolEditSpan? ReadEditSpan(SqliteConnection connection, string symbolId)
    {

        using var command = connection.CreateCommand();
        // v1: keyed by symbol_id (was id). By-name reads (D6).
        command.CommandText = """
            SELECT start_byte, end_byte, body_start_byte, body_end_byte, start_line, name
            FROM symbols WHERE symbol_id = $id;
            """;
        command.Parameters.AddWithValue("$id", symbolId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        int oStartByte = reader.GetOrdinal("start_byte");
        int oEndByte = reader.GetOrdinal("end_byte");
        int oBodyStartByte = reader.GetOrdinal("body_start_byte");
        int oBodyEndByte = reader.GetOrdinal("body_end_byte");
        int oStartLine = reader.GetOrdinal("start_line");
        int oName = reader.GetOrdinal("name");

        return new SymbolEditSpan(
            StartByte: reader.IsDBNull(oStartByte) ? 0 : reader.GetInt32(oStartByte),
            EndByte: reader.IsDBNull(oEndByte) ? 0 : reader.GetInt32(oEndByte),
            BodyStartByte: reader.IsDBNull(oBodyStartByte) ? null : reader.GetInt32(oBodyStartByte),
            BodyEndByte: reader.IsDBNull(oBodyEndByte) ? null : reader.GetInt32(oBodyEndByte),
            StartLine: reader.IsDBNull(oStartLine) ? 0 : reader.GetInt32(oStartLine),
            Name: reader.GetString(oName));
    }

    /// <summary>
    /// Legacy name-based identifier rows for <paramref name="name"/>. This method does not imply target
    /// resolution; use <see cref="ReferenceEvidenceReader"/> for symbol-specific inbound evidence.
    /// </summary>
    public static IReadOnlyList<SymbolRef> ReadReferences(string dbPath, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var connection = Open(dbPath);

        using var command = connection.CreateCommand();
        // v1: identifiers.file_path → path, id → identifier_id (ORDER BY). By-name reads (D6).
        command.CommandText = """
            SELECT name, kind, path, start_line, containing_symbol_id
            FROM identifiers WHERE name = $name
            ORDER BY path, start_line, identifier_id;
            """;
        command.Parameters.AddWithValue("$name", name);
        return ReadRefs(command);
    }

    /// <summary>
    /// The one-hop callees of a symbol: identifier rows whose <c>containing_symbol_id</c> is
    /// <paramref name="containingSymbolId"/> AND <c>kind = 'call'</c>. Empty if none.
    /// </summary>
    public static IReadOnlyList<SymbolRef> ReadCallees(string dbPath, string containingSymbolId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containingSymbolId);
        using var connection = Open(dbPath);

        using var command = connection.CreateCommand();
        // v1: identifiers.file_path → path, id → identifier_id (ORDER BY). By-name reads (D6).
        command.CommandText = """
            SELECT name, kind, path, start_line, containing_symbol_id
            FROM identifiers WHERE containing_symbol_id = $cid AND kind = 'call'
            ORDER BY path, start_line, identifier_id;
            """;
        command.Parameters.AddWithValue("$cid", containingSymbolId);
        return ReadRefs(command);
    }

    private static IReadOnlyList<SymbolRef> ReadRefs(SqliteCommand command)
    {
        var results = new List<SymbolRef>();
        using var reader = command.ExecuteReader();
        int oName = reader.GetOrdinal("name");
        int oKind = reader.GetOrdinal("kind");
        int oPath = reader.GetOrdinal("path");
        int oStartLine = reader.GetOrdinal("start_line");
        int oContaining = reader.GetOrdinal("containing_symbol_id");
        while (reader.Read())
        {
            results.Add(new SymbolRef(
                Name: reader.GetString(oName),
                Kind: reader.GetString(oKind),
                FilePath: reader.GetString(oPath),
                StartLine: reader.IsDBNull(oStartLine) ? 0 : reader.GetInt32(oStartLine),
                ContainingSymbolId: reader.IsDBNull(oContaining) ? null : reader.GetString(oContaining)));
        }
        return results;
    }

    /// <summary>
    /// Legacy name-based rename sites for <paramref name="name"/>, ordered by path and byte offset. Each
    /// <see cref="IdentifierSite"/> carries the exact UTF-8 token span, but this method does not resolve the
    /// occurrence to a target symbol. Rows without a usable byte span are omitted.
    /// </summary>
    /// <exception cref="FileNotFoundException">The DB file does not exist.</exception>
    public static IReadOnlyList<IdentifierSite> ReadIdentifierSites(string dbPath, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var connection = Open(dbPath);
        return ReadIdentifierSites(connection, name);
    }

    public static IReadOnlyList<IdentifierSite> ReadIdentifierSites(IWorkspaceReadSession session, string name)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return session.Read(connection => ReadIdentifierSites(connection, name));
    }

    private static IReadOnlyList<IdentifierSite> ReadIdentifierSites(SqliteConnection connection, string name)
    {

        using var command = connection.CreateCommand();
        // v1: identifiers.file_path → path. By-name reads (D6).
        command.CommandText = """
            SELECT path, start_byte, end_byte, start_line
            FROM identifiers WHERE name = $name
            ORDER BY path, start_byte;
            """;
        command.Parameters.AddWithValue("$name", name);

        var results = new List<IdentifierSite>();
        using var reader = command.ExecuteReader();
        int oPath = reader.GetOrdinal("path");
        int oStartByte = reader.GetOrdinal("start_byte");
        int oEndByte = reader.GetOrdinal("end_byte");
        int oStartLine = reader.GetOrdinal("start_line");
        while (reader.Read())
        {
            // A NULL byte span has no token to rewrite — skip it rather than emit a degenerate (0,0) edit.
            if (reader.IsDBNull(oStartByte) || reader.IsDBNull(oEndByte))
                continue;

            results.Add(new IdentifierSite(
                FilePath: reader.GetString(oPath),
                StartByte: reader.GetInt32(oStartByte),
                EndByte: reader.GetInt32(oEndByte),
                StartLine: reader.IsDBNull(oStartLine) ? 0 : reader.GetInt32(oStartLine)));
        }
        return results;
    }

    /// <summary>Import symbols whose statement may mention <paramref name="name"/>, ordered by path and position.</summary>
    /// <exception cref="FileNotFoundException">The DB file does not exist.</exception>
    public static IReadOnlyList<ImportSymbolSite> ReadImportSymbols(string dbPath, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var connection = Open(dbPath);
        return ReadImportSymbols(connection, name);
    }

    /// <inheritdoc cref="ReadImportSymbols(string, string)"/>
    public static IReadOnlyList<ImportSymbolSite> ReadImportSymbols(IWorkspaceReadSession session, string name)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return session.Read(connection => ReadImportSymbols(connection, name));
    }

    private static List<ImportSymbolSite> ReadImportSymbols(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT path, language, name, start_line, end_line, start_byte, end_byte, metadata_json
            FROM symbols
            WHERE kind = 'import'
              AND start_line IS NOT NULL
              AND (instr(name, $name) > 0 OR instr(signature, $name) > 0 OR instr(metadata_json, $name) > 0)
            ORDER BY path, start_line, start_byte;
            """;
        command.Parameters.AddWithValue("$name", name);

        var results = new List<ImportSymbolSite>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int startLine = reader.GetInt32(3);
            results.Add(new ImportSymbolSite(
                FilePath: reader.GetString(0),
                Language: reader.GetString(1),
                StartLine: startLine,
                EndLine: reader.IsDBNull(4) ? startLine : reader.GetInt32(4),
                StartByte: reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                EndByte: reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                Binding: ImportBinding.FromSymbol(
                    reader.GetString(2),
                    FactMetadataParser.ParseImport(reader.IsDBNull(7) ? null : reader.GetString(7)))));
        }

        return results;
    }

    /// <summary>
    /// Slice a symbol's body text out of the on-disk file. v1 stores no file content in the DB, so the text is
    /// re-sourced from disk: <paramref name="filePath"/> (a julie-relative path) is resolved against
    /// <paramref name="workspaceRoot"/>, and BEFORE any slice the disk file's BLAKE3 is compared to the stored
    /// <c>files.content_hash</c>. On a mismatch — or a missing manifest entry, missing/unreadable file — this
    /// returns an unavailable result rather than slicing stale bytes (the design §7 hard invariant: the stored byte offsets
    /// address the INDEXED content, so slicing a drifted file would return the WRONG bytes). When fresh, prefers
    /// the absolute UTF-8 byte span [<paramref name="startByte"/>, <paramref name="endByte"/>); if either byte
    /// offset is NULL, falls back to a 1-based line slice [<paramref name="startLine"/>, <paramref name="endLine"/>].
    /// Also returns an unavailable result when no usable span is supplied or the span is degenerate.
    /// </summary>
    /// <exception cref="FileNotFoundException">The DB file does not exist.</exception>
    public static BodyReadResult ReadBody(
        string dbPath, string workspaceRoot, string filePath,
        int? startByte, int? endByte, int? startLine, int? endLine)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        // No usable span at all → nothing to read (caller renders a "body unavailable" note).
        bool hasByteSpan = startByte is not null && endByte is not null;
        bool hasLineSpan = startLine is not null && endLine is not null;
        if (!hasByteSpan && !hasLineSpan)
            return BodyReadResult.Unavailable(BodyUnavailableReason.NoSpanRecorded);

        // Re-source from disk WITH the hard freshness invariant: a drifted (or missing) file yields an
        // unavailable result, never a slice of stale bytes.
        FileContentResult verified = ReadVerifiedFileContent(dbPath, workspaceRoot, filePath);
        if (verified.UnavailableReason is { } unavailableReason)
            return BodyReadResult.Unavailable(unavailableReason);
        if (verified.Text is null)
            return BodyReadResult.Unavailable(BodyUnavailableReason.InvalidSpan);
        string content = verified.Text;
        if (content.Length == 0)
            return BodyReadResult.Unavailable(BodyUnavailableReason.EmptyFile);

        if (hasByteSpan)
        {
            string? sliced = SliceByBytes(content, startByte!.Value, endByte!.Value);
            if (sliced is not null)
                return BodyReadResult.Available(sliced);
            // A byte span that fell outside the content degrades to the line slice.
        }

        if (hasLineSpan)
        {
            string? sliced = SliceByLines(content, startLine!.Value, endLine!.Value);
            if (sliced is not null)
                return BodyReadResult.Available(sliced);
        }

        return BodyReadResult.Unavailable(BodyUnavailableReason.InvalidSpan);
    }

    public static BodyReadResult ReadBody(
        IWorkspaceReadSession session,
        string workspaceRoot,
        string filePath,
        int? startByte,
        int? endByte,
        int? startLine,
        int? endLine)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        bool hasByteSpan = startByte is not null && endByte is not null;
        bool hasLineSpan = startLine is not null && endLine is not null;
        if (!hasByteSpan && !hasLineSpan)
            return BodyReadResult.Unavailable(BodyUnavailableReason.NoSpanRecorded);

        FileContentResult verified = ReadVerifiedFileContent(session, workspaceRoot, filePath);
        if (verified.UnavailableReason is { } unavailableReason)
            return BodyReadResult.Unavailable(unavailableReason);
        if (verified.Text is null)
            return BodyReadResult.Unavailable(BodyUnavailableReason.InvalidSpan);
        string content = verified.Text;
        if (content.Length == 0)
            return BodyReadResult.Unavailable(BodyUnavailableReason.EmptyFile);
        if (hasByteSpan)
        {
            string? sliced = SliceByBytes(content, startByte!.Value, endByte!.Value);
            if (sliced is not null)
                return BodyReadResult.Available(sliced);
        }
        if (hasLineSpan)
        {
            string? sliced = SliceByLines(content, startLine!.Value, endLine!.Value);
            if (sliced is not null)
                return BodyReadResult.Available(sliced);
        }
        return BodyReadResult.Unavailable(BodyUnavailableReason.InvalidSpan);
    }

    /// <summary>Read an indexed symbol body through the same freshness-guarded line span used by inspect.</summary>
    public static BodyReadResult ReadBody(
        string dbPath,
        string workspaceRoot,
        IndexedSymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        SymbolDetail? detail = ReadDetail(dbPath, symbol.SymbolId);
        if (detail is null)
            return BodyReadResult.Unavailable(BodyUnavailableReason.NoSpanRecorded);
        return ReadBody(
            dbPath,
            workspaceRoot,
            symbol.FilePath,
            detail.BodyStartByte,
            detail.BodyEndByte,
            detail.BodyStartLine,
            detail.BodyEndLine);
    }

    public static BodyReadResult ReadBody(
        IWorkspaceReadSession session,
        string workspaceRoot,
        IndexedSymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(symbol);
        SymbolDetail? detail = ReadDetail(session, symbol.SymbolId);
        if (detail is null)
            return BodyReadResult.Unavailable(BodyUnavailableReason.NoSpanRecorded);
        return ReadBody(
            session,
            workspaceRoot,
            symbol.FilePath,
            detail.BodyStartByte,
            detail.BodyEndByte,
            detail.BodyStartLine,
            detail.BodyEndLine);
    }

    /// <summary>
    /// The canonical <c>root_path</c> the artifact was extracted from, recorded in <c>artifact_metadata</c>
    /// (v1's single metadata surface), or null if the key is absent. Startup derives the stable workspace id
    /// from this (SHA-256 of the canonical root) and uses it as the artifact-identity check (reconciliation #14):
    /// v1 has no <c>workspace_id</c> metadata key, so identity is the root path, not a stored id.
    /// </summary>
    /// <param name="commandTimeoutSeconds">
    /// How long to wait on a locked artifact before SQLITE_BUSY surfaces; null keeps the provider default.
    /// </param>
    public static string? ReadRootPath(string dbPath, int? commandTimeoutSeconds = null)
    {
        using var connection = Open(dbPath);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT value FROM artifact_metadata WHERE key = 'root_path';";
        if (commandTimeoutSeconds is { } timeout)
            command.CommandTimeout = timeout;
        try
        {
            var value = command.ExecuteScalar();
            return value is string s ? s : null;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1
            && ex.Message.Contains("artifact_metadata", StringComparison.OrdinalIgnoreCase))
        {
            // A pre-v1 julie-server DB (or a corrupt/truncated artifact) has no artifact_metadata table. Treat the
            // missing table as an UNKNOWN root (null) — not an error — so the bootstrap's DecideBootstrapScan
            // force-rescans and julie-extract rebuilds the DB as a v1 artifact (verified: `scan --force` cleanly
            // overwrites a foreign-schema DB). Throwing here would propagate out of bootstrap StartAsync and crash
            // server startup for anyone upgrading with an existing .miller/symbols.db, defeating the documented
            // self-healing upgrade (reconciliation #14). Mirrors ExtractFileHashReader.ReadHashAlgorithm's tolerance.
            return null;
        }
    }

    /// <summary>The result of reading a symbol body from the verified on-disk file.</summary>
    public readonly record struct BodyReadResult(string? Text, BodyUnavailableReason? UnavailableReason)
    {
        public static BodyReadResult Available(string text) => new(text, null);

        public static BodyReadResult Unavailable(BodyUnavailableReason reason) => new(null, reason);
    }

    public enum BodyUnavailableReason
    {
        NoSpanRecorded,
        FileHashUnavailable,
        UnsafePath,
        MissingFile,
        StaleFile,
        EmptyFile,
        InvalidEncoding,
        InvalidSpan,
    }

    /// <summary>The verified on-disk file text, or the reason the file cannot be trusted for body slicing.</summary>
    internal readonly record struct FileContentResult(string? Text, BodyUnavailableReason? UnavailableReason);

    // Re-source the on-disk file for <paramref name="relPath"/> (resolved against <paramref name="workspaceRoot"/>),
    // returning decoded source text ONLY if the disk bytes' BLAKE3 still matches the stored files.content_hash. On a
    // missing manifest entry, missing file, hash mismatch, or unsupported encoding, returns an unavailable reason
    // so the caller never slices drifted or undecodable bytes (the §7 hard invariant). The hash compare is blake3-only (hash-domain split,
    // reconciliation #9): NormalizeHash strips a blake3: scheme token ONLY.
    private static FileContentResult ReadVerifiedFileContent(string dbPath, string workspaceRoot, string relPath)
    {
        // D2's ReadFileHash already returns BARE hex (it strips julie's "blake3:" prefix via NormalizeHash).
        string? storedHash = ExtractFileHashReader.ReadFileHash(dbPath, relPath);
        if (string.IsNullOrWhiteSpace(storedHash))
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.FileHashUnavailable);

        // Trust boundary (finding 3): julie-extract records ROOT-RELATIVE paths. A rooted path, or one that
        // escapes the workspace root via "..", must never reach File.ReadAllBytes — a corrupt or tampered artifact
        // could otherwise disclose a file OUTSIDE the workspace through the inspect surface (and the content_hash
        // gate below would not stop it if the artifact recorded the external file's real hash). The shared
        // WorkspaceRelativePath check resolves under the canonical root and fails CLOSED (null) on violation; a
        // legitimate root-relative path always stays under the root, so this never rejects a real read.
        string? abs = WorkspaceRelativePath.ResolveUnderRoot(workspaceRoot, relPath);
        if (abs is null)
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.UnsafePath);
        if (!File.Exists(abs))
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.MissingFile);

        byte[] bytes = File.ReadAllBytes(abs);
        string diskHash = ContentHasher.Blake3Hex(bytes); // bare hex
        // Idempotent belt-and-suspenders in case a caller ever passes a still-prefixed hash; blake3-only.
        if (!StringComparer.OrdinalIgnoreCase.Equals(diskHash, ContentHasher.NormalizeHash(storedHash)))
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.StaleFile);

        return SourceTextDecoder.TryDecode(bytes, out string text)
            ? new FileContentResult(Text: text, UnavailableReason: null)
            : new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.InvalidEncoding);
    }

    private static FileContentResult ReadVerifiedFileContent(
        IWorkspaceReadSession session,
        string workspaceRoot,
        string relPath)
    {
        string? storedHash = ExtractFileHashReader.ReadFileHash(session, relPath);
        if (string.IsNullOrWhiteSpace(storedHash))
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.FileHashUnavailable);
        string? abs = WorkspaceRelativePath.ResolveUnderRoot(workspaceRoot, relPath);
        if (abs is null)
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.UnsafePath);
        if (!File.Exists(abs))
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.MissingFile);
        byte[] bytes = File.ReadAllBytes(abs);
        string diskHash = ContentHasher.Blake3Hex(bytes);
        if (!StringComparer.OrdinalIgnoreCase.Equals(diskHash, ContentHasher.NormalizeHash(storedHash)))
            return new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.StaleFile);
        return SourceTextDecoder.TryDecode(bytes, out string text)
            ? new FileContentResult(Text: text, UnavailableReason: null)
            : new FileContentResult(Text: null, UnavailableReason: BodyUnavailableReason.InvalidEncoding);
    }

    // julie byte offsets are absolute UTF-8 byte indices into decoded source text; C# strings are UTF-16. Encode, slice on bytes,
    // decode. Returns null on a degenerate or out-of-range span so the caller can degrade gracefully.
    private static string? SliceByBytes(string content, int startByte, int endByte)
        => SourceTextDecoder.SliceUtf8ByteSpan(content, startByte, endByte);

    // 1-based inclusive line slice. Splits on '\n' keeping the original newlines between joined lines.
    private static string? SliceByLines(string content, int startLine, int endLine)
    {
        if (startLine < 1 || endLine < startLine)
            return null;
        string[] lines = content.Split('\n');
        if (startLine > lines.Length)
            return null;
        int from = startLine - 1;
        int toInclusive = Math.Min(endLine, lines.Length) - 1;
        if (toInclusive < from)
            return null;
        return string.Join('\n', lines[from..(toInclusive + 1)]);
    }

    // Share the single D4 read discipline used by SqliteSymbolReader + FreshnessReader: file-exists check +
    // WAL-sidecar writable-dir probe + Mode=ReadOnly + SQLITE_READONLY→InvalidOperationException mapping. This
    // keeps every read path consistent and surfaces a clear, actionable error (a missing file or a non-writable
    // DB directory) instead of a cryptic SQLITE_READONLY (code 8) mid-stream (finding-2).
    private static SqliteConnection Open(string dbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        return SqliteReadOnlyAccess.Open(dbPath);
    }
}
