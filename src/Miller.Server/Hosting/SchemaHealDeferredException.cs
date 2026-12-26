using Miller.Indexing;

namespace Miller.Server.Hosting;

/// <summary>
/// The served artifact needs a schema rebuild, and the bootstrap skipped it because another process held the
/// writer lock or the machine-wide scan admission. That is contention, so <see cref="IndexBootstrapService"/>
/// retries instead of leaving the workspace unbound until a restart.
/// </summary>
public sealed class SchemaHealDeferredException(string message, IncompatibleExtractException innerException)
    : InvalidOperationException(message, innerException);
