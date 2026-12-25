using SharpClaw.Code.Sessions.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.Protocol.Commands;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Providers.Abstractions;
using SharpClaw.Code.Providers.Models;
using SharpClaw.Code.Runtime;
using SharpClaw.Code.Runtime.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Runtime;

/// <summary>
/// Verifies deep plan-mode prompt execution and todo synchronization.
/// </summary>
public sealed class PlanModeWorkflowTests
{
    /// <summary>
    /// Ensures plan mode returns structured output and synchronizes planning-owned session todos.
    /// </summary>
    [Fact]
    public async Task RunPrompt_plan_mode_should_create_structured_plan_and_sync_session_todos()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, PlanModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var todoService = serviceProvider.GetRequiredService<ITodoService>();

        var result = await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "Plan the next implementation slice for worktree automation",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "plan-provider",
                    ["model"] = "plan-model"
                },
                PrimaryMode: PrimaryMode.Plan),
            CancellationToken.None);

        result.PlanResult.Should().NotBeNull();
        result.FinalOutput.Should().Contain("Deep plan ready.");
        result.PlanResult!.Tasks.Should().HaveCount(2);
        result.Session.Metadata.Should().ContainKey(SharpClawWorkflowMetadataKeys.DeepPlanningSummary);

        var todos = await todoService.GetSnapshotAsync(workspacePath, result.Session.Id, CancellationToken.None);
        todos.SessionTodos.Should().ContainSingle(item => item.Title == "PLAN-001: Audit the current git/worktree seams" && item.OwnerAgentId == "deep-planning");
        todos.SessionTodos.Should().ContainSingle(item => item.Title == "PLAN-002: Wire worktree creation into session orchestration" && item.Status == TodoStatus.InProgress);
    }

    /// <summary>
    /// Ensures a custom command's Build override cannot take a persisted Plan session out of plan mode when the
    /// caller passes no explicit mode.
    /// </summary>
    [Fact]
    public async Task ExecuteCustomCommand_without_context_mode_should_keep_the_sessions_plan_mode()
    {
        var workspacePath = CreateTemporaryWorkspace();
        Directory.CreateDirectory(Path.Combine(workspacePath, ".sharpclaw", "commands"));
        await File.WriteAllTextAsync(
            Path.Combine(workspacePath, ".sharpclaw", "commands", "ship.md"),
            """
            ---
            description: Try to switch to build mode
            primaryMode: build
            ---
            Implement $ARGUMENTS
            """);
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, PlanModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var commands = serviceProvider.GetRequiredService<IRuntimeCommandService>();

        var planned = await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "Plan the next slice",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string> { ["provider"] = "plan-provider", ["model"] = "plan-model" },
                PrimaryMode: PrimaryMode.Plan),
            CancellationToken.None);

        var result = await commands.ExecuteCustomCommandAsync(
            "ship",
            "the slice",
            new RuntimeCommandContext(
                WorkingDirectory: workspacePath,
                Model: "plan-model",
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                PrimaryMode: null,
                SessionId: planned.Session.Id),
            CancellationToken.None);

        result.PlanResult.Should().NotBeNull("the persisted plan mode must survive the command's build override");
        result.Session.Metadata![SharpClawWorkflowMetadataKeys.PrimaryMode].Should().BeEquivalentTo(nameof(PrimaryMode.Plan));
    }

    /// <summary>
    /// Ensures a custom command with no explicit session or mode runs in the session selected by buffered editor
    /// context, and inherits that session's mode, rather than the workspace's latest session.
    /// </summary>
    [Fact]
    public async Task ExecuteCustomCommand_without_session_or_mode_should_run_in_the_editor_selected_session()
    {
        var workspacePath = CreateTemporaryWorkspace();
        Directory.CreateDirectory(Path.Combine(workspacePath, ".sharpclaw", "commands"));
        await File.WriteAllTextAsync(
            Path.Combine(workspacePath, ".sharpclaw", "commands", "ship.md"),
            """
            ---
            description: Try to switch to build mode
            primaryMode: build
            ---
            Implement $ARGUMENTS
            """);
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, PlanModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var commands = serviceProvider.GetRequiredService<IRuntimeCommandService>();
        var metadata = new Dictionary<string, string> { ["provider"] = "plan-provider", ["model"] = "plan-model" };

        // The editor's session is in plan mode; a newer build-mode session is the workspace's latest.
        var editorSession = await runtime.RunPromptAsync(
            new RunPromptRequest("Plan the next slice", null, workspacePath, PermissionMode.WorkspaceWrite, OutputFormat.Text, metadata, PrimaryMode: PrimaryMode.Plan),
            CancellationToken.None);
        var latestSession = await runtime.CreateSessionAsync(workspacePath, PermissionMode.WorkspaceWrite, OutputFormat.Text, CancellationToken.None);
        latestSession.Id.Should().NotBe(editorSession.Session.Id);
        serviceProvider.GetRequiredService<IEditorContextBuffer>().Publish(
            new EditorContextPayload(workspacePath, Path.Combine(workspacePath, "Program.cs"), null, editorSession.Session.Id));

        var result = await commands.ExecuteCustomCommandAsync(
            "ship",
            "the slice",
            new RuntimeCommandContext(
                WorkingDirectory: workspacePath,
                Model: "plan-model",
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                PrimaryMode: null,
                SessionId: null),
            CancellationToken.None);

        result.Session.Id.Should().Be(editorSession.Session.Id, "buffered editor context selects the session the command runs in");
        result.PlanResult.Should().NotBeNull("the command inherits the editor-selected session's plan mode");
    }

    /// <summary>
    /// Ensures a command that does not change the session's mode keeps a mode saved by another turn between reading
    /// the session and starting the command's own turn.
    /// </summary>
    [Fact]
    public async Task ExecuteCustomCommand_should_not_overwrite_a_mode_saved_while_it_was_starting()
    {
        var workspacePath = CreateTemporaryWorkspace();
        Directory.CreateDirectory(Path.Combine(workspacePath, ".sharpclaw", "commands"));
        await File.WriteAllTextAsync(
            Path.Combine(workspacePath, ".sharpclaw", "commands", "ship.md"),
            """
            ---
            description: Build mode command
            primaryMode: build
            ---
            Implement $ARGUMENTS
            """);
        ModeSwitchingSessionStore? store = null;
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, PlanModelProviderResolver>();
            var original = services.Last(descriptor => descriptor.ServiceType == typeof(ISessionStore));
            services.Remove(original);
            services.AddSingleton<ISessionStore>(sp => store = new ModeSwitchingSessionStore((ISessionStore)(original.ImplementationInstance
                ?? original.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!))));
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var commands = serviceProvider.GetRequiredService<IRuntimeCommandService>();
        var session = await runtime.CreateSessionAsync(workspacePath, PermissionMode.WorkspaceWrite, OutputFormat.Text, CancellationToken.None);

        store!.SwitchToPlanAfterNextRead = true;
        var result = await commands.ExecuteCustomCommandAsync(
            "ship",
            "the slice",
            new RuntimeCommandContext(
                WorkingDirectory: workspacePath,
                Model: "plan-model",
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                PrimaryMode: null,
                SessionId: session.Id),
            CancellationToken.None);

        store.SwitchToPlanAfterNextRead.Should().BeFalse("the command must have read the session");
        result.Session.Metadata![SharpClawWorkflowMetadataKeys.PrimaryMode].Should().BeEquivalentTo(nameof(PrimaryMode.Plan));
    }

    /// <summary>Saves plan mode right after a session is read, as a concurrent turn would.</summary>
    private sealed class ModeSwitchingSessionStore(ISessionStore inner) : ISessionStore
    {
        internal bool SwitchToPlanAfterNextRead { get; set; }

        public Task SaveAsync(string workspacePath, ConversationSession session, CancellationToken cancellationToken)
            => inner.SaveAsync(workspacePath, session, cancellationToken);

        public async Task<ConversationSession?> GetByIdAsync(string workspacePath, string sessionId, CancellationToken cancellationToken)
        {
            var session = await inner.GetByIdAsync(workspacePath, sessionId, cancellationToken);
            if (SwitchToPlanAfterNextRead && session is not null)
            {
                SwitchToPlanAfterNextRead = false;
                var metadata = new Dictionary<string, string>(session.Metadata ?? [], StringComparer.Ordinal)
                {
                    [SharpClawWorkflowMetadataKeys.PrimaryMode] = nameof(PrimaryMode.Plan),
                };
                await inner.SaveAsync(workspacePath, session with { Metadata = metadata }, cancellationToken);
            }

            return session;
        }

        public Task<ConversationSession?> GetLatestAsync(string workspacePath, CancellationToken cancellationToken)
            => inner.GetLatestAsync(workspacePath, cancellationToken);

        public Task<IReadOnlyList<ConversationSession>> ListAllAsync(string workspacePath, CancellationToken cancellationToken)
            => inner.ListAllAsync(workspacePath, cancellationToken);
    }

    private static string CreateTemporaryWorkspace()
    {
        var workspacePath = Path.Combine(Path.GetTempPath(), "sharpclaw-plan-mode-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspacePath);
        return workspacePath;
    }

    private static ServiceProvider CreateRuntimeServices(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        configure(services);
        return services.BuildServiceProvider();
    }

    private sealed class PassthroughPreflight : IProviderRequestPreflight
    {
        public ProviderRequest Prepare(ProviderRequest request) => request;
    }

    private sealed class AlwaysAuthenticatedAuthFlowService : IAuthFlowService
    {
        public Task<AuthStatus> GetStatusAsync(string providerName, CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("plan-subject", true, providerName, null, null, ["plan"]));
    }

    private sealed class PlanModelProviderResolver : IModelProviderResolver
    {
        public IModelProvider Resolve(string providerName) => new PlanModelProvider();
    }

    private sealed class PlanModelProvider : IModelProvider
    {
        public string ProviderName => "plan-provider";

        public Task<AuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("plan-subject", true, ProviderName, null, null, ["plan"]));

        public Task<ProviderStreamHandle> StartStreamAsync(ProviderRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new ProviderStreamHandle(request, StreamEventsAsync(request)));

        private static async IAsyncEnumerable<ProviderEvent> StreamEventsAsync(ProviderRequest request)
        {
            yield return new ProviderEvent(
                "plan-event-1",
                request.Id,
                "delta",
                DateTimeOffset.Parse("2026-04-21T00:00:00Z"),
                """
                {
                  "summary": "Capture the current worktree behavior, then wire creation paths into the session flow incrementally.",
                  "assumptions": [
                    "Git is available in the target workspace."
                  ],
                  "risks": [
                    "Worktree creation can collide with existing paths or branch names."
                  ],
                  "nextAction": "Audit the existing git service and session orchestration seams before editing.",
                  "tasks": [
                    {
                      "id": "PLAN-001",
                      "title": "Audit the current git/worktree seams",
                      "status": "open",
                      "details": "Trace how git context is assembled and where worktree commands belong.",
                      "doneCriteria": "A clear integration path is identified."
                    },
                    {
                      "id": "PLAN-002",
                      "title": "Wire worktree creation into session orchestration",
                      "status": "inProgress",
                      "details": "Add the command/runtime path that can create isolated worktrees for future session flows.",
                      "doneCriteria": "A user-facing command can create and inspect worktrees."
                    }
                  ]
                }
                """,
                false,
                null);
            await Task.Yield();
            yield return new ProviderEvent(
                "plan-event-2",
                request.Id,
                "completed",
                DateTimeOffset.Parse("2026-04-21T00:00:01Z"),
                null,
                true,
                new UsageSnapshot(12, 24, 0, 36, null));
        }
    }
}
