using Microsoft.Data.Sqlite;
using Miller.Indexing;
using Miller.Indexing.Reads;

namespace Miller.Server.Tools;

public enum ToolDiagnosticClass
{
    ExpectedEmpty,
    Ambiguity,
    Refusal,
    Unsupported,
    Corruption,
    Unavailable,
    InternalFailure,
}

public enum ToolDiagnosticOutcome
{
    Empty,
    Error,
}

/// <summary>
/// One copyable "call this next" line attached to a tool result.
///
/// <para><paramref name="CompactOnly"/> marks a cross-tool handoff that rides the ADR-0001 nudge channel:
/// rendered in compact output, withheld from JSON so machine consumers keep byte-identical
/// <c>diagnostic.next_actions</c>. Handoffs are advice for a reading agent, not facts about the result, so a
/// JSON consumer must never have to filter them out.</para>
/// </summary>
public sealed record ToolDiagnosticAction(string Call, string Reason, bool CompactOnly = false);

public sealed record ToolDiagnostic(
    string Code,
    ToolDiagnosticClass Class,
    string Message,
    IReadOnlyList<ToolDiagnosticAction> NextActions)
{
    public ToolDiagnosticOutcome Outcome => Class switch
    {
        ToolDiagnosticClass.ExpectedEmpty or
        ToolDiagnosticClass.Ambiguity or
        ToolDiagnosticClass.Refusal or
        ToolDiagnosticClass.Unsupported => ToolDiagnosticOutcome.Empty,
        _ => ToolDiagnosticOutcome.Error,
    };

    public static ToolDiagnostic ExpectedEmpty(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.ExpectedEmpty, message, nextActions);

    public static ToolDiagnostic Ambiguity(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.Ambiguity, message, nextActions);

    public static ToolDiagnostic Refusal(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.Refusal, message, nextActions);

    public static ToolDiagnostic Unsupported(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.Unsupported, message, nextActions);

    public static ToolDiagnostic Corruption(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.Corruption, message, nextActions);

    public static ToolDiagnostic Unavailable(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.Unavailable, message, nextActions);

    public static ToolDiagnostic InternalFailure(
        string code,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions = null) =>
        Create(code, ToolDiagnosticClass.InternalFailure, message, nextActions);

    public static ToolDiagnostic FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is ToolDiagnosticException typed)
            return typed.Diagnostic;

        return exception switch
        {
            SidecarUnavailableException sidecar =>
                Unavailable(
                    $"sidecar_{sidecar.ArtifactKind.ToString().ToLowerInvariant()}_{FormatSidecarReason(sidecar.Reason)}",
                    sidecar.Message,
                    [new ToolDiagnosticAction(
                        sidecar.WorkspaceId is not null
                            ? $"workspace(operation=\"refresh\", workspace_id=\"{sidecar.WorkspaceId}\")"
                            : "workspace(operation=\"refresh\")",
                        $"refresh and converge the {sidecar.ArtifactKind.ToString().ToLowerInvariant()} sidecar")]),
            FamilyStoreReadException { IsReaderAdmissionBusy: true } =>
                Unavailable(
                    "reader_admission_busy",
                    "Store reader admission is temporarily busy. Retry the same call after the active store operation completes.",
                    [new ToolDiagnosticAction("retry the same call", "wait for store reader admission")]),
            IncompatibleExtractException incompatible =>
                Corruption(
                    "schema_incompatible",
                    exception.Message,
                    [incompatible.ArtifactIsNewer
                        ? new ToolDiagnosticAction("upgrade Miller", "a newer Miller build wrote this index")
                        : new ToolDiagnosticAction("workspace(operation=\"full\")", "rebuild the index from source")]),
            InvalidDataException =>
                Corruption(
                    "artifact_corrupt",
                    exception.Message,
                    [new ToolDiagnosticAction("workspace(operation=\"full\")", "rebuild the derived artifact")]),
            SqliteException sqlite when sqlite.SqliteErrorCode is 11 or 26 =>
                Corruption(
                    "artifact_corrupt",
                    sqlite.Message,
                    [new ToolDiagnosticAction("workspace(operation=\"full\")", "rebuild the SQLite artifact")]),
            UnauthorizedAccessException =>
                Unavailable(
                    "permission_denied",
                    exception.Message,
                    [new ToolDiagnosticAction("workspace(operation=\"health\")", "inspect workspace permissions")]),
            FileNotFoundException =>
                Unavailable(
                    "artifact_missing",
                    exception.Message,
                    [new ToolDiagnosticAction("workspace(operation=\"refresh\")", "restore the missing artifact")]),
            IOException =>
                Unavailable(
                    "artifact_unavailable",
                    exception.Message,
                    [new ToolDiagnosticAction("workspace(operation=\"health\")", "inspect artifact availability")]),
            ArgumentException =>
                Refusal("invalid_request", exception.Message),
            KeyNotFoundException when IsWorkspaceSelectorMistake(exception.Message) =>
                Refusal("invalid_request", exception.Message),
            InvalidOperationException when IsMarkerListMistake(exception.Message) =>
                Refusal("invalid_request", exception.Message),
            InvalidOperationException when IsIndexGenerationMovement(exception.Message) =>
                Unavailable(
                    "index_reloading",
                    "The index was replaced while loading. Retry the call; the next attempt loads the new index.",
                    [new ToolDiagnosticAction("retry the same call", "the next attempt loads the new index")]),
            NotSupportedException =>
                Unsupported("unsupported", exception.Message),
            _ => InternalFailure("internal_failure", exception.Message),
        };
    }

    /// <summary>
    /// Recognizes the selector rejections thrown by <c>WorkspaceRegistrySelector.Resolve</c>. The rule is keyed to
    /// those messages rather than to the exception type because a bare <see cref="KeyNotFoundException"/> is a
    /// genuine internal fault and must keep classifying as one; <c>TelemetryScope.ClassifyError</c> keys off the
    /// same prefix.
    /// </summary>
    private static bool IsWorkspaceSelectorMistake(string message) =>
        message.StartsWith("unknown workspace selector", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("ambiguous workspace selector", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Recognizes the marker-vocabulary rejection thrown by <c>MarkerSearch.ParseMarkers</c>. The rule is keyed to
    /// that message rather than to the exception type because a bare <see cref="InvalidOperationException"/> is a
    /// genuine internal fault and must keep classifying as one.
    /// </summary>
    private static bool IsMarkerListMistake(string message) =>
        message.StartsWith("markers must be", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Recognizes the generation-movement rejection thrown by the lazy store-index factories
    /// (<c>FreshnessService.LoadPinnedStoreIndex</c> and the bootstrap's store factory) after their bounded
    /// reload retries are exhausted. The rule is keyed to that message rather than to the exception type
    /// because a bare <see cref="InvalidOperationException"/> is a genuine internal fault and must keep
    /// classifying as one.
    /// </summary>
    private static bool IsIndexGenerationMovement(string message) =>
        message.StartsWith("The family-store generation changed", StringComparison.OrdinalIgnoreCase);

    private static string FormatSidecarReason(SidecarRecoveryReason reason) =>
        reason switch
        {
            SidecarRecoveryReason.Missing => "missing",
            SidecarRecoveryReason.Stale => "stale",
            SidecarRecoveryReason.GenerationMismatch => "generation_mismatch",
            SidecarRecoveryReason.Disabled => "disabled",
            SidecarRecoveryReason.LogSequenceMismatch => "log_sequence_mismatch",
            SidecarRecoveryReason.ClassificationPolicyOutdated => "classification_outdated",
            _ => reason.ToString().ToLowerInvariant(),
        };

    public string ClassName() => Class switch
    {
        ToolDiagnosticClass.ExpectedEmpty => "expected_empty",
        ToolDiagnosticClass.Ambiguity => "ambiguity",
        ToolDiagnosticClass.Refusal => "refusal",
        ToolDiagnosticClass.Unsupported => "unsupported",
        ToolDiagnosticClass.Corruption => "corruption",
        ToolDiagnosticClass.Unavailable => "unavailable",
        ToolDiagnosticClass.InternalFailure => "internal_failure",
        _ => throw new InvalidOperationException($"Unknown diagnostic class '{Class}'."),
    };

    public string OutcomeName() => Outcome switch
    {
        ToolDiagnosticOutcome.Empty => "empty",
        ToolDiagnosticOutcome.Error => "error",
        _ => throw new InvalidOperationException($"Unknown diagnostic outcome '{Outcome}'."),
    };

    private static ToolDiagnostic Create(
        string code,
        ToolDiagnosticClass diagnosticClass,
        string message,
        IReadOnlyList<ToolDiagnosticAction>? nextActions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new ToolDiagnostic(
            code,
            diagnosticClass,
            message,
            nextActions ?? Array.Empty<ToolDiagnosticAction>());
    }
}

public sealed class ToolDiagnosticException : Exception
{
    public ToolDiagnosticException(ToolDiagnostic diagnostic)
        : base(diagnostic?.Message)
    {
        Diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
    }

    public ToolDiagnostic Diagnostic { get; }
}
