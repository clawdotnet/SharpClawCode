using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Infrastructure.Services;
using SharpClaw.Code.Protocol.Abstractions;
using SharpClaw.Code.Protocol.Events;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Runtime.Abstractions;
using SharpClaw.Code.Sessions.Abstractions;

namespace SharpClaw.Code.Runtime.Workflow;

/// <inheritdoc />
public sealed class ScheduledPromptService(
    IScheduledPromptStore scheduledPromptStore,
    IRuntimeCommandService runtimeCommandService,
    IConversationRuntime conversationRuntime,
    ISessionCoordinator sessionCoordinator,
    ISystemClock systemClock,
    IPathService pathService,
    ILogger<ScheduledPromptService> logger,
    IRuntimeStoragePathResolver? storage = null,
    IRuntimeHostContextAccessor? hostContext = null,
    IFileSystem? files = null) : IScheduledPromptService
{
    private readonly IRuntimeHostContextAccessor host = hostContext ?? new RuntimeHostContextAccessor();
    private readonly IFileSystem fileSystem = files ?? new LocalFileSystem();

    /// <inheritdoc />
    public Task<IReadOnlyList<ScheduledPromptDefinition>> ListAsync(string workspaceRoot, CancellationToken cancellationToken)
        => scheduledPromptStore.ListAsync(pathService.GetFullPath(workspaceRoot), cancellationToken);

    /// <inheritdoc />
    public Task<ScheduledPromptDefinition?> GetAsync(string workspaceRoot, string scheduleId, CancellationToken cancellationToken)
        => scheduledPromptStore.GetByIdAsync(pathService.GetFullPath(workspaceRoot), scheduleId, cancellationToken);

    /// <inheritdoc />
    public async Task<ScheduledPromptDefinition> SaveAsync(string workspaceRoot, ScheduledPromptDefinition definition, CancellationToken cancellationToken)
    {
        var normalizedWorkspace = pathService.GetFullPath(workspaceRoot);
        var normalized = Normalize(definition with { WorkspaceRoot = normalizedWorkspace }, systemClock.UtcNow);
        return (await UpdateAsync(normalizedWorkspace, normalized.Id,
            current => normalized with
            {
                RunClaimId = current?.RunClaimId,
                LastOutcome = current?.LastOutcome,
                LastRunUtc = current?.LastRunUtc,
            }, cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string workspaceRoot, string scheduleId, CancellationToken cancellationToken)
    {
        var workspace = pathService.GetFullPath(workspaceRoot);
        if (scheduledPromptStore is IAtomicScheduledPromptStore)
            return await scheduledPromptStore.DeleteAsync(workspace, scheduleId, cancellationToken).ConfigureAwait(false);
        await using var gate = await fileSystem.AcquireExclusiveFileLockAsync(LockPath(workspace, scheduleId, ".edit"), cancellationToken).ConfigureAwait(false);
        return await scheduledPromptStore.DeleteAsync(workspace, scheduleId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ScheduledPromptDefinition> SetEnabledAsync(
        string workspaceRoot,
        string scheduleId,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var normalizedWorkspace = pathService.GetFullPath(workspaceRoot);
        return await UpdateAsync(normalizedWorkspace, scheduleId,
            current => current is null ? null : Normalize(current with { Enabled = enabled }, systemClock.UtcNow), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Scheduled prompt '{scheduleId}' was not found.");
    }

    /// <inheritdoc />
    public async Task<ScheduledPromptRunReport> RunAsync(
        string workspaceRoot,
        string scheduleId,
        RuntimeCommandContext context,
        CancellationToken cancellationToken)
    {
        using var hostScope = host.BeginScope(context.HostContext ?? host.Current);
        var normalizedWorkspace = pathService.GetFullPath(workspaceRoot);
        var schedule = await scheduledPromptStore.GetByIdAsync(normalizedWorkspace, scheduleId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Scheduled prompt '{scheduleId}' was not found.");
        return await RunScheduleAsync(normalizedWorkspace, schedule, context, dueOnly: false, cancellationToken).ConfigureAwait(false)
            ?? new(schedule.Id, schedule.Name, false, "The schedule is busy or no longer exists.", systemClock.UtcNow, systemClock.UtcNow);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScheduledPromptRunReport>> RunDueAsync(
        string workspaceRoot,
        RuntimeCommandContext context,
        CancellationToken cancellationToken)
    {
        using var hostScope = host.BeginScope(context.HostContext ?? host.Current);
        var normalizedWorkspace = pathService.GetFullPath(workspaceRoot);
        var schedules = await scheduledPromptStore.ListAsync(normalizedWorkspace, cancellationToken).ConfigureAwait(false);
        var now = systemClock.UtcNow;
        var due = schedules
            .Where(schedule => schedule.Enabled && schedule.NextRunUtc is { } nextRun && nextRun <= now)
            .OrderBy(static schedule => schedule.NextRunUtc)
            .ToArray();

        var reports = new List<ScheduledPromptRunReport>(due.Length);
        foreach (var schedule in due)
        {
            var report = await RunScheduleAsync(normalizedWorkspace, schedule, context, dueOnly: true, cancellationToken).ConfigureAwait(false);
            if (report is not null) reports.Add(report);
        }

        return reports;
    }

    private async Task<ScheduledPromptRunReport?> RunScheduleAsync(
        string workspaceRoot, ScheduledPromptDefinition observed, RuntimeCommandContext context, bool dueOnly,
        CancellationToken cancellationToken)
    {
        using var executionLock = TryLock(LockPath(workspaceRoot, observed.Id, ".lock"));
        if (executionLock is null) return null;

        // Advance the observed occurrence durably before invoking tools, including across process restarts.
        var startedAtUtc = systemClock.UtcNow;
        var claimId = Guid.NewGuid().ToString("N");
        var schedule = await UpdateAsync(workspaceRoot, observed.Id, current =>
            current is null || dueOnly && (!current.Enabled || current.NextRunUtc != observed.NextRunUtc || current.NextRunUtc > startedAtUtc)
                ? null : Normalize(current, startedAtUtc) with { RunClaimId = claimId }, cancellationToken).ConfigureAwait(false);
        if (schedule is null) return null;

        ScheduledPromptLastOutcome outcome;
        try
        {
            var sessionId = await ResolveSessionIdAsync(workspaceRoot, schedule, cancellationToken).ConfigureAwait(false);
            var runContext = new RuntimeCommandContext(
                WorkingDirectory: workspaceRoot,
                Model: schedule.ModelOverride ?? context.Model,
                PermissionMode: schedule.PermissionMode,
                OutputFormat: OutputFormat.Text,
                PrimaryMode: schedule.PrimaryMode,
                SessionId: sessionId,
                AgentId: context.AgentId,
                IsInteractive: false,
                HostContext: host.Current,
                ApprovalSettings: schedule.ApprovalSettings);

            var result = await runtimeCommandService
                .ExecutePromptAsync(schedule.Prompt, runContext, cancellationToken)
                .ConfigureAwait(false);
            var completed = result.Events.OfType<TurnCompletedEvent>().LastOrDefault(e => e.TurnId == result.Turn.Id);
            var verificationFailed = result.Verification?.Status is VerificationStatus.Failed or VerificationStatus.Cancelled;
            var succeeded = completed?.Succeeded != false && !verificationFailed;
            var message = succeeded ? result.FinalOutput : result.Verification?.Summary ?? completed?.Summary;
            outcome = new(succeeded, Truncate(message), systemClock.UtcNow, result.Session.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = new(false, "Scheduled prompt cancelled.", systemClock.UtcNow);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Scheduled prompt {ScheduleId} failed.", schedule.Id);
            outcome = new(false, Truncate(exception.Message), systemClock.UtcNow);
        }

        await UpdateAsync(workspaceRoot, schedule.Id, current =>
        {
            if (current is null || current.RunClaimId != claimId) return null;
            // Keep operator changes made while the prompt was executing, including its next occurrence.
            var next = current.NextRunUtc == schedule.NextRunUtc && current.Cron == schedule.Cron && current.Enabled
                ? ScheduleCronExpression.GetNextOccurrence(current.Cron, outcome.OccurredAtUtc) : current.NextRunUtc;
            return current with { RunClaimId = null, LastRunUtc = outcome.OccurredAtUtc, LastOutcome = outcome, NextRunUtc = next };
        }, CancellationToken.None).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(schedule.Id, schedule.Name, outcome.Succeeded, outcome.Message, startedAtUtc, outcome.OccurredAtUtc, outcome.SessionId);
    }

    private string LockPath(string workspace, string scheduleId, string suffix)
    {
        var paths = storage ?? new RuntimeStoragePathResolver(pathService, new UserProfilePaths(pathService), host);
        var backend = host.Current?.SessionStoreKind ?? SessionStoreKind.FileSystem;
        var directory = Path.Combine(paths.GetSharpClawRoot(workspace), "schedule-locks", backend.ToString());
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scheduleId)));
        return Path.Combine(directory, key + suffix);
    }

    private async Task<ScheduledPromptDefinition?> UpdateAsync(string workspace, string id,
        Func<ScheduledPromptDefinition?, ScheduledPromptDefinition?> transform, CancellationToken token)
    {
        if (scheduledPromptStore is IAtomicScheduledPromptStore atomic)
            return await atomic.UpdateAsync(workspace, id, transform, token).ConfigureAwait(false);

        // Coordinate older SDK stores across scheduler hosts sharing the same storage root.
        await using var gate = await fileSystem.AcquireExclusiveFileLockAsync(LockPath(workspace, id, ".edit"), token).ConfigureAwait(false);
        var current = await scheduledPromptStore.GetByIdAsync(workspace, id, token).ConfigureAwait(false);
        var updated = transform(current);
        if (updated is not null) await scheduledPromptStore.SaveAsync(workspace, updated, token).ConfigureAwait(false);
        return updated;
    }

    private static FileStream? TryLock(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return null;
        }
    }

    private async Task<string?> ResolveSessionIdAsync(string workspaceRoot, ScheduledPromptDefinition schedule, CancellationToken cancellationToken)
    {
        return schedule.SessionTarget.Kind switch
        {
            ScheduledPromptSessionTargetKind.New => (await conversationRuntime
                .CreateSessionAsync(workspaceRoot, schedule.PermissionMode, OutputFormat.Text, cancellationToken)
                .ConfigureAwait(false)).Id,
            ScheduledPromptSessionTargetKind.Attached => await sessionCoordinator
                .GetAttachedSessionIdAsync(workspaceRoot, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("The schedule targets the attached session, but no session is attached for this workspace."),
            ScheduledPromptSessionTargetKind.Explicit => string.IsNullOrWhiteSpace(schedule.SessionTarget.SessionId)
                ? throw new InvalidOperationException("The schedule targets an explicit session, but no session id was configured.")
                : schedule.SessionTarget.SessionId,
            _ => throw new InvalidOperationException($"Unsupported schedule session target '{schedule.SessionTarget.Kind}'."),
        };
    }

    private static ScheduledPromptDefinition Normalize(ScheduledPromptDefinition definition, DateTimeOffset now)
    {
        var nextRunUtc = definition.Enabled
            ? ScheduleCronExpression.GetNextOccurrence(definition.Cron, now)
            : (DateTimeOffset?)null;

        return definition with
        {
            Name = definition.Name.Trim(),
            Prompt = definition.Prompt.Trim(),
            Cron = definition.Cron.Trim(),
            NextRunUtc = nextRunUtc,
        };
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "No output.";
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240];
    }
}
