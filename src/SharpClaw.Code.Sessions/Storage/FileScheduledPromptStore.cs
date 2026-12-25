using System.Text.Json;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Protocol.Serialization;
using SharpClaw.Code.Sessions.Abstractions;

namespace SharpClaw.Code.Sessions.Storage;

/// <summary>
/// Stores scheduled prompts as a workspace-local JSON catalog.
/// </summary>
public sealed class FileScheduledPromptStore(
    IFileSystem fileSystem,
    IRuntimeStoragePathResolver storagePathResolver) : IAtomicScheduledPromptStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ScheduledPromptDefinition>> ListAsync(string workspacePath, CancellationToken cancellationToken)
    {
        var path = storagePathResolver.GetScheduledPromptsPath(workspacePath);
        var items = await LoadAsync(path, cancellationToken).ConfigureAwait(false);
        return items
            .OrderBy(static item => item.NextRunUtc ?? DateTimeOffset.MaxValue)
            .ThenBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <inheritdoc />
    public async Task<ScheduledPromptDefinition?> GetByIdAsync(string workspacePath, string scheduleId, CancellationToken cancellationToken)
        => (await LoadAsync(storagePathResolver.GetScheduledPromptsPath(workspacePath), cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Id, scheduleId, StringComparison.Ordinal));

    /// <inheritdoc />
    public Task SaveAsync(string workspacePath, ScheduledPromptDefinition definition, CancellationToken cancellationToken)
        => UpdateAsync(workspacePath, definition.Id, _ => definition, cancellationToken);

    /// <inheritdoc />
    public async Task<ScheduledPromptDefinition?> UpdateAsync(string workspacePath, string scheduleId,
        Func<ScheduledPromptDefinition?, ScheduledPromptDefinition?> update, CancellationToken cancellationToken)
    {
        var path = storagePathResolver.GetScheduledPromptsPath(workspacePath);
        await using var gate = await fileSystem.AcquireExclusiveFileLockAsync(
            storagePathResolver.GetScheduledPromptsLockPath(workspacePath), cancellationToken).ConfigureAwait(false);
        var items = (await LoadAsync(path, cancellationToken).ConfigureAwait(false)).ToList();
        var index = items.FindIndex(item => item.Id == scheduleId);
        var updated = update(index < 0 ? null : items[index]);
        if (updated is null) return null;
        if (index < 0) items.Add(updated);
        else items[index] = updated;
        await SaveAsync(path, items, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string workspacePath, string scheduleId, CancellationToken cancellationToken)
    {
        var path = storagePathResolver.GetScheduledPromptsPath(workspacePath);
        var lockPath = storagePathResolver.GetScheduledPromptsLockPath(workspacePath);
        await using var gate = await fileSystem.AcquireExclusiveFileLockAsync(lockPath, cancellationToken).ConfigureAwait(false);

        var items = (await LoadAsync(path, cancellationToken).ConfigureAwait(false)).ToList();
        var removed = items.RemoveAll(item => string.Equals(item.Id, scheduleId, StringComparison.Ordinal)) > 0;
        if (removed)
        {
            await SaveAsync(path, items, cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    private async Task<IReadOnlyList<ScheduledPromptDefinition>> LoadAsync(string path, CancellationToken cancellationToken)
    {
        var content = await fileSystem.ReadAllTextIfExistsAsync(path, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        return JsonSerializer.Deserialize(content, ProtocolJsonContext.Default.ListScheduledPromptDefinition) ?? [];
    }

    private Task SaveAsync(string path, IReadOnlyList<ScheduledPromptDefinition> items, CancellationToken cancellationToken)
        => fileSystem.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(items.ToList(), ProtocolJsonContext.Default.ListScheduledPromptDefinition),
            cancellationToken);
}
