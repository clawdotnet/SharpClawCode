using System.IO.Compression;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Protocol.Abstractions;
using SharpClaw.Code.Protocol.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.MockProvider;
using SharpClaw.Code.Protocol.Commands;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Runtime;
using SharpClaw.Code.Runtime.Abstractions;
using SharpClaw.Code.Sessions.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Runtime;

/// <summary>
/// Validates portable bundle export and import across workspaces.
/// </summary>
public sealed class PortableSessionBundleRoundtripTests
{
    /// <summary>
    /// Export from one workspace and import into another should produce a readable session snapshot.
    /// </summary>
    [Theory]
    [InlineData(SessionStoreKind.FileSystem, SessionStoreKind.FileSystem)]
    [InlineData(SessionStoreKind.FileSystem, SessionStoreKind.Sqlite)]
    [InlineData(SessionStoreKind.Sqlite, SessionStoreKind.FileSystem)]
    [InlineData(SessionStoreKind.Sqlite, SessionStoreKind.Sqlite)]
    public async Task Bundle_roundtrip_preserves_ordered_events_and_checkpoints(SessionStoreKind sourceKind, SessionStoreKind targetKind)
    {
        var source = CreateTemporaryWorkspace();
        var target = CreateTemporaryWorkspace();
        using var services = CreateServiceProvider();
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var bundles = services.GetRequiredService<IPortableSessionBundleService>();
        var events = services.GetRequiredService<IEventStore>();
        var host = services.GetRequiredService<IRuntimeHostContextAccessor>();
        var paths = services.GetRequiredService<IRuntimeStoragePathResolver>();

        string id, zip, checkpoint;
        string[] eventIds;
        using (host.BeginScope(new("source", SessionStoreKind: sourceKind)))
        {
            var run = await runtime.RunPromptAsync(new("bundle me", null, source, PermissionMode.WorkspaceWrite, OutputFormat.Text, null), default);
            id = run.Session.Id;
            checkpoint = run.Session.LastCheckpointId!;
            eventIds = (await events.ReadAllAsync(source, id, default)).Select(e => e.EventId).ToArray();
            zip = await bundles.CreateBundleZipAsync(source, id, null, default);
        }

        using var destination = host.BeginScope(new("destination", SessionStoreKind: targetKind));
        await bundles.ImportBundleZipAsync(target, zip, false, default);
        await bundles.ImportBundleZipAsync(target, zip, true, default);
        var saved = await runtime.GetSessionAsync(target, id, default);
        saved!.WorkingDirectory.Should().Be(target);
        saved.LastCheckpointId.Should().Be(checkpoint);
        File.Exists(paths.GetCheckpointPath(target, id, checkpoint)).Should().BeTrue();
        eventIds.Should().NotBeEmpty();
        (await events.ReadAllAsync(target, id, default)).Select(e => e.EventId).Should().Equal(eventIds);

        // Losing a required checkpoint during transfer must preserve the working copy on replace.
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            archive.GetEntry($"payload/checkpoints/{checkpoint}.json")!.Delete();
        var replace = () => bundles.ImportBundleZipAsync(target, zip, true, default);
        await replace.Should().ThrowAsync<InvalidDataException>();
        File.Exists(paths.GetCheckpointPath(target, id, checkpoint)).Should().BeTrue();
        (await runtime.GetSessionAsync(target, id, default))!.Metadata.Should().BeEquivalentTo(saved.Metadata);
        (await events.ReadAllAsync(target, id, default)).Select(e => e.EventId).Should().Equal(eventIds);
    }

    /// <summary>A crash mid-append leaves a torn line in the log for good; the session must stay portable.</summary>
    [Theory]
    [InlineData(SessionStoreKind.FileSystem)]
    [InlineData(SessionStoreKind.Sqlite)]
    public async Task Torn_log_line_does_not_block_export_or_import(SessionStoreKind targetKind)
    {
        var source = CreateTemporaryWorkspace();
        var target = CreateTemporaryWorkspace();
        using var services = CreateServiceProvider();
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var bundles = services.GetRequiredService<IPortableSessionBundleService>();
        var events = services.GetRequiredService<IEventStore>();
        var paths = services.GetRequiredService<IRuntimeStoragePathResolver>();
        var host = services.GetRequiredService<IRuntimeHostContextAccessor>();
        var run = await runtime.RunPromptAsync(new("bundle me", null, source, PermissionMode.WorkspaceWrite, OutputFormat.Text, null), default);
        var eventIds = (await events.ReadAllAsync(source, run.Session.Id, default)).Select(e => e.EventId).ToArray();
        await File.AppendAllTextAsync(paths.GetEventsPath(source, run.Session.Id), "{\"$type\":\"turnSta\n");

        var zip = await bundles.CreateBundleZipAsync(source, run.Session.Id, null, default);
        using var destination = host.BeginScope(new("destination", SessionStoreKind: targetKind));
        await bundles.ImportBundleZipAsync(target, zip, false, default);

        (await events.ReadAllAsync(target, run.Session.Id, default)).Select(e => e.EventId).Should().Equal(eventIds);
    }

    /// <summary>Invalid manifest paths are rejected before replacement touches the live session.</summary>
    [Fact]
    public async Task Import_validates_manifest_paths_before_replacement()
    {
        using var services = CreateServiceProvider();
        var workspace = CreateTemporaryWorkspace();
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var bundles = services.GetRequiredService<IPortableSessionBundleService>();
        var session = await runtime.CreateSessionAsync(workspace, PermissionMode.ReadOnly, OutputFormat.Text, default);
        var zip = await bundles.CreateBundleZipAsync(workspace, session.Id, null, default);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("bundle-manifest.json")!;
            string json;
            using (var reader = new StreamReader(entry.Open())) json = await reader.ReadToEndAsync();
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(json)!;
            manifest["eventsRelativePath"] = "payload/alternate.ndjson";
            entry.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("bundle-manifest.json").Open());
            await writer.WriteAsync(manifest.ToJsonString());
        }
        var replace = () => bundles.ImportBundleZipAsync(workspace, zip, true, default);
        await replace.Should().ThrowAsync<InvalidDataException>().WithMessage("*layout*");
        (await runtime.GetSessionAsync(workspace, session.Id, default))!.Metadata.Should().BeEquivalentTo(session.Metadata);
    }

    /// <summary>A replacement preserves artifacts belonging to another backend.</summary>
    [Theory]
    [InlineData(SessionStoreKind.FileSystem, SessionStoreKind.Sqlite)]
    [InlineData(SessionStoreKind.Sqlite, SessionStoreKind.FileSystem)]
    public async Task Replacement_protects_other_backend_in_shared_workspace(SessionStoreKind original, SessionStoreKind other)
    {
        using var services = CreateServiceProvider();
        var workspace = CreateTemporaryWorkspace();
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var bundles = services.GetRequiredService<IPortableSessionBundleService>();
        var host = services.GetRequiredService<IRuntimeHostContextAccessor>();
        using var owner = host.BeginScope(new("owner", SessionStoreKind: original));
        var run = await runtime.RunPromptAsync(new("seed", null, workspace, PermissionMode.ReadOnly, OutputFormat.Text, null), default);
        var zip = await bundles.CreateBundleZipAsync(workspace, run.Session.Id, null, default);
        using (host.BeginScope(new("other", SessionStoreKind: other)))
        {
            var replace = () => bundles.ImportBundleZipAsync(workspace, zip, true, default);
            await replace.Should().ThrowAsync<InvalidOperationException>().WithMessage("*other backend*");
        }
        (await runtime.GetSessionAsync(workspace, run.Session.Id, default))!.LastCheckpointId.Should().Be(run.Session.LastCheckpointId);
    }

    /// <summary>A database write failure rolls back both the SQLite state and the previous artifact directory.</summary>
    [Fact]
    public async Task Failed_sqlite_commit_restores_snapshot_events_and_artifacts()
    {
        var workspace = CreateTemporaryWorkspace();
        using var services = CreateServiceProvider();
        using var scope = services.GetRequiredService<IRuntimeHostContextAccessor>().BeginScope(new("host", SessionStoreKind: SessionStoreKind.Sqlite));
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var bundles = services.GetRequiredService<IPortableSessionBundleService>();
        var paths = services.GetRequiredService<IRuntimeStoragePathResolver>();
        var events = services.GetRequiredService<IEventStore>();
        var first = await runtime.RunPromptAsync(new("first", null, workspace, PermissionMode.ReadOnly, OutputFormat.Text, null), default);
        var id = first.Session.Id;
        var zip = await bundles.CreateBundleZipAsync(workspace, id, null, default);
        var current = await runtime.RunPromptAsync(new("second", id, workspace, PermissionMode.ReadOnly, OutputFormat.Text, null), default);
        var expected = (await events.ReadAllAsync(workspace, id, default)).Select(e => e.EventId).ToArray();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = paths.GetSessionStoreDatabasePath(workspace) }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER block_restore BEFORE INSERT ON runtime_events BEGIN SELECT RAISE(ABORT, 'test write failure'); END;";
        await command.ExecuteNonQueryAsync();
        var replace = () => bundles.ImportBundleZipAsync(workspace, zip, true, default);
        await replace.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        (await runtime.GetSessionAsync(workspace, id, default))!.LastCheckpointId.Should().Be(current.Session.LastCheckpointId);
        File.Exists(paths.GetCheckpointPath(workspace, id, current.Session.LastCheckpointId!)).Should().BeTrue();
        (await events.ReadAllAsync(workspace, id, default)).Select(e => e.EventId).Should().Equal(expected);
        command.CommandText = "DROP TRIGGER block_restore;";
        await command.ExecuteNonQueryAsync();
        await replace();
        (await runtime.GetSessionAsync(workspace, id, default))!.LastCheckpointId.Should().Be(first.Session.LastCheckpointId);
    }

    /// <summary>Reading an interrupted import by ID recovers the previous snapshot.</summary>
    [Fact]
    public async Task Explicit_session_lookup_recovers_an_interrupted_directory_install()
    {
        using var services = CreateServiceProvider();
        var workspace = CreateTemporaryWorkspace();
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var paths = services.GetRequiredService<IRuntimeStoragePathResolver>();
        var session = await runtime.CreateSessionAsync(workspace, PermissionMode.ReadOnly, OutputFormat.Text, default);
        var journal = Directory.CreateDirectory(Path.Combine(paths.GetSharpClawRoot(workspace), "bundle-recovery", session.Id)).FullName;
        await File.WriteAllTextAsync(Path.Combine(journal, "intent.json"), """{"Generation":"interrupted","HadDirectory":true,"Sqlite":false}""");
        Directory.Move(paths.GetSessionRoot(workspace, session.Id), Path.Combine(journal, "previous"));
        (await runtime.GetSessionAsync(workspace, session.Id, default))!.Id.Should().Be(session.Id);
        Directory.Exists(journal).Should().BeFalse();
    }

    /// <summary>Sharing and unsharing a fork preserve its parent’s published snapshot.</summary>
    [Fact]
    public async Task Forks_keep_independent_shares_including_preexisting_forks()
    {
        using var services = CreateServiceProvider();
        var workspace = CreateTemporaryWorkspace();
        var runtime = services.GetRequiredService<IConversationRuntime>();
        var shares = services.GetRequiredService<IShareSessionService>();
        var store = services.GetRequiredService<ISessionStore>();
        var parent = await runtime.CreateSessionAsync(workspace, PermissionMode.ReadOnly, OutputFormat.Text, default);
        var shared = await shares.CreateShareAsync(workspace, parent.Id, default);
        var fork = await runtime.ForkSessionAsync(workspace, parent.Id, default);
        fork.Metadata.Should().NotContainKey(SharpClawWorkflowMetadataKeys.ShareId);
        // Existing forks may carry a copy of the parent's share metadata.
        var legacyFork = fork with { Metadata = (await store.GetByIdAsync(workspace, parent.Id, default))!.Metadata };
        await store.SaveAsync(workspace, legacyFork, default);
        await shares.RemoveShareAsync(workspace, fork.Id, default);
        (await shares.GetSharedSnapshotAsync(workspace, shared.ShareId, default))!.Record.SessionId.Should().Be(parent.Id);
        await store.SaveAsync(workspace, legacyFork, default);
        var forkShare = await shares.CreateShareAsync(workspace, fork.Id, default);
        forkShare.ShareId.Should().NotBe(shared.ShareId);
        await shares.RemoveShareAsync(workspace, fork.Id, default);
        (await shares.GetSharedSnapshotAsync(workspace, shared.ShareId, default))!.Record.SessionId.Should().Be(parent.Id);
    }

    /// <summary>
    /// Importing the same session id twice without replace should fail.
    /// </summary>
    [Fact]
    public async Task Import_without_replace_when_colliding_should_fail()
    {
        var workspace = CreateTemporaryWorkspace();
        using var serviceProvider = CreateServiceProvider();
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var bundleSvc = serviceProvider.GetRequiredService<IPortableSessionBundleService>();

        var run = await runtime.RunPromptAsync(
            new RunPromptRequest("one", null, workspace, PermissionMode.WorkspaceWrite, OutputFormat.Text, null),
            CancellationToken.None);
        var zip = await bundleSvc.CreateBundleZipAsync(workspace, run.Session.Id, null, CancellationToken.None);

        await bundleSvc
            .Invoking(b => b.ImportBundleZipAsync(workspace, zip, replaceExisting: false, CancellationToken.None))
            .Should()
            .ThrowAsync<InvalidOperationException>();
    }

    /// <summary>
    /// Replace should allow re-import over an existing session directory.
    /// </summary>
    [Fact]
    public async Task Import_with_replace_should_overwrite_session()
    {
        var workspace = CreateTemporaryWorkspace();
        using var serviceProvider = CreateServiceProvider();
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var bundleSvc = serviceProvider.GetRequiredService<IPortableSessionBundleService>();
        var store = serviceProvider.GetRequiredService<ISessionStore>();

        var run = await runtime.RunPromptAsync(
            new RunPromptRequest("seed", null, workspace, PermissionMode.WorkspaceWrite, OutputFormat.Text, null),
            CancellationToken.None);
        var zip = await bundleSvc.CreateBundleZipAsync(workspace, run.Session.Id, null, CancellationToken.None);

        await runtime.RunPromptAsync(
            new RunPromptRequest("mutate", run.Session.Id, workspace, PermissionMode.WorkspaceWrite, OutputFormat.Text, null),
            CancellationToken.None);

        await bundleSvc.ImportBundleZipAsync(workspace, zip, replaceExisting: true, CancellationToken.None);

        var session = await store.GetByIdAsync(workspace, run.Session.Id, CancellationToken.None);
        session.Should().NotBeNull();
    }

    private static ServiceProvider CreateServiceProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        services.AddDeterministicMockModelProvider();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static string CreateTemporaryWorkspace()
    {
        var workspacePath = Path.Combine(Path.GetTempPath(), "sharpclaw-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspacePath);
        return workspacePath;
    }
}
