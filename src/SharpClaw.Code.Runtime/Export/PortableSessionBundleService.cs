using System.IO.Compression;
using System.Text.Json;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Protocol.Abstractions;
using SharpClaw.Code.Protocol.Events;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Protocol.Serialization;
using SharpClaw.Code.Runtime.Abstractions;
using SharpClaw.Code.Runtime.Mutations;
using SharpClaw.Code.Runtime.Orchestration;
using SharpClaw.Code.Sessions.Abstractions;
using SharpClaw.Code.Sessions.Concurrency;
using SharpClaw.Code.Sessions.Storage;

namespace SharpClaw.Code.Runtime.Export;

/// <inheritdoc />
public sealed class PortableSessionBundleService(
    ISessionStore sessionStore, IFileSystem fileSystem, IPathService pathService, IRuntimeStoragePathResolver storagePathResolver,
    IEventStore? eventStore = null, IRuntimeHostContextAccessor? host = null, SessionTurnLock? turnLock = null,
    SessionBundleInstaller? bundleInstaller = null) : IPortableSessionBundleService
{
    private readonly SessionBundleInstaller installer = bundleInstaller ?? new(fileSystem, storagePathResolver,
        new(fileSystem, storagePathResolver), new(fileSystem, storagePathResolver));

    private bool UsesSqlite => host?.Current?.SessionStoreKind == SessionStoreKind.Sqlite || sessionStore is SqliteSessionStore;

    /// <inheritdoc />
    public async Task<string> CreateBundleZipAsync(string workspacePath, string? sessionId, string? outputZipPath, CancellationToken cancellationToken)
    {
        var workspace = pathService.GetFullPath(workspacePath);
        if (string.IsNullOrWhiteSpace(sessionId))
            sessionId = (await sessionStore.GetLatestAsync(workspace, cancellationToken).ConfigureAwait(false))?.Id
                ?? throw new InvalidOperationException("No session found to bundle.");

        var staging = Directory.CreateTempSubdirectory("sharpclaw-bundle-").FullName;
        try
        {
            var payload = Directory.CreateDirectory(Path.Combine(staging, "payload")).FullName;
            ConversationSession session;
            await using (await AcquireLockAsync(workspace, sessionId, cancellationToken).ConfigureAwait(false))
            {
                session = await sessionStore.GetByIdAsync(workspace, sessionId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Session '{sessionId}' was not found.");
                await CopyArtifactsAsync(storagePathResolver.GetSessionRoot(workspace, sessionId), payload, cancellationToken, isRoot: true).ConfigureAwait(false);
                await fileSystem.WriteAllTextAsync(Path.Combine(payload, "session.json"),
                    SessionSnapshotSerializer.Serialize(session), cancellationToken).ConfigureAwait(false);
                var sourceLog = storagePathResolver.GetEventsPath(workspace, sessionId);
                var portableLog = Path.Combine(payload, "events.ndjson");
                if (!UsesSqlite && File.Exists(sourceLog))
                {
                    // Keep even version-specific event fields intact, and reject logs without usable history before publishing the zip.
                    if ((File.GetAttributes(sourceLog) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("Session bundles cannot include linked event logs.");
                    await fileSystem.CopyFileAsync(sourceLog, portableLog, cancellationToken).ConfigureAwait(false);
                    await ReadEventsAsync(payload, session, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    IEventStore store = eventStore ?? (UsesSqlite ? new SqliteEventStore(fileSystem, storagePathResolver)
                        : new NdjsonEventStore(fileSystem, storagePathResolver));
                    var events = await store.ReadAllAsync(workspace, sessionId, cancellationToken).ConfigureAwait(false);
                    EnsureHistoryPresent(session, events.Count);
                    await File.WriteAllLinesAsync(portableLog,
                        events.Select(e => JsonSerializer.Serialize(e, ProtocolJsonContext.Default.RuntimeEvent)), cancellationToken).ConfigureAwait(false);
                }
            }

            await ValidateArtifactsAsync(payload, session, cancellationToken).ConfigureAwait(false);
            var manifest = new SessionBundleManifest("1.0", DateTimeOffset.UtcNow, workspace, sessionId,
                "payload/session.json", "payload/events.ndjson", "payload/checkpoints", "payload/mutations", null);
            await fileSystem.WriteAllTextAsync(Path.Combine(staging, "bundle-manifest.json"),
                JsonSerializer.Serialize(manifest, ProtocolJsonContext.Default.SessionBundleManifest), cancellationToken).ConfigureAwait(false);
            var zip = string.IsNullOrWhiteSpace(outputZipPath)
                ? Path.Combine(storagePathResolver.GetExportsRoot(workspace), $"{sessionId}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmss}.sharpclaw-bundle.zip")
                : pathService.GetFullPath(outputZipPath);
            Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
            var temporaryZip = zip + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await ZipFile.CreateFromDirectoryAsync(staging, temporaryZip, CompressionLevel.Optimal, false, cancellationToken).ConfigureAwait(false);
                File.Move(temporaryZip, zip, overwrite: true);
                return zip;
            }
            finally { fileSystem.TryDeleteFile(temporaryZip); }
        }
        finally { fileSystem.DeleteDirectoryRecursive(staging); }
    }

    /// <inheritdoc />
    public async Task<PortableBundleImportResult> ImportBundleZipAsync(string workspacePath, string bundleZipPath,
        bool replaceExisting, CancellationToken cancellationToken)
    {
        var workspace = pathService.GetFullPath(workspacePath);
        var zip = pathService.GetFullPath(bundleZipPath);
        if (!File.Exists(zip)) throw new FileNotFoundException("Bundle zip was not found.", zip);

        var staging = Path.Combine(storagePathResolver.GetSharpClawRoot(workspace), "bundle-staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(zip, staging, cancellationToken).ConfigureAwait(false);
            var json = await fileSystem.ReadAllTextIfExistsAsync(Path.Combine(staging, "bundle-manifest.json"), cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("Bundle is missing bundle-manifest.json.");
            var manifest = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.SessionBundleManifest);
            if (manifest?.SchemaVersion != "1.0") throw new InvalidDataException("Unsupported bundle manifest version.");
            ValidateLayout(manifest);
            // The manifest supplies identifiers, never a filesystem source path.
            var payload = Path.Combine(staging, "payload");
            var snapshot = Path.Combine(payload, "session.json");
            var session = SessionSnapshotSerializer.Deserialize(await fileSystem.ReadAllTextIfExistsAsync(snapshot, cancellationToken).ConfigureAwait(false))
                ?? throw new InvalidDataException("Bundle is missing its session snapshot.");
            if (session.Id != manifest.SessionId) throw new InvalidDataException("Bundle and snapshot session IDs differ.");
            _ = storagePathResolver.GetSessionRoot(workspace, session.Id);
            var events = new List<RuntimeEvent>();
            await ReadEventsAsync(payload, session, events, cancellationToken).ConfigureAwait(false);
            await ValidateArtifactsAsync(payload, session, cancellationToken).ConfigureAwait(false);

            // Scope warm history caches to this generation, even in another long-running host.
            var metadata = new Dictionary<string, string>(session.Metadata ?? [], StringComparer.Ordinal)
            {
                [SessionBundleInstaller.GenerationKey] = Guid.NewGuid().ToString("N")
            };
            session = session with { WorkingDirectory = workspace, RepositoryRoot = workspace, Metadata = metadata };
            await fileSystem.WriteAllTextAsync(snapshot, SessionSnapshotSerializer.Serialize(session), cancellationToken).ConfigureAwait(false);

            await using var gate = await AcquireLockAsync(workspace, session.Id, cancellationToken).ConfigureAwait(false);
            await installer.InstallAsync(workspace, payload, session, events,
                UsesSqlite, replaceExisting, cancellationToken).ConfigureAwait(false);
            return new(session.Id, manifest.SchemaVersion, manifest.WorkspaceHint);
        }
        finally { fileSystem.DeleteDirectoryRecursive(staging); }
    }

    private Task<IAsyncDisposable> AcquireLockAsync(string workspace, string id, CancellationToken token)
        => (turnLock ?? new SessionTurnLock(fileSystem, storagePathResolver, installer)).AcquireAsync(workspace, id, token);

    private static void ValidateLayout(SessionBundleManifest manifest)
    {
        static bool Matches(string? value, string expected) => value?.Replace('\\', '/') == "payload/" + expected;
        if (!Matches(manifest.SessionSnapshotRelativePath, "session.json") || !Matches(manifest.EventsRelativePath, "events.ndjson") ||
            !Matches(manifest.CheckpointsDirectoryRelativePath, "checkpoints") || !Matches(manifest.MutationsDirectoryRelativePath, "mutations"))
            throw new InvalidDataException("Bundle paths must match the version 1 payload layout.");
    }

    private static async Task ReadEventsAsync(string payload, ConversationSession session, List<RuntimeEvent>? events, CancellationToken token)
    {
        var count = 0;
        var path = Path.Combine(payload, "events.ndjson");
        // Older bundles for newly created sessions can have no event file.
        if (!File.Exists(path))
        {
            EnsureHistoryPresent(session, count);
            return;
        }
        await foreach (var line in File.ReadLinesAsync(path, token).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            RuntimeEvent? item;
            try
            {
                item = JsonSerializer.Deserialize(line, ProtocolJsonContext.Default.RuntimeEvent);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                // A crash mid-append leaves a torn line in the log for good. The event store skips it, so it must not
                // make the session impossible to export or import.
                continue;
            }

            if (item is null || item.SessionId != session.Id) throw new InvalidDataException("Invalid event in session bundle.");
            count++;
            events?.Add(item);
        }
        EnsureHistoryPresent(session, count);
    }

    private static void EnsureHistoryPresent(ConversationSession session, int count)
    {
        if (count == 0 && (session.LastCheckpointId is not null || session.ActiveTurnId is not null))
            throw new InvalidDataException("The session snapshot references a turn but its event log is empty.");
    }

    private static async Task ValidateArtifactsAsync(string payload, ConversationSession session, CancellationToken token)
    {
        var checkpoints = await ValidateDirectoryAsync("checkpoints", ProtocolJsonContext.Default.RuntimeCheckpoint,
            (RuntimeCheckpoint item) => (item.Id, item.SessionId)).ConfigureAwait(false);
        if (session.LastCheckpointId is { } last && !checkpoints.Contains(last))
            throw new InvalidDataException("The snapshot's last checkpoint is missing.");
        var mutations = await ValidateDirectoryAsync("mutations", ProtocolJsonContext.Default.MutationSetDocument,
            (MutationSetDocument item) => (item.Id, item.SessionId)).ConfigureAwait(false);
        var undo = UndoRedoStateHelper.Parse(session.Metadata);
        if (undo.IsCorrupt || undo.State.MutationHistory.Concat(undo.State.RedoStack).Any(id => !mutations.Contains(id)))
            throw new InvalidDataException("The bundle's undo history is incomplete.");
        await ValidateDirectoryAsync("artifacts", ProtocolJsonContext.Default.ToolOutputArtifact,
            (ToolOutputArtifact item) => (item.Id, item.SessionId)).ConfigureAwait(false);

        async Task<HashSet<string>> ValidateDirectoryAsync<T>(string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
            Func<T, (string Id, string SessionId)> identity)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var directory = Path.Combine(payload, name);
            if (!Directory.Exists(directory)) return ids;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                await using var stream = File.OpenRead(file);
                var item = await JsonSerializer.DeserializeAsync(stream, type, token).ConfigureAwait(false);
                if (item is null || identity(item) != (Path.GetFileNameWithoutExtension(file), session.Id))
                    throw new InvalidDataException($"Invalid session artifact in {name}.");
                ids.Add(identity(item).Id);
            }
            return ids;
        }
    }

    private async Task CopyArtifactsAsync(string source, string destination, CancellationToken token, bool isRoot = false)
    {
        if (!Directory.Exists(source)) return;
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Session bundles cannot include linked directories.");
        Directory.CreateDirectory(destination);
        foreach (var file in fileSystem.EnumerateFiles(source, "*"))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if ((isRoot && name is ("session.json" or "events.ndjson" or SessionUpdateScope.OverlayFileName))
                || name.EndsWith(".lock", StringComparison.Ordinal)) continue;
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Session bundles cannot include linked files.");
            await fileSystem.CopyFileAsync(file, Path.Combine(destination, name), token).ConfigureAwait(false);
        }
        foreach (var directory in fileSystem.EnumerateDirectories(source))
            await CopyArtifactsAsync(directory, Path.Combine(destination, Path.GetFileName(directory)), token).ConfigureAwait(false);
    }
}
