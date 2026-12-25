using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Protocol.Abstractions;

namespace SharpClaw.Code.Infrastructure.Services;

/// <inheritdoc />
/// <param name="pathService">Path service.</param>
/// <param name="userProfilePaths">User profile paths.</param>
/// <param name="hostContextAccessor">Host context accessor.</param>
/// <param name="caseInsensitivePaths">
/// Whether workspace paths compare case-insensitively when deriving hosted storage keys.
/// Defaults to <see langword="true"/> on Windows.
/// </param>
public sealed class RuntimeStoragePathResolver(
    IPathService pathService,
    IUserProfilePaths userProfilePaths,
    IRuntimeHostContextAccessor hostContextAccessor,
    bool? caseInsensitivePaths = null) : IRuntimeStoragePathResolver
{
    private const string AliasSuffix = ".alias";
    private const string SessionStoreDatabaseFileName = "session-store.db";
    private static readonly TimeSpan AliasLockTimeout = TimeSpan.FromSeconds(10);
    private static readonly Regex WorkspaceKeyPattern = new("^(?<slug>.+)-(?<hash>[0-9a-f]{12})$", RegexOptions.CultureInvariant);

    private readonly bool foldPathCase = caseInsensitivePaths ?? OperatingSystem.IsWindows();

    // Hosted roots already settled in this process, keyed by the case-folded root path.
    private readonly ConcurrentDictionary<string, string> settledHostedRoots = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string GetSharpClawRoot(string workspacePath)
    {
        var workspace = pathService.GetFullPath(workspacePath);
        var hostContext = hostContextAccessor.Current;
        var baseRoot = string.IsNullOrWhiteSpace(hostContext?.StorageRoot)
            ? workspace
            : ResolveHostedWorkspaceRoot(pathService.GetFullPath(hostContext.StorageRoot!), workspace);

        var sharpClawRoot = pathService.Combine(baseRoot, ".sharpclaw");
        return string.IsNullOrWhiteSpace(hostContext?.TenantId)
            ? sharpClawRoot
            : GetTenantRoot(sharpClawRoot, hostContext!.TenantId!);
    }

    /// <inheritdoc />
    public string GetSessionsRoot(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "sessions");

    /// <inheritdoc />
    public string GetSessionRoot(string workspacePath, string sessionId)
        => pathService.Combine(GetSessionsRoot(workspacePath), RequireSingleSegment(sessionId, nameof(sessionId)));

    /// <inheritdoc />
    public string GetSessionSnapshotPath(string workspacePath, string sessionId)
        => pathService.Combine(GetSessionRoot(workspacePath, sessionId), "session.json");

    /// <inheritdoc />
    public string GetSessionTurnLockPath(string workspacePath, string sessionId)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "turn-locks", RequireSingleSegment(sessionId, nameof(sessionId)) + ".lock");

    /// <inheritdoc />
    public string GetEventsPath(string workspacePath, string sessionId)
        => pathService.Combine(GetSessionRoot(workspacePath, sessionId), "events.ndjson");

    /// <inheritdoc />
    public string GetCheckpointsRoot(string workspacePath, string sessionId)
        => pathService.Combine(GetSessionRoot(workspacePath, sessionId), "checkpoints");

    /// <inheritdoc />
    public string GetCheckpointPath(string workspacePath, string sessionId, string checkpointId)
        => pathService.Combine(GetCheckpointsRoot(workspacePath, sessionId), $"{RequireSingleSegment(checkpointId, nameof(checkpointId))}.json");

    /// <inheritdoc />
    public string GetMutationsRoot(string workspacePath, string sessionId)
        => pathService.Combine(GetSessionRoot(workspacePath, sessionId), "mutations");

    /// <inheritdoc />
    public string GetMutationSetPath(string workspacePath, string sessionId, string mutationSetId)
        => pathService.Combine(GetMutationsRoot(workspacePath, sessionId), $"{RequireSingleSegment(mutationSetId, nameof(mutationSetId))}.json");

    /// <inheritdoc />
    public string GetWorkspaceActiveSessionPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "active-session.json");

    /// <inheritdoc />
    public string GetSharesRoot(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "shares");

    /// <inheritdoc />
    public string GetShareSnapshotPath(string workspacePath, string shareId)
        => pathService.Combine(GetSharesRoot(workspacePath), $"{RequireSingleSegment(shareId, nameof(shareId))}.json");

    /// <inheritdoc />
    public string GetWorkspaceTodosPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "tasks.json");

    /// <inheritdoc />
    public string GetWorkspaceTodosLockPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), ".tasks.lock");

    /// <inheritdoc />
    public string GetWorkspaceKnowledgeRoot(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "knowledge");

    /// <inheritdoc />
    public string GetExportsRoot(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "exports");

    /// <inheritdoc />
    public string GetTelemetryRoot(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "telemetry");

    /// <inheritdoc />
    public string GetScheduledPromptsPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "scheduled-prompts.json");

    /// <inheritdoc />
    public string GetScheduledPromptsLockPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), ".scheduled-prompts.lock");

    /// <inheritdoc />
    public string GetEvolutionProposalsPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "evolution-proposals.json");

    /// <inheritdoc />
    public string GetEvolutionProposalsLockPath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), ".evolution-proposals.lock");

    /// <inheritdoc />
    public string GetUsageMeteringDatabasePath(string workspacePath)
        => pathService.Combine(GetTelemetryRoot(workspacePath), "usage-metering.db");

    /// <inheritdoc />
    public string GetSessionStoreDatabasePath(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), SessionStoreDatabaseFileName);

    /// <inheritdoc />
    public string GetToolPackagesRoot(string workspacePath)
        => pathService.Combine(GetSharpClawRoot(workspacePath), "tool-packages");

    /// <inheritdoc />
    public string GetExtractedToolPackageRoot(string workspacePath, string packageId, string version)
        => pathService.Combine(
            GetToolPackagesRoot(workspacePath),
            "extracted",
            $"{SanitizeSegment(packageId)}-{SanitizeSegment(version)}");

    /// <inheritdoc />
    public string GetUserSharpClawRoot()
    {
        var root = userProfilePaths.GetUserSharpClawRoot();
        var hostContext = hostContextAccessor.Current;
        return string.IsNullOrWhiteSpace(hostContext?.TenantId)
            ? root
            : GetTenantRoot(root, hostContext!.TenantId!);
    }

    private string GetTenantRoot(string root, string tenantId)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tenantId)));
        var slug = SanitizeSegment(tenantId);
        var destination = pathService.Combine(root, "tenants-v2", $"{slug[..Math.Min(slug.Length, 24)]}-{hash}");
        var legacy = pathService.Combine(root, "tenants", slug);
        if (!Directory.Exists(destination) && Directory.Exists(legacy))
        {
            throw new InvalidOperationException(
                $"Legacy tenant storage requires an ownership check. See docs/sessions.md before migrating '{legacy}' to '{destination}'.");
        }

        return destination;
    }

    private string ResolveHostedWorkspaceRoot(string storageRoot, string workspace)
    {
        var workspacesRoot = pathService.Combine(storageRoot, "workspaces");
        var foldedKey = BuildWorkspaceKey(workspace, foldCase: true);
        var current = pathService.Combine(workspacesRoot, foldedKey);
        if (!foldPathCase)
        {
            return pathService.Combine(workspacesRoot, BuildWorkspaceKey(workspace, foldCase: false));
        }

        if (settledHostedRoots.TryGetValue(current, out var settled))
        {
            return settled;
        }

        var resolved = ResolveFoldedHostedRoot(workspacesRoot, foldedKey, current, workspace);
        return settledHostedRoots.GetOrAdd(current, resolved);
    }

    /// <summary>
    /// Before keys were case-folded, "C:\Work\Repo" and "c:\work\repo" hashed to different directories, so a
    /// root may exist under the exact-case key of whichever spelling first created it. That root is adopted for
    /// every spelling through an alias file written once, under a lock, next to the folded key. The legacy
    /// directory is never moved, so processes still using it (including older versions) are not disturbed.
    /// </summary>
    private string ResolveFoldedHostedRoot(string workspacesRoot, string foldedKey, string current, string workspace)
    {
        if (!Directory.Exists(workspacesRoot))
        {
            return current;
        }

        if (TryReadSettledRoot(workspacesRoot, foldedKey, current) is { } fast)
        {
            return fast;
        }

        using var migrationLock = AcquireAliasLock(pathService.Combine(workspacesRoot, $".{foldedKey}{AliasSuffix}.lock"));
        if (TryReadSettledRoot(workspacesRoot, foldedKey, current) is { } settled)
        {
            return settled;
        }

        var legacyRoots = FindLegacyRoots(workspacesRoot, foldedKey, workspace);
        if (legacyRoots.Count > 1)
        {
            throw new InvalidOperationException(
                $"Workspace '{workspace}' matches several hosted storage directories created before workspace keys ignored "
                + $"path case: {string.Join(", ", legacyRoots)}. Merge them into one, or write the chosen directory's name to "
                + $"'{pathService.Combine(workspacesRoot, foldedKey + AliasSuffix)}'.");
        }

        if (legacyRoots.Count == 0)
        {
            return current;
        }

        WriteAlias(pathService.Combine(workspacesRoot, foldedKey + AliasSuffix), legacyRoots[0]);
        return pathService.Combine(workspacesRoot, legacyRoots[0]);
    }

    /// <summary>
    /// Returns the folded root if it exists, else the directory an alias names; <see langword="null"/> when neither
    /// is settled yet.
    /// </summary>
    private string? TryReadSettledRoot(string workspacesRoot, string foldedKey, string current)
    {
        if (Directory.Exists(current))
        {
            return current;
        }

        var aliasPath = pathService.Combine(workspacesRoot, foldedKey + AliasSuffix);
        string target;
        try
        {
            if (!File.Exists(aliasPath))
            {
                return null;
            }

            target = File.ReadAllText(aliasPath).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (!WorkspaceKeyPattern.IsMatch(target)
            || target.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            throw new InvalidOperationException($"Hosted workspace alias '{aliasPath}' does not name a workspace directory.");
        }

        var targetRoot = pathService.Combine(workspacesRoot, target);
        if (!Directory.Exists(targetRoot))
        {
            throw new InvalidOperationException(
                $"Hosted workspace alias '{aliasPath}' names '{target}', which no longer exists. Restore it or delete the alias.");
        }

        return targetRoot;
    }

    /// <summary>
    /// Lists directories created under an exact-case key for a spelling of <paramref name="workspace"/>. A directory
    /// counts only if its hash is the exact-case hash of the current spelling, or of a workspace path recorded in
    /// one of its sessions that equals this workspace ignoring case; a different workspace with the same folder
    /// name is never adopted.
    /// </summary>
    private List<string> FindLegacyRoots(string workspacesRoot, string foldedKey, string workspace)
    {
        var normalized = TrimSeparators(pathService.GetFullPath(workspace));
        var slug = WorkspaceKeyPattern.Match(foldedKey).Groups["slug"].Value;
        var exactKey = BuildWorkspaceKey(workspace, foldCase: false);
        var matches = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(workspacesRoot))
        {
            var name = Path.GetFileName(directory);
            var match = WorkspaceKeyPattern.Match(name);
            if (!match.Success
                || string.Equals(name, foldedKey, StringComparison.Ordinal)
                || !string.Equals(match.Groups["slug"].Value, slug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, exactKey, StringComparison.Ordinal)
                || EnumerateRecordedWorkspacePaths(directory).Any(recorded =>
                    string.Equals(TrimSeparators(recorded), normalized, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(BuildWorkspaceKey(recorded, foldCase: false), name, StringComparison.Ordinal)))
            {
                matches.Add(name);
            }
        }

        matches.Sort(StringComparer.Ordinal);
        return matches;
    }

    private static IEnumerable<string> EnumerateRecordedWorkspacePaths(string hostedRoot)
    {
        var sharpClawRoot = Path.Combine(hostedRoot, ".sharpclaw");
        if (!Directory.Exists(sharpClawRoot))
        {
            yield break;
        }

        // sessions/<id>/session.json or session-store.db, directly or under tenants(-v2)/<tenant>.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 4,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var snapshot in Directory.EnumerateFiles(sharpClawRoot, "session.json", options))
        {
            string? recorded;
            try
            {
                using var stream = File.OpenRead(snapshot);
                using var document = JsonDocument.Parse(stream);
                recorded = ReadRecordedWorkspacePath(document);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                continue;
            }

            if (recorded is not null)
            {
                yield return recorded;
            }
        }

        foreach (var database in Directory.EnumerateFiles(sharpClawRoot, SessionStoreDatabaseFileName, options))
        {
            foreach (var recorded in ReadDatabaseWorkspacePaths(database))
            {
                yield return recorded;
            }
        }
    }

    /// <summary>Reads the workspace paths of sessions kept in a SQLite session store, without changing it.</summary>
    private static List<string> ReadDatabaseWorkspacePaths(string databasePath)
    {
        var paths = new List<string>();
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload_json FROM sessions;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    using var document = JsonDocument.Parse(reader.GetString(0));
                    if (ReadRecordedWorkspacePath(document) is { } recorded)
                    {
                        paths.Add(recorded);
                    }
                }
                catch (JsonException)
                {
                    // One unreadable session does not hide the others.
                }
            }
        }
        catch (SqliteException)
        {
            // Not a readable session store; the paths found so far still count.
        }

        return paths;
    }

    private static string? ReadRecordedWorkspacePath(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if ((property.NameEquals("workingDirectory") || property.NameEquals("repositoryRoot"))
                && property.Value.ValueKind == JsonValueKind.String)
            {
                var recorded = property.Value.GetString();
                return !string.IsNullOrWhiteSpace(recorded) && Path.IsPathFullyQualified(recorded) ? recorded : null;
            }
        }

        return null;
    }

    private static void WriteAlias(string aliasPath, string target)
    {
        var tempPath = $"{aliasPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, target);
        File.Move(tempPath, aliasPath, overwrite: true);
    }

    private static FileStream AcquireAliasLock(string lockPath)
    {
        var deadline = DateTime.UtcNow + AliasLockTimeout;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            // Windows reports a lock file whose deletion is pending as access denied.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    private static string TrimSeparators(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private string BuildWorkspaceKey(string workspacePath, bool foldCase)
    {
        var normalized = pathService.GetFullPath(workspacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = pathService.GetFileName(normalized);
        var slug = string.IsNullOrWhiteSpace(name) ? "workspace" : SanitizeSegment(name);
        var hashInput = foldCase ? normalized.ToUpperInvariant() : normalized;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput))).ToLowerInvariant()[..12];
        return $"{slug}-{hash}";
    }

    /// <summary>
    /// Rejects identifiers that would leave their storage directory (separators, rooted paths, dot segments).
    /// Session and checkpoint IDs reach this from HTTP routes, ACP parameters, and imported bundles.
    /// </summary>
    private static string RequireSingleSegment(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        // Windows strips trailing dots, so "a." would resolve to another session's directory ("a").
        if (value.EndsWith('.') || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
        {
            throw new ArgumentException($"'{value}' is not a valid identifier; use letters, digits, dots, hyphens, and underscores.", parameterName);
        }

        return value;
    }

    private static string SanitizeSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-');
        }

        var result = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(result) ? "default" : result;
    }
}
