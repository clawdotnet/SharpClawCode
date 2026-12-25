using System.Text.Json;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Protocol.Events;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Sessions.Concurrency;
using SharpClaw.Code.Sessions.Storage;

namespace SharpClaw.Code.Runtime.Export;

/// <summary>Installs a validated payload under the session lock and recovers interrupted directory swaps.</summary>
public sealed class SessionBundleInstaller(IFileSystem files, IRuntimeStoragePathResolver paths,
    FileSessionStore fileSessions, SqliteSessionStore sqliteSessions)
{
    internal const string GenerationKey = "sharpclaw.bundleImportId";

    // Kept outside both the live tree and disposable staging. A process exit can interrupt either rename.
    private sealed record InstallIntent(string Generation, bool HadDirectory, bool Sqlite);

    // Out-of-turn edits (todos, preferences) do not take the turn lock, so the swap also holds the snapshot lock they use.
    internal Task InstallAsync(string workspace, string payload, ConversationSession session, IReadOnlyList<RuntimeEvent> events,
        bool sqlite, bool replace, CancellationToken token)
        => SessionUpdateScope.RunAsync(files, paths, workspace, session.Id, async cancellationToken =>
        {
            await InstallCoreAsync(workspace, payload, session, events, sqlite, replace, cancellationToken).ConfigureAwait(false);
            return true;
        }, token);

    private async Task InstallCoreAsync(string workspace, string payload, ConversationSession session, IReadOnlyList<RuntimeEvent> events,
        bool sqlite, bool replace, CancellationToken token)
    {
        var target = paths.GetSessionRoot(workspace, session.Id);
        var journal = Journal(workspace, session.Id);
        var backup = Path.Combine(journal, "previous");
        var intentPath = Path.Combine(journal, "intent.json");
        var intent = new InstallIntent(session.Metadata![GenerationKey], Directory.Exists(target), sqlite);
        // Both backends use the same artifact directory. Protect the other backend's session even on replacement.
        var hasSqliteSession = File.Exists(paths.GetSessionStoreDatabasePath(workspace)) &&
            await sqliteSessions.GetByIdAsync(workspace, session.Id, token).ConfigureAwait(false) is not null;
        if (sqlite ? File.Exists(paths.GetSessionSnapshotPath(workspace, session.Id)) : hasSqliteSession)
            throw new InvalidOperationException($"Session '{session.Id}' belongs to the other backend. Import into a different workspace or storage root.");
        if (!replace && (intent.HadDirectory || hasSqliteSession))
            throw new InvalidOperationException($"Session '{session.Id}' already exists in this workspace.");

        // Do not expose a second filesystem session when SQLite owns the snapshot and event log.
        if (sqlite)
        {
            File.Delete(Path.Combine(payload, "session.json"));
            File.Delete(Path.Combine(payload, "events.ndjson"));
        }

        Directory.CreateDirectory(paths.GetSessionsRoot(workspace));
        await files.WriteAllTextAsync(intentPath, JsonSerializer.Serialize(intent), token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (intent.HadDirectory) Directory.Move(target, backup);
            Directory.Move(payload, target);
            if (sqlite)
                await sqliteSessions.RestoreAsync(workspace, session, events, replace, token).ConfigureAwait(false);

            var restored = sqlite
                ? await sqliteSessions.GetByIdAsync(workspace, session.Id, CancellationToken.None).ConfigureAwait(false)
                : await fileSessions.GetByIdAsync(workspace, session.Id, CancellationToken.None).ConfigureAwait(false);
            if (restored?.Metadata?.GetValueOrDefault(GenerationKey) != intent.Generation)
                throw new InvalidDataException("The restored session could not be read from the selected backend.");
        }
        finally
        {
            await RecoverAsync(workspace, session.Id).ConfigureAwait(false);
        }
    }

    internal Task RecoverAsync(string workspace, string sessionId)
        => HasPendingInstall(workspace, sessionId)
            ? SessionUpdateScope.RunAsync(files, paths, workspace, sessionId, async _ =>
            {
                await RecoverCoreAsync(workspace, sessionId).ConfigureAwait(false);
                return true;
            }, CancellationToken.None)
            : Task.CompletedTask;

    private async Task RecoverCoreAsync(string workspace, string sessionId)
    {
        var journal = Journal(workspace, sessionId);
        var intentPath = Path.Combine(journal, "intent.json");
        var json = await files.ReadAllTextIfExistsAsync(intentPath, CancellationToken.None).ConfigureAwait(false);
        if (json is null) return;
        var intent = JsonSerializer.Deserialize<InstallIntent>(json) ?? throw new InvalidDataException("Invalid bundle recovery record.");
        var current = intent.Sqlite
            ? await sqliteSessions.GetByIdAsync(workspace, sessionId, CancellationToken.None).ConfigureAwait(false)
            : await fileSessions.GetByIdAsync(workspace, sessionId, CancellationToken.None).ConfigureAwait(false);
        var target = paths.GetSessionRoot(workspace, sessionId);
        var backup = Path.Combine(journal, "previous");
        if (current?.Metadata?.GetValueOrDefault(GenerationKey) != intent.Generation)
        {
            if (Directory.Exists(backup))
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                Directory.Move(backup, target);
            }
            else if (!intent.HadDirectory && Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
        // Retire the journal atomically so interrupted cleanup cannot affect a later restore.
        var retired = journal + "." + Guid.NewGuid().ToString("N");
        Directory.Move(journal, retired);
        Directory.Delete(retired, recursive: true);
    }

    internal bool HasPendingInstall(string workspace, string id)
        => File.Exists(Path.Combine(Journal(workspace, id), "intent.json"));

    private string Journal(string workspace, string id)
        => Path.Combine(paths.GetSharpClawRoot(workspace), "bundle-recovery", Path.GetFileName(paths.GetSessionRoot(workspace, id)));
}
