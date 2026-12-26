using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Miller.Indexing;

/// <summary>
/// Subprocess wrapper over the pinned <c>julie-extract</c> binary. Builds argv via
/// <see cref="ProcessStartInfo.ArgumentList"/> (no shell), captures stdout/stderr separately, and maps the
/// exit code to a typed outcome: 0 → parsed <see cref="ExtractReport"/>; 1 → either a returned partial report
/// (consistent artifact) or <see cref="JulieExtractFailedException"/> (the failed report's diagnostics + stderr);
/// 2 → <see cref="JulieExtractUsageException"/> (stderr-only); 3 → <see cref="IncompatibleExtractException"/>
/// (schema/contract/root incompatible); else → <see cref="JulieExtractException"/>. All paths passed to
/// julie-extract are absolute. On an exit-0 success the runner additionally cross-checks the report's
/// artifact schema/contract versions against <see cref="MillerExtractContract"/> and throws
/// <see cref="IncompatibleExtractException"/> on a mismatch (julie-extract only self-rejects a *newer* DB, so
/// catching an older/drifted one is Miller's job — D5).
///
/// The pure seams (argv builders, <see cref="ParseReport"/>, <see cref="Interpret"/>) are static so the
/// contract suite pins them without spawning a process; the live spawn is the Scale suite. The live
/// <see cref="Run"/> bounds the wait on a hung child (<see cref="DefaultTimeout"/>) and kills the process tree
/// on timeout so a wedged bootstrap can never hang the host graph (§10A).
/// </summary>
public sealed class JulieExtractRunner
{
    private const string ExactFileNamePrefix = "file:";

    // info opens read-only, takes no flock — `info --db <ABS_DB> --strict-schema --json` (NO --root).
    // scan binds the workspace/root — `scan --root <ABS_ROOT> --db <ABS_DB> --strict-schema --json --jobs <N>
    //   [--ignore-file <ABS_PATH>]... [--force]`.
    // update/delete touch one canonical file — `update|delete --root <ABS_ROOT> --db <ABS_DB> --file <ABS_CANON_FILE> --strict-schema --json` (M3);
    //   update additionally takes `[--ignore-file <ABS_PATH>]...`, delete does not accept the flag at all.
    // rebind retargets an artifact's recorded root — `rebind --root <ABS_ROOT> --db <ABS_DB> --strict-schema --json`
    //   (julie-extract 2.27.0); metadata only, no --file/--force/--ignore-file, and the one verb with no root gate.
    /// <summary>
    /// The default NO-PROGRESS bound on a single julie-extract invocation: the child is killed only after the
    /// artifact (db/-wal/-shm bytes) and its output have been silent this long. A fixed TOTAL cap cannot tell a
    /// hung child from a legitimately long scan — the same openclaw force-scan that takes ~90s idle exceeded
    /// 600s under fleet load and was killed mid-rebuild (2026-06-11 Eros field report). The absolute backstop
    /// is <see cref="ExtractWaitPolicy.HardTimeoutFor"/> of this value (§10A), overridable through
    /// <see cref="ExtractWaitPolicy.HardCapEnvironmentVariable"/> on this default path only.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private readonly string _binaryPath;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _hardTimeout;
    private readonly Action<string>? _onContainmentDegraded;

    /// <summary>Whether a containment-degradation sink is wired — a silent runner scan is uncontained-unannounced on Windows.</summary>
    internal bool HasContainmentSink => _onContainmentDegraded is not null;
    private readonly Func<Process, WindowsKillOnCloseJobAttachment> _attachContainmentJob;

    /// <summary>The resolved absolute path to the julie-extract binary this runner invokes.</summary>
    public string BinaryPath => _binaryPath;

    /// <summary>
    /// Create a runner bound to a specific binary path with the <see cref="DefaultTimeout"/>. Throws if the
    /// binary does not exist, pointing the operator at the restore script. Use <see cref="Locate"/> for the
    /// default resolution.
    /// </summary>
    /// <param name="onContainmentDegraded">
    /// Optional sink for the reason Windows orphan containment could not be established for a scan
    /// (<see cref="WindowsKillOnCloseJob"/>). The scan still runs — containment hygiene must never break the
    /// work it was protecting — but it runs UNCONTAINED, and on Windows nothing else covers that case because
    /// julie-extract's <c>--parent-pid</c> watchdog is Unix-only. Miller.Indexing is logger-free by design, so
    /// the caller (the indexer/bootstrap services, which hold an <c>ILogger</c>) supplies the sink; unwired, the
    /// degradation is silent.
    /// </param>
    /// <exception cref="FileNotFoundException">The binary does not exist at <paramref name="binaryPath"/>.</exception>
    public JulieExtractRunner(string binaryPath, Action<string>? onContainmentDegraded = null)
        : this(binaryPath, DefaultTimeout,
               ExtractWaitPolicy.HardTimeoutForEnvironment(DefaultTimeout, Environment.GetEnvironmentVariable),
               onContainmentDegraded, WindowsKillOnCloseJob.Attach)
    {
    }

    /// <summary>
    /// Create a runner bound to a specific binary path and a per-invocation stall timeout (test seam — the
    /// Scale timeout test passes a tiny value to force the kill path). The absolute cap is derived
    /// (<see cref="ExtractWaitPolicy.HardTimeoutFor"/>), so a tiny stall timeout still kills promptly even
    /// when the child is producing output.
    /// </summary>
    /// <exception cref="FileNotFoundException">The binary does not exist at <paramref name="binaryPath"/>.</exception>
    public JulieExtractRunner(string binaryPath, TimeSpan timeout)
        : this(binaryPath, timeout, ExtractWaitPolicy.HardTimeoutFor(timeout), null, WindowsKillOnCloseJob.Attach)
    {
    }

    /// <summary>
    /// Test seam for the containment path: <paramref name="attachContainmentJob"/> lets a test force the
    /// Windows job-object failure that is otherwise unreachable off Windows and unreproducible on it.
    /// </summary>
    internal JulieExtractRunner(
        string binaryPath,
        TimeSpan timeout,
        Action<string>? onContainmentDegraded,
        Func<Process, WindowsKillOnCloseJobAttachment> attachContainmentJob)
        : this(binaryPath, timeout, ExtractWaitPolicy.HardTimeoutFor(timeout),
               onContainmentDegraded, attachContainmentJob)
    {
    }

    private JulieExtractRunner(
        string binaryPath,
        TimeSpan timeout,
        TimeSpan hardTimeout,
        Action<string>? onContainmentDegraded,
        Func<Process, WindowsKillOnCloseJobAttachment> attachContainmentJob)
    {
        ArgumentNullException.ThrowIfNull(attachContainmentJob);
        ArgumentException.ThrowIfNullOrWhiteSpace(binaryPath);
        string abs = Path.GetFullPath(binaryPath);
        if (!File.Exists(abs))
            throw new FileNotFoundException(
                $"julie-extract binary not found at '{abs}'. Run scripts/restore-julie-extract.sh " +
                "(or restore-julie-extract.ps1 on Windows) to download the pinned " +
                $"v{MillerExtractContract.PinnedJulieExtractVersion} binary into .tools/.", abs);
        _binaryPath = abs;
        _timeout = timeout;
        _hardTimeout = hardTimeout;
        _onContainmentDegraded = onContainmentDegraded;
        _attachContainmentJob = attachContainmentJob;
    }

    /// <summary>
    /// Resolve the julie-extract binary: <c>.tools/julie-extract[.exe]</c> under <paramref name="toolsRoot"/>
    /// first, then PATH. Returns a constructed runner, or throws <see cref="FileNotFoundException"/> pointing at
    /// the restore script if absent.
    /// </summary>
    /// <param name="onContainmentDegraded">
    /// Optional sink for a Windows containment failure — see the constructor. Unwired, the degradation is
    /// silent, which on Windows means the orphan this whole path exists to prevent can happen unannounced.
    /// </param>
    public static JulieExtractRunner Locate(string toolsRoot, Action<string>? onContainmentDegraded = null) =>
        Locate(toolsRoot, (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries), onContainmentDegraded);

    /// <summary>
    /// Resolve the julie-extract binary using <paramref name="pathDirs"/> as the PATH search list (test seam —
    /// avoids ambient PATH flakiness when <c>julie-extract</c> is installed on a dev or CI machine).
    /// </summary>
    internal static JulieExtractRunner Locate(
        string toolsRoot, IReadOnlyList<string> pathDirs, Action<string>? onContainmentDegraded = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolsRoot);
        string binaryName = OperatingSystem.IsWindows() ? "julie-extract.exe" : "julie-extract";
        string toolsCandidate = Path.Combine(toolsRoot, binaryName);
        if (File.Exists(toolsCandidate))
            return new JulieExtractRunner(toolsCandidate, onContainmentDegraded);

        string? onPath = FindOnPath(binaryName, pathDirs);
        if (onPath is not null)
            return new JulieExtractRunner(onPath, onContainmentDegraded);

        throw new FileNotFoundException(
            $"julie-extract not found in '{toolsRoot}' or on PATH. Run scripts/restore-julie-extract.sh " +
            "(or restore-julie-extract.ps1 on Windows) to download the pinned " +
            $"v{MillerExtractContract.PinnedJulieExtractVersion} binary into .tools/.", toolsCandidate);
    }

    private static string? FindOnPath(string binaryName, IReadOnlyList<string> pathDirs)
    {
        foreach (var dir in pathDirs)
        {
            string candidate = Path.Combine(dir, binaryName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    // ---------- pure seams (testable without a process) ----------

    /// <summary>
    /// Build the argv for a <c>scan</c>:
    /// <c>scan --root &lt;absRoot&gt; --db &lt;absDb&gt; --strict-schema --json --jobs &lt;jobs&gt;
    /// [--ignore-file &lt;path&gt;]… [--force]</c>.
    /// v1 is a top-level subcommand with no parent verb and no workspace-id flag (the artifact binds the root
    /// itself). Paths must already be absolute (caller's responsibility for relative-CWD safety).
    /// <paramref name="jobs"/> is always emitted; <c>0</c> is julie-extract's rayon auto-detect
    /// (<see cref="ExtractJobsPolicy.RayonAuto"/>).
    /// <paramref name="ignoreFiles"/> are emitted in the given ORDER, which is their precedence: julie-extract
    /// concatenates them into one gitignore matcher, so last-match-wins makes the final file decisive
    /// (<see cref="ScanIgnorePolicy"/> puts Miller's invariant file there).
    /// <paramref name="supervision"/> adds the three process-lifecycle flags julie-extract 2.22.0 introduced
    /// (<see cref="ExtractSupervision"/>). Null or <see cref="ExtractSupervision.None"/> emits none of them and
    /// reproduces the earlier argv byte for byte.
    /// <paramref name="level"/> requests the extraction level (julie-extract 2.25.0 levels contract).
    /// <see cref="ExtractIndexLevel.Full"/> emits NO flag at all — full-level argv stays byte-identical to
    /// pre-levels Miller and works against a pre-levels binary; only <see cref="ExtractIndexLevel.Symbols"/>
    /// adds <c>--level symbols</c>, and only a NEW-artifact build may pass it (julie rejects a level that
    /// conflicts with an existing artifact's recorded level).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="jobs"/> is negative — julie-extract types
    /// the flag as <c>usize</c>, so a negative would surface as an opaque clap usage failure.</exception>
    /// <exception cref="ArgumentException">An <paramref name="ignoreFiles"/> entry is null or blank.</exception>
    public static IReadOnlyList<string> BuildScanArgs(
        string absDb, string absRoot, bool force, int jobs, IReadOnlyList<string>? ignoreFiles = null,
        ExtractSupervision? supervision = null, ExtractIndexLevel level = ExtractIndexLevel.Full)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absDb);
        ArgumentException.ThrowIfNullOrWhiteSpace(absRoot);
        ArgumentOutOfRangeException.ThrowIfNegative(jobs);
        var args = new List<string>
        {
            "scan", "--root", absRoot, "--db", absDb, "--strict-schema", "--json",
            "--jobs", jobs.ToString(CultureInfo.InvariantCulture),
        };
        if (level == ExtractIndexLevel.Symbols)
        {
            args.Add("--level");
            args.Add("symbols");
        }
        foreach (string ignoreFile in ignoreFiles ?? Array.Empty<string>())
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ignoreFile, nameof(ignoreFiles));
            args.Add("--ignore-file");
            args.Add(ignoreFile);
        }
        if (supervision?.SpoolDirectory is { } spoolDirectory)
        {
            args.Add("--spool-dir");
            args.Add(spoolDirectory);
        }
        if (supervision?.ProgressFile is { } progressFile)
        {
            args.Add("--progress-file");
            args.Add(progressFile);
        }
        if (supervision?.ParentPid is { } parentPid)
        {
            args.Add("--parent-pid");
            args.Add(parentPid.ToString(CultureInfo.InvariantCulture));
        }
        if (force)
            args.Add("--force");
        return args;
    }

    /// <summary>The <c>--progress-file</c> value from an already-built argv, if present.</summary>
    internal static string? ProgressFileFromArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "--progress-file")
                return args[i + 1];
        }
        return null;
    }

    /// <summary>
    /// Build the argv for <c>info</c>: <c>info --db &lt;absDb&gt; --strict-schema --json</c>. No <c>--root</c>
    /// (info opens read-only, takes no flock — safe under a live writer).
    /// </summary>
    public static IReadOnlyList<string> BuildInfoArgs(string absDb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absDb);
        return new[] { "info", "--db", absDb, "--strict-schema", "--json" };
    }

    /// <summary>
    /// Build the argv for <c>languages</c>: <c>languages --json</c>. A capability snapshot — no DB, no root,
    /// no flock; safe to run anywhere. Consumed by the watcher's supported-extension gate.
    /// </summary>
    public static IReadOnlyList<string> BuildLanguagesArgs() => new[] { "languages", "--json" };

    /// <summary>
    /// Pure parse of the <c>languages --json</c> capability snapshot into the set of supported file extensions
    /// plus exact filenames for basename-selected languages, normalized under an
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> comparer. Extensions come from
    /// <c>languages.languages[].extensions[]</c>; exact filenames are added only when their language is reported.
    /// Exact filenames use a <c>file:</c> prefix so they cannot be treated as extensions. This keeps the catalog
    /// owned by Julie while representing languages whose source detector uses a basename.
    /// Returns an EMPTY set when the shape is missing; throws only on syntactically invalid JSON.
    /// </summary>
    /// <exception cref="JsonException">The text is not valid JSON.</exception>
    public static IReadOnlySet<string> ParseSupportedExtensions(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("languages", out var wrapper)
            && wrapper.ValueKind == JsonValueKind.Object
            && wrapper.TryGetProperty("languages", out var languages)
            && languages.ValueKind == JsonValueKind.Array)
        {
            foreach (var language in languages.EnumerateArray())
            {
                if (language.ValueKind != JsonValueKind.Object)
                    continue;

                if (language.TryGetProperty("language", out var languageName)
                    && languageName.ValueKind == JsonValueKind.String)
                    AddSpecialSourceFileNames(languageName.GetString(), set);
                if (!language.TryGetProperty("extensions", out var extensions)
                    || extensions.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var extension in extensions.EnumerateArray())
                {
                    if (extension.ValueKind == JsonValueKind.String
                        && extension.GetString() is { Length: > 0 } value)
                        set.Add(value.TrimStart('.').ToLowerInvariant());
                }
            }
        }
        return set;
    }

    private static void AddSpecialSourceFileNames(string? language, ISet<string> sourceNames)
    {
        string[] fileNames = language switch
        {
            "qmldir" => ["qmldir"],
            "gomod" => ["go.mod"],
            "gosum" => ["go.sum"],
            "ruby" => [
                "Gemfile", "Rakefile", "Guardfile", "Capfile", "Vagrantfile", "Brewfile", "Podfile",
                "Fastfile", "Appfile", "Dangerfile", "Berksfile", "Thorfile",
            ],
            "toml" => ["Pipfile"],
            "r" => ["NAMESPACE"],
            "bash" => [
                ".bashrc", ".bash_profile", ".bash_login", ".bash_logout", ".bash_aliases", ".profile", ".envrc",
            ],
            _ => [],
        };
        foreach (string fileName in fileNames)
            sourceNames.Add(ExactFileNamePrefix + fileName);
    }

    /// <summary>
    /// Build the argv for a single-file <c>update</c>:
    /// <c>update --root &lt;absRoot&gt; --db &lt;absDb&gt; --file &lt;absFile&gt; --strict-schema --json
    /// [--ignore-file &lt;path&gt;]…</c>. All three paths must be CANONICAL (absolute + symlink-resolved — see
    /// <see cref="PathCanonicalizer"/>) so julie-extract's inside-root check passes (verified-fact 4). The
    /// builder is a pure seam: it does NOT re-normalize, so the caller's canonical paths reach julie verbatim.
    /// <paramref name="ignoreFiles"/> carries the same decisive exclusions the scan applied, so julie's
    /// "an update can never insert rows for a file a fresh scan would not produce" contract holds on the
    /// incremental path too.
    /// </summary>
    /// <exception cref="ArgumentException">An <paramref name="ignoreFiles"/> entry is null or blank.</exception>
    public static IReadOnlyList<string> BuildUpdateArgs(
        string absDb, string absRoot, string absFile, IReadOnlyList<string>? ignoreFiles = null)
    {
        var args = new List<string>(BuildFileOpArgs("update", absDb, absRoot, absFile));
        foreach (string ignoreFile in ignoreFiles ?? Array.Empty<string>())
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ignoreFile, nameof(ignoreFiles));
            args.Add("--ignore-file");
            args.Add(ignoreFile);
        }
        return args;
    }

    /// <summary>
    /// Build the argv for a single-file <c>delete</c>:
    /// <c>delete --root &lt;absRoot&gt; --db &lt;absDb&gt; --file &lt;absFile&gt; --strict-schema --json</c>. Same
    /// canonical-path contract as <see cref="BuildUpdateArgs"/> — this is the exact call the path gotcha
    /// (verified-fact 4) governs: a non-canonical <c>--file</c> under a symlinked root is rejected.
    /// </summary>
    // No --ignore-file: the delete subcommand does not accept the flag (clap rejects it, exit 2), and a
    // deletion removes rows for a path rather than selecting one, so ignore policy has nothing to decide.
    public static IReadOnlyList<string> BuildDeleteArgs(string absDb, string absRoot, string absFile) =>
        BuildFileOpArgs("delete", absDb, absRoot, absFile);

    // Shared shape for the two single-file ops (the only difference is the subcommand token).
    private static IReadOnlyList<string> BuildFileOpArgs(
        string subcommand, string absDb, string absRoot, string absFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absDb);
        ArgumentException.ThrowIfNullOrWhiteSpace(absRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(absFile);
        return new[] { subcommand, "--root", absRoot, "--db", absDb, "--file", absFile, "--strict-schema", "--json" };
    }

    /// <summary>
    /// Build the argv for a <c>rebind</c>:
    /// <c>rebind --root &lt;absRoot&gt; --db &lt;absDb&gt; --strict-schema --json</c> (julie-extract 2.27.0).
    /// The verb rewrites recorded root and identity metadata only — it extracts nothing, so there is no
    /// <c>--file</c>, no <c>--force</c>, and no <c>--ignore-file</c> to carry. Paths must already be absolute
    /// (the caller's responsibility, as for every other builder); julie canonicalizes them at its own boundary
    /// and records the canonicalized <c>--root</c>.
    /// </summary>
    public static IReadOnlyList<string> BuildRebindArgs(string absDb, string absRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absDb);
        ArgumentException.ThrowIfNullOrWhiteSpace(absRoot);
        return new[] { "rebind", "--root", absRoot, "--db", absDb, "--strict-schema", "--json" };
    }

    /// <summary>Parse a julie-extract report from stdout JSON.</summary>
    /// <exception cref="JsonException">The text is not a valid <see cref="ExtractReport"/>.</exception>
    public static ExtractReport ParseReport(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize(json, JulieExtractJsonContext.Default.ExtractReport)
            ?? throw new JsonException("julie-extract report deserialized to null.");
    }

    /// <summary>
    /// Pure parse of the additive top-level <c>rebind</c> section julie-extract publishes on a COMPLETING
    /// rebind report — both <c>ok</c> (<c>changed: true</c>) and the same-root no-op <c>no_change</c>
    /// (<c>changed: false</c>). A REFUSED rebind carries its refusal in <c>errors</c> and no section at all, so
    /// a missing section is a hard parse failure rather than a null result: <see cref="Interpret"/>'s exit-code
    /// routing is what surfaces a refusal, and reaching here without a section means the report contradicts the
    /// contract. Read through <see cref="JsonDocument"/> rather than the source-generated
    /// <see cref="ExtractReport"/> model because the section is rebind-only, so the shared report model stays
    /// the shape every verb emits.
    /// </summary>
    /// <exception cref="JsonException">The text is not valid JSON, carries no <c>rebind</c> section, or the
    /// section is missing one of the five contract fields.</exception>
    public static RebindReport ParseRebindReport(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("rebind", out var rebind)
            || rebind.ValueKind != JsonValueKind.Object)
            throw new JsonException("julie-extract rebind report carries no `rebind` section.");

        return new RebindReport(
            RequiredRebindString(rebind, "previous_root"),
            RequiredRebindString(rebind, "new_root"),
            RequiredRebindString(rebind, "previous_artifact_id"),
            RequiredRebindString(rebind, "new_artifact_id"),
            RequiredRebindFlag(rebind, "changed"));
    }

    private static string RequiredRebindString(JsonElement section, string name) =>
        section.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new JsonException($"julie-extract rebind section is missing the string field `{name}`.");

    private static bool RequiredRebindFlag(JsonElement section, string name) =>
        section.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new JsonException($"julie-extract rebind section is missing the boolean field `{name}`.");

    /// <summary>
    /// Map a completed process result (exit code + captured stdout/stderr) to a typed outcome. v1's four-code
    /// contract: 0 → parsed report; 1 → a returned partial report (consistent artifact) OR
    /// <see cref="JulieExtractFailedException"/> (status=="failed"/unparseable); 2 →
    /// <see cref="JulieExtractUsageException"/> (stderr-only); 3 → <see cref="IncompatibleExtractException"/>
    /// (schema/contract/root incompatible); else → base <see cref="JulieExtractException"/>.
    /// </summary>
    public static ExtractReport Interpret(int exitCode, string stdout, string stderr)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        switch (exitCode)
        {
            case 0:
                return ParseReport(stdout);

            case 1:
                // stdout STILL holds a report. Two sub-cases (reconciliation #10):
                //  - status=="partial": some files failed to parse but the artifact is CONSISTENT
                //    (.with_artifact + rows_written + revision; commands.rs:217-251). RETURN it so bootstrap
                //    loads the usable rows; the caller logs counts.files_failed + errors[] as a WARNING.
                //    Aborting the whole index build because one file failed is wrong (README "Reports And Exit Status").
                //  - status=="failed" (or unparseable): a real failure → throw with the structured diagnostics.
                //    Path errors (file_outside_root/invalid_path/file_not_found) are status=="failed" here, NOT exit 3.
                ExtractReport? report1 = null;
                IReadOnlyList<ReportDiagnostic> errors;
                try { report1 = ParseReport(stdout); errors = report1.Errors; }
                catch (JsonException) { errors = Array.Empty<ReportDiagnostic>(); }

                if (report1 is { Status: "partial" })
                    return report1; // consistent artifact; caller WARN-logs files_failed + errors[]

                string codes = errors.Count == 0
                    ? "(no structured errors)"
                    : string.Join(", ", errors.Select(e => e.Code));
                throw new JulieExtractFailedException(
                    $"julie-extract failed (exit 1): {codes}.", errors, stderr);

            case 2:
                // Usage/argv error: NO JSON on stdout, clap usage text on stderr. Do not parse stdout.
                throw new JulieExtractUsageException(stderr);

            case 3:
                // Incompatible schema/contract/root (schema_incompatible / schema_migration_required /
                // contract_incompatible / root_mismatch), plus rebind's two artifact-identity refusals
                // (fingerprint_mismatch / no_committed_revision — both fixed by a fresh scan, which is what the
                // message already tells the operator). stdout holds a failed report; surface its code as the
                // SAME typed signal the read-path gate throws. Defensive: an unparseable stdout still throws
                // incompatible (carrying stderr), never a silent pass.
                string code;
                try
                {
                    var report = ParseReport(stdout);
                    code = report.Errors.Count > 0 ? report.Errors[0].Code : "(no structured errors)";
                }
                catch (JsonException)
                {
                    code = string.IsNullOrWhiteSpace(stderr) ? "(unparseable report)" : stderr;
                }
                // The exit code rides along so the scan-failure journal records 3 for a rebind refusal
                // (fingerprint_mismatch / no_committed_revision) instead of a null forensics hole; the read-path
                // gates that throw this same type without a subprocess keep leaving it null.
                throw new IncompatibleExtractException(
                    $"julie-extract reported an incompatible artifact (exit 3): {code}. " +
                    "Re-run restore + `julie-extract scan` with the pinned julie-extract " +
                    $"(v{MillerExtractContract.PinnedJulieExtractVersion}).",
                    exitCode: 3,
                    reasonCode: code);

            default:
                // The exit code rides along because 137 (SIGKILL) is the OOM killer's signature, and the
                // scan-failure policy clamps the next attempt's --jobs when it sees one.
                throw new JulieExtractException(
                    $"julie-extract exited with unexpected code {exitCode}.", stderr, exitCode);
        }
    }

    // ---------- live invocation (Scale path / M3) ----------

    /// <summary>
    /// Run <c>julie-extract scan</c>. Ensures the DB's parent directory exists (julie-extract does not mkdir),
    /// resolves both paths to absolute, invokes the binary, and interprets the result. The first call on a fresh
    /// DB MUST be a scan (binds the root); pass <paramref name="force"/> for a full rebuild / root change.
    ///
    /// <para>A force scan never merges in-place into an existing DB: it extracts into the sibling
    /// <see cref="FullRebuildPromotion.RebuildDbPathFor"/> file and promotes the finished artifact over
    /// <paramref name="db"/> (2026-06-11 Eros field report #2 — an in-place force merge into a served 2GB
    /// artifact ran at ~7KB/s because live readers kept its WAL from checkpointing, while the same scan into a
    /// fresh DB bulk-inserts in ~90s). A failed force scan leaves the live artifact untouched. Escape hatch:
    /// <c>MILLER_FULL_REBUILD_INPLACE=1</c> restores the historical in-place force merge.</para>
    ///
    /// <para>Extraction parallelism is always capped. An explicit <paramref name="jobs"/> BEATS
    /// <see cref="ExtractJobsPolicy.EnvVar"/>: it carries a caller's safety response — a retry after an OOM
    /// kill passes <c>1</c> — and a stale operator override must not be able to undo that.</para>
    ///
    /// <para>Every scan carries Miller's generated invariant ignore file last, which makes its exclusions
    /// decisive over in-tree policy (<see cref="ScanIgnorePolicy"/>). Nothing user-authored is ever passed that
    /// way. A linked worktree still receives an in-tree inherited copy for warning-only malformed-policy
    /// compatibility; otherwise the generated baseline/vendor policy is materialized under Miller home and
    /// passed before the invariant. The same descriptor governs this scan, later single-file updates, and the
    /// watcher.</para>
    /// </summary>
    public ExtractReport Scan(
        string root, string db, bool force = false, int? jobs = null,
        ExtractIndexLevel level = ExtractIndexLevel.Full)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(db);
        string absDb = Path.GetFullPath(db);
        string absRoot = Path.GetFullPath(root);
        int resolvedJobs = jobs ?? ExtractJobsPolicy.FromEnvironment();

        string? dbDir = Path.GetDirectoryName(absDb);
        if (!string.IsNullOrEmpty(dbDir))
            Directory.CreateDirectory(dbDir); // no mkdir in julie-extract's path; the .db itself may be absent (fresh)

        // Consumer-side index hygiene, BEFORE the scan so julie-extract's own in-tree ignore handling applies it
        // on this very scan. Scan is the one chokepoint every indexing path funnels through (server bootstrap,
        // leader startup/refresh, MCP `workspace open` prime, CLI `workspace open` via the cross-workspace
        // refresh), so CLI and server both get it. User and inherited policies stay in-tree; only Miller's
        // generated policy is eligible for the external ignore-file list.
        EffectiveIgnorePolicy? policy = JulieIgnoreSeeder.PreparePolicy(
            absRoot, WorkspaceId.FromCanonicalRoot(absRoot));
        IReadOnlyList<string> ignoreFiles = ScanIgnorePolicy.PrepareForScan(absRoot, policy);
        ExtractSupervision supervision = ExtractSupervisionPolicy.For(absDb);

        if (!force || ForceScanInPlace())
        {
            try
            {
                return Run(BuildScanArgs(absDb, absRoot, force, resolvedJobs, ignoreFiles, supervision, level));
            }
            catch (IncompatibleExtractException ex)
                when (force && ex.ReasonCode == IncompatibleExtractException.SchemaMigrationRequired)
            {
                throw ExplainInPlaceRefusal(ex);
            }
        }

        // Full rebuild: extract into a fresh sibling DB (bulk-insert fast, invisible to readers), then promote.
        // Callers hold Miller's single-writer lock, so the deterministic rebuild path cannot be contended; a
        // returned PARTIAL report still promotes (a consistent artifact — same semantics as in-place).
        FullRebuildPromotion.PrepareRebuildTarget(absDb);
        ExtractReport report;
        try
        {
            report = Run(BuildScanArgs(
                FullRebuildPromotion.RebuildDbPathFor(absDb), absRoot, force, resolvedJobs, ignoreFiles,
                supervision, level));
        }
        catch
        {
            // Reclaim the (possibly multi-GB) partial rebuild now rather than at the next force scan. Best
            // effort only — never mask the scan failure.
            try { FullRebuildPromotion.PrepareRebuildTarget(absDb); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* leftover trio */ }
            throw;
        }

        FullRebuildPromotion.Promote(absDb);
        return report;
    }

    // The in-place escape hatch for the build-to-temp force scan (same pattern as
    // MILLER_ALLOW_EXTRACTOR_DOWNGRADE): set MILLER_FULL_REBUILD_INPLACE=1 to restore the historical
    // merge-into-the-live-DB behavior, e.g. when the .miller directory cannot hold two artifacts at once.
    private static bool ForceScanInPlace() =>
        Environment.GetEnvironmentVariable("MILLER_FULL_REBUILD_INPLACE") == "1";

    internal static IncompatibleExtractException ExplainInPlaceRefusal(IncompatibleExtractException refusal) => new(
        refusal.Message + " MILLER_FULL_REBUILD_INPLACE=1 makes a full rebuild write into the old index, which " +
        "julie-extract refuses after a schema change. Unset it, then run `workspace full`.",
        refusal.ExitCode,
        refusal.ReasonCode);

    /// <summary>Run <c>julie-extract info</c> (read-only, no flock) and return the parsed report.</summary>
    public ExtractReport Info(string db)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(db);
        return Run(BuildInfoArgs(Path.GetFullPath(db)));
    }

    /// <summary>
    /// Best-effort probe of the bundled binary's reported version (<c>--version</c>), parsed to <c>X.Y.Z</c> or
    /// null if the probe fails for ANY reason (a wrong-arch/non-executable binary, a hang, an unrecognized format).
    /// DIAGNOSTIC ONLY: the schema/contract gates remain the compatibility authority — callers use this to EXPLAIN a
    /// mismatch (a stale bundled binary vs a stale DB), never to gate it, so it must never throw. Bounded + killed
    /// like <see cref="Run"/> so a wedged binary cannot hang startup; <c>--version</c> output is a single short line
    /// well under the pipe buffer, so the wait-then-read cannot deadlock.
    /// </summary>
    public string? QueryVersion()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _binaryPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");

            using var process = Process.Start(psi);
            if (process is null)
                return null;

            if (!process.WaitForExit(5_000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* already exited between the wait and the kill */ }
                return null;
            }

            return JulieExtractVersionProbe.ParseVersion(process.StandardOutput.ReadToEnd());
        }
        catch (Exception ex) when (
            ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException
               or PlatformNotSupportedException or ObjectDisposedException or NotSupportedException)
        {
            // A failed exec / unreadable stream / unsupported platform: the binary cannot self-report. Diagnostic
            // only — degrade to "unknown" (null) rather than disturb startup; the schema/contract gates still fire.
            return null;
        }
    }

    /// <summary>
    /// Best-effort probe of the bundled binary's supported extension set (<c>languages --json</c>, parsed via
    /// <see cref="ParseSupportedExtensions"/>). DIAGNOSTIC/HYGIENE ONLY — consumed by the watcher's
    /// supported-extension gate, which must FAIL SOFT: any failure (a wrong-arch binary, a hang, an
    /// unrecognized JSON shape, an empty catalog) returns null so the caller gates NOTHING, exactly the
    /// pre-gate behavior. Never throws. Bounded + killed like <see cref="Run"/>; the snapshot is ~50KB so the
    /// pipes are drained asynchronously to avoid the pipe-buffer deadlock.
    /// </summary>
    public IReadOnlySet<string>? QuerySupportedExtensions()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _binaryPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in BuildLanguagesArgs())
                psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            var stdout = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { };

            if (!process.Start())
                return null;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* already exited between the wait and the kill */ }
                return null;
            }
            process.WaitForExit(); // drain the async readers (same final-buffer contract as Run)

            if (process.ExitCode != 0)
                return null;

            IReadOnlySet<string> extensions = ParseSupportedExtensions(stdout.ToString());
            // An empty catalog would make the gate drop EVERYTHING — treat it as "no usable set" instead.
            return extensions.Count == 0 ? null : extensions;
        }
        catch (Exception ex) when (
            ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException
               or PlatformNotSupportedException or ObjectDisposedException or NotSupportedException
               or JsonException)
        {
            // A failed exec / unreadable stream / malformed snapshot: gate nothing rather than disturb the
            // watcher — over-feeding julie remains harmless to the index (verified-fact 2).
            return null;
        }
    }

    /// <summary>
    /// Run <c>julie-extract update --file</c> on a single CHANGED file. julie-extract blake3-checks the content
    /// and no-ops (<c>status=no_change</c>, no revision bump) if it is identical, so this is safe to call on any event.
    /// ALL THREE paths (<paramref name="canonicalDb"/>, <paramref name="canonicalRoot"/>,
    /// <paramref name="canonicalFile"/>) MUST already be canonical (absolute + symlink-resolved via
    /// <see cref="PathCanonicalizer"/>) — this method does NOT re-canonicalize (and deliberately does not even
    /// lexically <see cref="Path.GetFullPath(string)"/> the db, which would not resolve symlinks anyway), to
    /// preserve the verified-fact-4 fix: a non-canonical <c>--db</c>/<c>--root</c>/<c>--file</c> under a
    /// symlinked workspace trips julie's outside-root validation. The bootstrap canonicalizes the db ONCE and
    /// passes it here verbatim. Routes through the same <see cref="Run"/> → <see cref="Interpret"/> → version
    /// cross-check as <see cref="Scan"/>; the exit-code contract is identical. Reuses the already-materialized
    /// scan policy through the read-only resolver and carries the generated and invariant ignore files
    /// (<see cref="ScanIgnorePolicy.ForFileUpdate"/>) so an event for a path the scan excluded cannot re-insert
    /// its rows. It does not run the vendor detection walk or materialize a new generated policy.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="canonicalDb"/> is null/blank or not an absolute path.</exception>
    public ExtractReport Update(string canonicalRoot, string canonicalDb, string canonicalFile)
    {
        RequireCanonicalDb(canonicalDb);
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRoot);
        string root = Path.GetFullPath(canonicalRoot);
        EffectiveIgnorePolicy? policy = JulieIgnoreSeeder.ResolvePolicyForUpdate(
            root, WorkspaceId.FromCanonicalRoot(root));
        return Run(BuildUpdateArgs(
            canonicalDb, canonicalRoot, canonicalFile, ScanIgnorePolicy.ForFileUpdate(root, policy)));
    }

    /// <summary>
    /// Run <c>julie-extract delete --file</c> on a single REMOVED file. Idempotent: a second delete reports
    /// <c>status=not_found</c> (exit 0), not a failure. Same canonical-path contract and exit-code routing as
    /// <see cref="Update"/>. This is the exact call verified-fact-4 governs — the db, root, AND file MUST all be
    /// symlink-resolved, passed through verbatim (no <see cref="Path.GetFullPath(string)"/> re-mangling).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="canonicalDb"/> is null/blank or not an absolute path.</exception>
    public ExtractReport Delete(string canonicalRoot, string canonicalDb, string canonicalFile)
    {
        RequireCanonicalDb(canonicalDb);
        return Run(BuildDeleteArgs(canonicalDb, canonicalRoot, canonicalFile));
    }

    /// <summary>
    /// Run <c>julie-extract rebind</c>: retarget the artifact at <paramref name="dbPath"/> so it records
    /// <paramref name="newRoot"/>. Metadata only — nothing is copied, extracted, read, or deleted, and the verb
    /// is the ONE command that does not run the root gate (retargeting is what it exists for). Point it at a
    /// COPY of an artifact, never at one a leader is serving; the intended flow is copy → rebind → ordinary
    /// incremental scan of the new root, which the copy now passes because it records that root.
    ///
    /// <para>Outcomes follow the shared exit-code contract. A same-root request SUCCEEDS as a no-op
    /// (<see cref="RebindReport.Changed"/> false, nothing written), so a caller that cannot cheaply tell whether
    /// its copy needs retargeting may ask unconditionally. The two artifact-identity refusals —
    /// <c>fingerprint_mismatch</c> (built by a different extractor) and <c>no_committed_revision</c> (a
    /// metadata-only shell) — exit 3 and surface as <see cref="IncompatibleExtractException"/> naming the code;
    /// both are fixed by a fresh scan, never by a retry. <c>artifact_changed</c> (something mutated the artifact
    /// between validation and the write) exits 1 as a recoverable
    /// <see cref="JulieExtractFailedException"/> carrying the diagnostic: the transaction rolled back, so the
    /// caller's artifact is byte-identical to what it was and the rebind simply did not happen.</para>
    ///
    /// <para>Cancelling kills the child. The retarget's six metadata writes land in ONE SQLite transaction, so
    /// an interrupted rebind leaves the artifact either fully retargeted or metadata-identical — never
    /// half-renamed with a stale identity — and the caller may simply ask again.</para>
    /// </summary>
    /// <exception cref="IncompatibleExtractException">The artifact cannot be retargeted (exit 3).</exception>
    /// <exception cref="JulieExtractFailedException">The retarget was refused or failed to write (exit 1).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    public RebindReport Rebind(string dbPath, string newRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newRoot);
        Run(BuildRebindArgs(Path.GetFullPath(dbPath), Path.GetFullPath(newRoot)), out string stdout, ct);
        return ParseRebindReport(stdout);
    }

    // The single-file ops (verified-fact 4) take an ALREADY-canonical db. We guard that it is at least an
    // absolute path here — a relative db would be resolved against the ambient CWD by julie, defeating the
    // canonicalization the bootstrap performed. (BuildUpdateArgs/BuildDeleteArgs reject null/blank.)
    private static void RequireCanonicalDb(string canonicalDb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalDb);
        if (!Path.IsPathRooted(canonicalDb))
            throw new ArgumentException(
                $"The extract db path '{canonicalDb}' must be an absolute, canonical path (the bootstrap " +
                "canonicalizes it once under the symlink-resolved root — verified-fact 4).", nameof(canonicalDb));
    }

    private ExtractReport Run(IReadOnlyList<string> args) => Run(args, out _);

    // The raw stdout overload exists for the verbs whose report carries a section outside the shared
    // ExtractReport model (rebind's additive `rebind` object); every other caller discards it.
    private ExtractReport Run(IReadOnlyList<string> args, out string standardOutput, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = _binaryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        long outputActivity = 0; // folded into the progress stamp; Interlocked because handlers run on pool threads
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) { stdout.AppendLine(e.Data); Interlocked.Increment(ref outputActivity); }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) { stderr.AppendLine(e.Data); Interlocked.Increment(ref outputActivity); }
        };

        try
        {
            if (!process.Start())
                throw new JulieExtractException(
                    $"Failed to start julie-extract at '{_binaryPath}'.", standardError: string.Empty);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // UseShellExecute=false: a failed exec (wrong-arch binary → "Exec format error",
            // non-executable, permission denied) throws Win32Exception rather than returning false.
            // Wrap it in the typed contract so a botched restore surfaces as a JulieExtractException.
            throw new JulieExtractException(
                $"Failed to exec julie-extract at '{_binaryPath}' (corrupt/wrong-arch/non-executable binary? " +
                $"re-run scripts/restore-julie-extract.sh). {ex.Message}",
                standardError: string.Empty, ex);
        }

        // Windows half of orphan containment. julie-extract's --parent-pid watchdog is Unix-only (std exposes
        // no Windows parent_id), so on Windows a killed Miller would otherwise leave a whole-repo extract
        // running against a workspace nobody is waiting on. The job object kills its members when this handle
        // closes, which a killed process does for us; disposing it AFTER the child has exited is what keeps it
        // from being the thing that kills a healthy scan. NotRequired off Windows and best-effort on it — and
        // a best-effort mechanism that fails silently is one nobody learns has stopped working, so the reason
        // goes to the sink before the scan proceeds uncontained.
        WindowsKillOnCloseJobAttachment attachment = _attachContainmentJob(process);
        using WindowsKillOnCloseJob? containment = attachment.Job;
        if (attachment.FailureReason is { } containmentFailure)
            _onContainmentDegraded?.Invoke(containmentFailure);

        // Read stdout/stderr asynchronously to avoid the classic pipe-buffer deadlock on large reports.
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Bound the wait: a hung julie-extract would otherwise block a hosted-service StartAsync forever and
        // wedge the whole host graph (CLAUDE.md host-lifecycle gotcha; §10A). The bound is progress-aware: a
        // fixed total cap killed legitimately long scans under fleet load (the openclaw force-scan is ~90s
        // idle but exceeded 600s when the fleet rebuilt concurrently — 2026-06-11 Eros field report). Kill
        // only when the artifact and output stop moving for the stall window, with an absolute backstop.
        string? dbPath = DbPathFromArgs(args);
        string? progressPath = ProgressFileFromArgs(args);
        var policy = new ExtractWaitPolicy(_timeout, _hardTimeout);
        var clock = Stopwatch.StartNew();
        int pollSlice = (int)Math.Clamp((long)_timeout.TotalMilliseconds, 50, 1000);
        var verdict = ExtractWaitVerdict.Continue;
        bool exited;
        bool canceled = false;
        while (!(exited = process.WaitForExit(pollSlice)))
        {
            if (ct.IsCancellationRequested)
            {
                canceled = true;
                break;
            }
            verdict = policy.Observe(
                clock.Elapsed, ProgressStamp(dbPath, progressPath, Interlocked.Read(ref outputActivity)));
            if (verdict != ExtractWaitVerdict.Continue)
                break;
        }

        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited between the wait and the kill */ }
            process.WaitForExit(); // reap the killed child so the handle is released
            if (canceled)
                throw new OperationCanceledException(ct);
            string reason = verdict == ExtractWaitVerdict.Stalled
                ? $"timed out after {_timeout.TotalSeconds:0}s with no extraction progress and was killed " +
                  "(likely hang / wrong binary). Re-run scripts/restore-julie-extract.sh if this persists."
                : $"was still making progress but timed out at the {_hardTimeout.TotalSeconds:0}s hard cap and " +
                  "was killed. Large workspaces under heavy concurrent load can take this long; retry when the " +
                  "machine is less loaded.";
            string where = ScanProgressRecord.DescribeLastProgress(progressPath) is { } progress
                ? $" It {progress}."
                : string.Empty;
            throw new JulieExtractException(
                $"julie-extract at '{_binaryPath}' {reason}{where}",
                standardError: stderr.ToString().TrimEnd('\n', '\r'));
        }

        // The timed WaitForExit(int) overload returns as soon as the process exits but does NOT wait for the
        // async output handlers (BeginOutputReadLine/BeginErrorReadLine) to flush their final buffers — so the
        // StringBuilders can still be empty/partial here. The parameterless WaitForExit() blocks until the
        // redirected streams are fully drained (documented .NET requirement when mixing the timed overload with
        // async reads). Without it, ParseReport sees an empty stdout and throws "no JSON tokens" even though the
        // child wrote a complete report. The process has already exited, so this returns promptly.
        process.WaitForExit();

        standardOutput = stdout.ToString().TrimEnd('\n', '\r');
        ExtractReport report = Interpret(
            process.ExitCode, standardOutput, stderr.ToString().TrimEnd('\n', '\r'));

        // Post-extract cross-check: julie-extract only self-rejects a *newer* DB, so an older/drifted schema or
        // contract that it tolerated is Miller's gate to enforce (D5). Surface a typed mismatch at the
        // extract boundary with the same wording the read-path gate uses.
        ExtractVersionMismatch.VerifyReport(report);
        return report;
    }

    /// <summary>The `--db` value from an already-built argv, if present (all write verbs carry one).</summary>
    internal static string? DbPathFromArgs(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "--db")
                return args[i + 1];
        }
        return null;
    }

    /// <summary>
    /// The progress stamp the wait policy watches: bytes of the artifact db + WAL/SHM sidecars, bytes of the
    /// <c>--progress-file</c> heartbeat, and the count of output lines received. ANY change counts as progress
    /// — including a WAL shrink on checkpoint, and including the heartbeat file shrinking because a new scan
    /// truncated it, which the progress-file contract requires be read as progress rather than as a stall.
    ///
    /// <para>The heartbeat is what makes the pre-artifact phase visible at all. Extraction spools for minutes
    /// on a large repo without touching the artifact, so before it the sum could sit still for the whole stall
    /// window on a perfectly healthy scan. It is SUMMED with the older signals rather than replacing them, so a
    /// progress file that cannot be written degrades this to exactly the pre-2.22.0 stamp instead of to
    /// nothing.</para>
    /// </summary>
    internal static long ProgressStamp(string? dbPath, string? progressPath, long outputActivity)
    {
        long stamp = outputActivity;
        if (dbPath is not null)
        {
            foreach (string suffix in new[] { "", "-wal", "-shm" })
                stamp += LengthOrZero(dbPath + suffix);
        }
        if (progressPath is not null)
            stamp += LengthOrZero(progressPath);
        return stamp;
    }

    private static long LengthOrZero(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unreadable: contribute nothing — output activity and the other files still count.
            return 0;
        }
    }
}

/// <summary>
/// The additive top-level <c>rebind</c> section of a completing <c>julie-extract rebind</c> report
/// (julie-extract 2.27.0). <see cref="Changed"/> is the outcome that matters: <c>true</c> for a real retarget,
/// <c>false</c> for the same-root no-op that wrote nothing — where <see cref="NewRoot"/> equals
/// <see cref="PreviousRoot"/> and <see cref="NewArtifactId"/> equals <see cref="PreviousArtifactId"/>. A real
/// retarget mints a fresh random <c>artifact-&lt;32 hex&gt;</c> identity, so a consumer keying cache
/// invalidation on the artifact id sees the change.
/// </summary>
public sealed record RebindReport(
    string PreviousRoot,
    string NewRoot,
    string PreviousArtifactId,
    string NewArtifactId,
    bool Changed);
