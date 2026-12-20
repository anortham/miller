using Microsoft.Data.Sqlite;
using Miller.Testing;
using Miller.Tests.Testing.Daemon.Engine;
using Xunit;

namespace Miller.Tests.Testing.Daemon;

public sealed class ContinuousTestCoordinatorFailureTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "miller-ct-coordinator-failure-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;

    public ContinuousTestCoordinatorFailureTests()
    {
        Directory.CreateDirectory(_directory);
        _dbPath = Path.Combine(_directory, CtSchema.DbFileName);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Fact]
    public async Task Provider_resolution_failure_terminalizes_the_started_run()
    {
        ContinuousTestWorkspace workspace = EngineTestSupport.Workspace(_directory);
        using var store = new ContinuousTestStore(_dbPath);
        store.PutTestCase(EngineTestSupport.Case("test:app", workspace.ProjectPath));
        var coordinator = new ContinuousTestCoordinator(
            new ThrowingProviderResolver(),
            store,
            runIdFactory: static () => "run:resolution-failed");

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunSelectedAsync(
                new ContinuousTestCoordinatorRunRequest(
                    workspace,
                    "2",
                    "2",
                    EngineTestSupport.Identity,
                    ["test:app"],
                    RunId: "run:resolution-failed"),
                TestContext.Current.CancellationToken));

        Assert.Equal("provider resolution failed", exception.Message);
        ContinuousTestRun run = Assert.Single(store.ListTestRuns(workspace.WorkspaceId));
        Assert.Equal("failed", run.Status);
        Assert.NotNull(run.EndedAt);
        ContinuousTestStatus status = Assert.Single(
            store.ListContinuousTestStatusesForProject(workspace.WorkspaceId, workspace.ProjectPath));
        Assert.Equal(ContinuousTestState.Stale, status.State);
        Assert.Null(status.RunningRunId);
    }

    private sealed class ThrowingProviderResolver : IContinuousTestProviderResolver
    {
        public ContinuousTestProviderResolution Resolve(ContinuousTestWorkspace workspace) =>
            throw new InvalidOperationException("provider resolution failed");
    }
}
