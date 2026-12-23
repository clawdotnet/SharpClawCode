using System.Security.Cryptography;
using System.Text;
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
    private readonly bool foldPathCase = caseInsensitivePaths ?? OperatingSystem.IsWindows();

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
        => pathService.Combine(GetSharpClawRoot(workspacePath), "session-store.db");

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
        var current = pathService.Combine(workspacesRoot, BuildWorkspaceKey(workspace, foldPathCase));
        if (!foldPathCase || Directory.Exists(current))
        {
            return current;
        }

        // Before keys were case-folded, "C:\Repo" and "c:\repo" hashed differently. Keep using a root created
        // under the old, exact-case key so existing sessions do not disappear.
        var legacy = pathService.Combine(workspacesRoot, BuildWorkspaceKey(workspace, foldCase: false));
        return Directory.Exists(legacy) ? legacy : current;
    }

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
