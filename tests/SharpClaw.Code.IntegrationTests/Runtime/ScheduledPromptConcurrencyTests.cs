using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.Protocol.Abstractions;
using SharpClaw.Code.Protocol.Commands;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Runtime;
using SharpClaw.Code.Runtime.Abstractions;
using SharpClaw.Code.Runtime.Turns;
using SharpClaw.Code.Sessions.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Runtime;

/// <summary>Exercises concurrent scheduler hosts against the same durable workspace.</summary>
public sealed class ScheduledPromptConcurrencyTests
{
    /// <summary>Two hosts coordinate one due run while the operator edits the schedule.</summary>
    [Theory]
    [InlineData(SessionStoreKind.FileSystem, "pause")]
    [InlineData(SessionStoreKind.Sqlite, "pause")]
    [InlineData(SessionStoreKind.FileSystem, "delete")]
    [InlineData(SessionStoreKind.Sqlite, "recreate")]
    [InlineData(SessionStoreKind.FileSystem, "pause", true)]
    public async Task Due_occurrence_runs_once_and_completion_preserves_operator_changes(SessionStoreKind kind, string action, bool legacyStore = false)
    {
        var workspace = Directory.CreateTempSubdirectory("sharpclaw-schedules-").FullName;
        var runner = new ControlledTurnRunner();
        ServiceCollection Services()
        {
            var services = new ServiceCollection();
            services.AddSharpClawRuntime();
            if (legacyStore)
                services.AddSingleton<IScheduledPromptStore>(p => new LegacyStore(p.GetRequiredService<SharpClaw.Code.Sessions.Storage.FileScheduledPromptStore>()));
            return services;
        }

        using var first = Services().AddSingleton<ITurnRunner>(runner).BuildServiceProvider();
        using var second = Services().BuildServiceProvider();
        var host = new RuntimeHostContext("test", SessionStoreKind: kind);
        using var scopeA = first.GetRequiredService<IRuntimeHostContextAccessor>().BeginScope(host);
        using var scopeB = second.GetRequiredService<IRuntimeHostContextAccessor>().BeginScope(host);
        var scheduler = first.GetRequiredService<IScheduledPromptService>();
        var other = second.GetRequiredService<IScheduledPromptService>();
        var context = new RuntimeCommandContext(workspace, null, PermissionMode.ReadOnly, OutputFormat.Text, HostContext: host);
        var due = new ScheduledPromptDefinition("daily", workspace, "build", "build", "@hourly", PrimaryMode.Build,
            null, PermissionMode.ReadOnly, null, new(ScheduledPromptSessionTargetKind.New), true, null, DateTimeOffset.UtcNow.AddMinutes(-1), null);
        await first.GetRequiredService<IScheduledPromptStore>().SaveAsync(workspace, due, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var task = scheduler.RunDueAsync(workspace, context, timeout.Token);
        try
        {
            await runner.Entered.Task.WaitAsync(timeout.Token);
            (await other.RunDueAsync(workspace, context, timeout.Token)).Should().BeEmpty();
            var busy = await other.RunAsync(workspace, due.Id, context, timeout.Token);
            busy.Succeeded.Should().BeFalse();
            busy.Message.Should().Contain("busy");
            if (action == "pause") await other.SetEnabledAsync(workspace, due.Id, false, timeout.Token);
            else
            {
                await other.RemoveAsync(workspace, due.Id, timeout.Token);
                if (action == "recreate")
                    await other.SaveAsync(workspace, due with { Name = "replacement" }, timeout.Token);
            }
        }
        finally { runner.Release.TrySetResult(); }

        var report = (await task).Should().ContainSingle().Subject;
        report.Succeeded.Should().BeFalse();
        report.Message.Should().Contain("Build failed");
        var saved = await other.GetAsync(workspace, due.Id, default);
        if (action == "pause")
        {
            saved!.Enabled.Should().BeFalse();
            saved.NextRunUtc.Should().BeNull();
            saved.LastOutcome!.Succeeded.Should().BeFalse();
        }
        else if (action == "recreate")
        {
            saved!.Name.Should().Be("replacement");
            saved.LastOutcome.Should().BeNull();
        }
        else saved.Should().BeNull();
    }

    private sealed class LegacyStore(IScheduledPromptStore inner) : IScheduledPromptStore
    {
        public Task<IReadOnlyList<ScheduledPromptDefinition>> ListAsync(string workspace, CancellationToken token)
            => inner.ListAsync(workspace, token);
        public Task<ScheduledPromptDefinition?> GetByIdAsync(string workspace, string id, CancellationToken token)
            => inner.GetByIdAsync(workspace, id, token);
        public Task SaveAsync(string workspace, ScheduledPromptDefinition schedule, CancellationToken token)
            => inner.SaveAsync(workspace, schedule, token);
        public Task<bool> DeleteAsync(string workspace, string id, CancellationToken token)
            => inner.DeleteAsync(workspace, id, token);
    }

    private sealed class ControlledTurnRunner : ITurnRunner
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<TurnRunResult> RunAsync(ConversationSession session, ConversationTurn turn, RunPromptRequest request, CancellationToken token)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(token);
            var now = DateTimeOffset.UtcNow;
            var verification = new VerificationRunReport(request.WorkingDirectory!, null, VerificationScope.Build, VerificationStatus.Failed,
                default, now, now, 0, [], null, null, null, "Build failed.");
            return new("Done", new(1, 1, 0, 2, null), "Turn ran.", Verification: verification);
        }
    }
}
