using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.Sessions.Abstractions;

/// <summary>Provides native atomic catalog updates for scheduler state transitions.</summary>
public interface IAtomicScheduledPromptStore : IScheduledPromptStore
{
    /// <summary>Atomically transforms one definition, passing null for a missing schedule. Returning null leaves storage untouched.</summary>
    Task<ScheduledPromptDefinition?> UpdateAsync(string workspacePath, string scheduleId,
        Func<ScheduledPromptDefinition?, ScheduledPromptDefinition?> update, CancellationToken cancellationToken);
}
