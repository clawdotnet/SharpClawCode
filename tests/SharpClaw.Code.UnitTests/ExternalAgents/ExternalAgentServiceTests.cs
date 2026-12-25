using FluentAssertions;
using SharpClaw.Code.ExternalAgents.Abstractions;
using SharpClaw.Code.ExternalAgents.Services;
using SharpClaw.Code.Infrastructure.Services;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Events;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Sessions.Concurrency;
using SharpClaw.Code.Sessions.Storage;
using SharpClaw.Code.Telemetry;
using SharpClaw.Code.Telemetry.Abstractions;
using SharpClaw.Code.UnitTests.Support;

namespace SharpClaw.Code.UnitTests.ExternalAgents;

/// <summary>Verifies how external agent runs record their result on the session.</summary>
public sealed class ExternalAgentServiceTests
{
    [Fact]
    public async Task Run_keeps_session_changes_made_while_the_agent_was_running()
    {
        var workspace = Directory.CreateTempSubdirectory("sharpclaw-external-agent-").FullName;
        try
        {
            var files = new LocalFileSystem();
            var paths = new PathService();
            var resolver = TestRuntimeStorageResolver.Create(workspace, paths);
            var store = new ConcurrencySafeSessionStore(new FileSessionStore(files, resolver), files, resolver);
            var now = DateTimeOffset.UtcNow;
            var session = new ConversationSession("session-1", "Session", SessionLifecycleState.Active, PermissionMode.WorkspaceWrite,
                OutputFormat.Text, workspace, workspace, now, now, null, null, new Dictionary<string, string> { ["turn"] = "1" });
            await store.SaveAsync(workspace, session, CancellationToken.None);
            var agent = new FakeAgent(() => store.SaveAsync(workspace, session with
            {
                LastCheckpointId = "checkpoint-2",
                Metadata = new Dictionary<string, string> { ["turn"] = "2" },
            }, CancellationToken.None));
            // Read-only runs never ask the permission engine.
            var service = new ExternalAgentService(agent, agent, null!, store, new NullPublisher(), paths, new SystemClock(),
                new SessionUpdateCoordinator(files, resolver));

            var result = await service.RunAsync(
                new ExternalAgentRunRequest("fake", workspace, "go", ExternalAgentMode.ReadOnly, session.Id), CancellationToken.None);

            result.FailureKind.Should().Be(ExternalAgentFailureKind.None);
            var saved = await store.GetByIdAsync(workspace, session.Id, CancellationToken.None);
            saved!.LastCheckpointId.Should().Be("checkpoint-2");
            saved.Metadata!["turn"].Should().Be("2");
            saved.Metadata[SharpClawWorkflowMetadataKeys.LastExternalAgentId].Should().Be("fake");
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    private sealed class FakeAgent(Func<Task> whileRunning) : IExternalAgentAdapter, IExternalAgentRegistry, IExternalAgentConfigProvider
    {
        public ExternalAgentDescriptor Descriptor => throw new NotSupportedException();

        public IReadOnlyList<IExternalAgentAdapter> ListAdapters() => [this];

        public IExternalAgentAdapter? Resolve(string adapterId) => this;

        public Task<ExternalAgentCatalogReport> BuildReportAsync(string workspaceRoot, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ExternalAgentStatus> GetStatusAsync(string workspaceRoot, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ExternalAgentsConfig> GetConfigAsync(string workspaceRoot, CancellationToken cancellationToken)
            => Task.FromResult<ExternalAgentsConfig>(null!);

        public async Task<ExternalAgentRunResult> RunAsync(ExternalAgentRunRequest request, CancellationToken cancellationToken)
        {
            await whileRunning();
            return new ExternalAgentRunResult(request.AdapterId, 0, "done", [], null, ExternalAgentFailureKind.None, null);
        }
    }

    private sealed class NullPublisher : IRuntimeEventPublisher
    {
        public ValueTask PublishAsync(RuntimeEvent runtimeEvent, RuntimeEventPublishOptions? options = null, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public IReadOnlyList<RuntimeEvent> GetRecentEventsSnapshot() => [];
    }
}
