using System.Reflection;
using FluentAssertions;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Infrastructure.Services;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Sessions.Abstractions;
using SharpClaw.Code.Sessions.Concurrency;
using SharpClaw.Code.Sessions.Storage;
using SharpClaw.Code.UnitTests.Support;

namespace SharpClaw.Code.UnitTests.Sessions;

/// <summary>
/// Verifies out-of-turn session edits survive saves from stale session copies (e.g. a running turn).
/// </summary>
public sealed class ConcurrencySafeSessionStoreTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), $"sharpclaw-concurrency-{Guid.NewGuid():N}");
    private readonly string userRoot = Path.Combine(Path.GetTempPath(), $"sharpclaw-concurrency-user-{Guid.NewGuid():N}");
    private readonly LocalFileSystem fileSystem = new();
    private readonly ConcurrencySafeSessionStore store;
    private readonly SessionUpdateCoordinator coordinator;
    private readonly FaultingSessionStore faults;
    private readonly IFileSystem overlayFiles;

    public ConcurrencySafeSessionStoreTests()
    {
        Directory.CreateDirectory(workspace);
        var resolver = TestRuntimeStorageResolver.Create(userRoot);
        faults = new FaultingSessionStore(new FileSessionStore(fileSystem, resolver));
        overlayFiles = FaultingOverlayFiles.Wrap(fileSystem);
        store = new ConcurrencySafeSessionStore(faults, overlayFiles, resolver);
        coordinator = new SessionUpdateCoordinator(fileSystem, resolver);
    }

    [Fact]
    public async Task Stale_save_carries_forward_an_out_of_turn_edit()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["trusted"] = "[\"plugin-a\"]" });

        await EditAsync(session => With(session, "trusted", "[]"));
        await store.SaveAsync(workspace, With(turnCopy, "lastTurnId", "turn-1"), CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["trusted"].Should().Be("[]", "revoking trust during a turn must not be undone by the turn's save");
        persisted.Metadata["lastTurnId"].Should().Be("turn-1", "the turn's own changes are kept");
    }

    [Fact]
    public async Task Deliberate_change_after_the_edit_wins_and_becomes_the_latest_value()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["todos"] = "start" });

        await EditAsync(session => With(session, "todos", "external"));
        var fresh = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        await store.SaveAsync(workspace, With(fresh!, "todos", "agent"), CancellationToken.None);
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["todos"].Should().Be("agent");
    }

    [Fact]
    public async Task Copy_read_between_two_edits_does_not_undo_the_second()
    {
        var seeded = await SeedAsync(new Dictionary<string, string> { ["trusted"] = "both" });

        await EditAsync(session => With(session, "trusted", "one"));
        var midCopy = await store.GetByIdAsync(workspace, seeded.Id, CancellationToken.None);
        await EditAsync(session => With(session, "trusted", "none"));
        await store.SaveAsync(workspace, With(midCopy!, "undo", "done"), CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, seeded.Id, CancellationToken.None);
        persisted!.Metadata!["trusted"].Should().Be("none", "the saver never changed this key; its copy was only stale");
        persisted.Metadata["undo"].Should().Be("done");
    }

    [Fact]
    public async Task Edit_back_to_an_earlier_value_is_the_latest_value()
    {
        var seeded = await SeedAsync(new Dictionary<string, string> { ["trusted"] = "a" });

        await EditAsync(session => With(session, "trusted", "b"));
        var midCopy = await store.GetByIdAsync(workspace, seeded.Id, CancellationToken.None);
        await EditAsync(session => With(session, "trusted", "c"));
        await EditAsync(session => With(session, "trusted", "b"));
        await store.SaveAsync(workspace, midCopy!, CancellationToken.None);
        await store.SaveAsync(workspace, seeded, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, seeded.Id, CancellationToken.None);
        persisted!.Metadata!["trusted"].Should().Be("b");
    }

    [Fact]
    public async Task Removed_keys_and_titles_are_carried_forward()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["model"] = "big" });

        await EditAsync(session =>
        {
            var metadata = new Dictionary<string, string>(session.Metadata!);
            metadata.Remove("model");
            return session with { Title = "Imported work item", Metadata = metadata };
        });
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!.Should().NotContainKey("model");
        persisted.Title.Should().Be("Imported work item");
    }

    [Fact]
    public async Task Reset_starts_a_new_window()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["key"] = "a" });

        await EditAsync(session => With(session, "key", "b"));
        await coordinator.ResetAsync(workspace, turnCopy.Id, CancellationToken.None);
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["key"].Should().Be("a");
    }

    [Theory]
    [InlineData(SaveFault.AfterSave, "second")]
    [InlineData(SaveFault.BeforeSave, "first")]
    public async Task Edit_interrupted_around_its_snapshot_save_is_kept_only_if_it_was_saved(SaveFault fault, string expected)
    {
        // The turn copy is stale for the whole test, and "other" shows an earlier edit keeps its protection.
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["trusted"] = "start", ["other"] = "start" });
        await EditAsync(session => With(With(session, "trusted", "first"), "other", "first"));

        faults.Next = fault;
        var edit = () => EditAsync(session => With(session, "trusted", "second"));
        await edit.Should().ThrowAsync<IOException>();

        // Two saves: the first settles the interrupted edit, the second must still be protected afterwards.
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["trusted"].Should().Be(expected);
        persisted.Metadata["other"].Should().Be("first");
    }

    [Fact]
    public async Task First_edit_interrupted_right_after_its_snapshot_save_survives_a_stale_save()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["trusted"] = "yes" });

        faults.Next = SaveFault.AfterSave;
        var edit = () => EditAsync(session => With(session, "trusted", "no"));
        await edit.Should().ThrowAsync<IOException>();
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["trusted"].Should().Be("no");
    }

    [Fact]
    public async Task Edit_fails_without_changing_the_session_when_it_cannot_be_protected()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["trusted"] = "yes" });

        ((FaultingOverlayFiles)overlayFiles).FailNextOverlayWrite = true;
        var edit = () => EditAsync(session => With(session, "trusted", "no"));
        await edit.Should().ThrowAsync<IOException>();

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["trusted"].Should().Be("yes");
    }

    [Fact]
    public async Task Deliberate_change_interrupted_right_after_its_snapshot_save_stays_the_latest_value()
    {
        var turnCopy = await SeedAsync(new Dictionary<string, string> { ["todos"] = "start" });
        await EditAsync(session => With(session, "todos", "external"));
        var fresh = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);

        faults.Next = SaveFault.AfterSave;
        var save = () => store.SaveAsync(workspace, With(fresh!, "todos", "agent"), CancellationToken.None);
        await save.Should().ThrowAsync<IOException>();
        await store.SaveAsync(workspace, turnCopy, CancellationToken.None);

        var persisted = await store.GetByIdAsync(workspace, turnCopy.Id, CancellationToken.None);
        persisted!.Metadata!["todos"].Should().Be("agent");
    }

    public void Dispose()
    {
        TestDirectoryCleanup.DeleteIfExists(workspace);
        TestDirectoryCleanup.DeleteIfExists(userRoot);
    }

    private async Task<ConversationSession> SeedAsync(Dictionary<string, string> metadata)
    {
        var session = new ConversationSession(
            Id: $"session-{Guid.NewGuid():N}",
            Title: "Original",
            State: SessionLifecycleState.Active,
            PermissionMode: PermissionMode.WorkspaceWrite,
            OutputFormat: OutputFormat.Text,
            WorkingDirectory: workspace,
            RepositoryRoot: workspace,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ActiveTurnId: null,
            LastCheckpointId: null,
            Metadata: metadata);
        await store.SaveAsync(workspace, session, CancellationToken.None);
        return session;
    }

    private async Task EditAsync(Func<ConversationSession, ConversationSession> change)
    {
        var id = (await store.ListAllAsync(workspace, CancellationToken.None)).Single().Id;
        await coordinator.RunAsync(workspace, id, async ct =>
        {
            var current = await store.GetByIdAsync(workspace, id, ct);
            await store.SaveAsync(workspace, change(current!), ct);
            return true;
        }, CancellationToken.None);
    }

    private static ConversationSession With(ConversationSession session, string key, string value)
    {
        var metadata = session.Metadata is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(session.Metadata);
        metadata[key] = value;
        return session with { Metadata = metadata };
    }

    /// <summary>Forwards to a real file system, but can fail one overlay write.</summary>
    public class FaultingOverlayFiles : DispatchProxy
    {
        private IFileSystem inner = null!;

        public bool FailNextOverlayWrite { get; set; }

        public static IFileSystem Wrap(IFileSystem inner)
        {
            var proxy = Create<IFileSystem, FaultingOverlayFiles>();
            ((FaultingOverlayFiles)proxy).inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (FailNextOverlayWrite
                && targetMethod!.Name == nameof(IFileSystem.WriteAllTextAsync)
                && args![0] is string path
                && Path.GetFileName(path) == SessionUpdateScope.OverlayFileName)
            {
                FailNextOverlayWrite = false;
                return Task.FromException(new IOException("The overlay write failed."));
            }

            return targetMethod!.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }

    /// <summary>Where the next snapshot save is interrupted.</summary>
    public enum SaveFault
    {
        None,
        BeforeSave,
        AfterSave,
    }

    /// <summary>Interrupts one save just before or just after the snapshot becomes durable.</summary>
    private sealed class FaultingSessionStore(ISessionStore inner) : ISessionStore
    {
        public SaveFault Next { get; set; }

        public async Task SaveAsync(string workspacePath, ConversationSession session, CancellationToken cancellationToken)
        {
            var fault = Next;
            Next = SaveFault.None;
            if (fault == SaveFault.BeforeSave) throw new IOException("Interrupted before the snapshot save.");
            await inner.SaveAsync(workspacePath, session, cancellationToken);
            if (fault == SaveFault.AfterSave) throw new IOException("Interrupted after the snapshot save.");
        }

        public Task<ConversationSession?> GetByIdAsync(string workspacePath, string sessionId, CancellationToken cancellationToken)
            => inner.GetByIdAsync(workspacePath, sessionId, cancellationToken);

        public Task<ConversationSession?> GetLatestAsync(string workspacePath, CancellationToken cancellationToken)
            => inner.GetLatestAsync(workspacePath, cancellationToken);

        public Task<IReadOnlyList<ConversationSession>> ListAllAsync(string workspacePath, CancellationToken cancellationToken)
            => inner.ListAllAsync(workspacePath, cancellationToken);
    }
}
