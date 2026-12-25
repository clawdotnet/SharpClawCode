using System.Text.Json;
using SharpClaw.Code.Permissions.Abstractions;
using SharpClaw.Code.Permissions.Models;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.Permissions.Services;

/// <summary>
/// Evaluates tool execution requests through ordered permission rules and approval flow.
/// </summary>
public sealed class PermissionPolicyEngine(
    IEnumerable<IPermissionRule> rules,
    IApprovalService approvalService,
    ISessionApprovalMemory sessionApprovalMemory,
    IAutoApprovalBudgetTracker autoApprovalBudgetTracker,
    IApprovalPrincipalAccessor? approvalPrincipalAccessor = null) : IPermissionPolicyEngine
{
    private readonly IPermissionRule[] orderedRules = rules.ToArray();

    /// <inheritdoc />
    public async Task<PermissionDecision> EvaluateAsync(
        ToolExecutionRequest request,
        PermissionEvaluationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (!Enum.IsDefined(context.PermissionMode) || !Enum.IsDefined(context.PrimaryMode))
            return CreateDecision(request.ApprovalScope, context.PermissionMode, false, "Unknown runtime permission or workflow mode.");

        // A rule may tighten policy, but cannot bypass a mode: approval never unlocks what read-only blocks.
        if (TryGetModeHardDenial(request, context) is { } modeDenial)
        {
            return modeDenial;
        }

        // Evaluate every rule so that a later Deny always beats an earlier RequireApproval or Allow.
        PermissionRuleResult? pendingApproval = null;
        foreach (var rule in orderedRules)
        {
            var result = await rule.EvaluateAsync(request, context, cancellationToken).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case PermissionRuleOutcome.Abstain:
                    continue;
                case PermissionRuleOutcome.Allow:
                    continue;
                case PermissionRuleOutcome.Deny:
                    return CreateDecision(request.ApprovalScope, context.PermissionMode, false, result.Reason);
                case PermissionRuleOutcome.RequireApproval:
                    pendingApproval = pendingApproval is null ? result : MergeApprovals(pendingApproval, result);
                    continue;
                default:
                    throw new InvalidOperationException($"Unhandled permission rule outcome '{result.Outcome}'.");
            }
        }

        if (pendingApproval is not null)
        {
            return await ResolveApprovalAsync(request, context, pendingApproval, cancellationToken).ConfigureAwait(false);
        }

        // Workspace-write mode exists to allow workspace edits, so file mutations are settled by the mode below
        // (which also keeps unattended runs working). Every other approval-flagged tool must be approved.
        var modeAllowsFileWrites = context.PermissionMode == PermissionMode.WorkspaceWrite
            && request.ApprovalScope == ApprovalScope.FileSystemWrite;
        if (request.RequiresApproval && !modeAllowsFileWrites && context.PermissionMode != PermissionMode.DangerFullAccess)
        {
            return await ResolveApprovalAsync(request, context,
                PermissionRuleResult.RequireApproval(request.ApprovalScope == ApprovalScope.PromptOutsideWorkspaceRead
                    ? "Reading a file outside the workspace for prompt context requires approval." : "The tool requires approval.", canRememberApproval: true), cancellationToken).ConfigureAwait(false);
        }

        return await EvaluateByModeAsync(request, context, cancellationToken).ConfigureAwait(false);
    }

    private static PermissionRuleResult MergeApprovals(PermissionRuleResult first, PermissionRuleResult second)
        => new(
            PermissionRuleOutcome.RequireApproval,
            CombineReasons(first.Reason, second.Reason),
            CanRememberApproval: first.CanRememberApproval && second.CanRememberApproval,
            AllowAutoApproval: first.AllowAutoApproval && second.AllowAutoApproval);

    private static PermissionDecision? TryGetModeHardDenial(ToolExecutionRequest request, PermissionEvaluationContext context)
    {
        if (context.PermissionMode != PermissionMode.ReadOnly
            || request.ApprovalScope == ApprovalScope.PromptOutsideWorkspaceRead)
        {
            return null;
        }

        var allowedInReadOnly = !request.IsDestructive && request.ApprovalScope is ApprovalScope.ToolExecution;
        return allowedInReadOnly
            ? null
            : CreateDecision(
                request.ApprovalScope,
                context.PermissionMode,
                false,
                $"Permission mode '{context.PermissionMode}' blocks destructive or elevated tools.");
    }

    private async Task<PermissionDecision> EvaluateByModeAsync(
        ToolExecutionRequest request,
        PermissionEvaluationContext context,
        CancellationToken cancellationToken)
    {
        return context.PermissionMode switch
        {
            PermissionMode.ReadOnly => await EvaluateReadOnlyModeAsync(request, context, cancellationToken).ConfigureAwait(false),
            PermissionMode.WorkspaceWrite => request.ApprovalScope switch
            {
                ApprovalScope.ToolExecution when request.RequiresApproval || request.IsDestructive => await ResolveApprovalAsync(
                    request,
                    context,
                    PermissionRuleResult.RequireApproval(
                        $"Tool '{request.ToolName}' is marked as requiring approval or destructive.",
                        canRememberApproval: true),
                    cancellationToken).ConfigureAwait(false),
                ApprovalScope.ToolExecution or ApprovalScope.FileSystemWrite => CreateDecision(
                    request.ApprovalScope,
                    context.PermissionMode,
                    true,
                    "Workspace-write mode allows workspace reads and writes."),
                ApprovalScope.PromptOutsideWorkspaceRead => await ResolveApprovalAsync(
                    request,
                    context,
                    PermissionRuleResult.RequireApproval(
                        "Reading a file outside the workspace for prompt context requires approval.",
                        canRememberApproval: true),
                    cancellationToken).ConfigureAwait(false),
                ApprovalScope.ShellExecution or ApprovalScope.NetworkAccess or ApprovalScope.SessionOperation
                    => await ResolveApprovalAsync(
                        request,
                        context,
                        PermissionRuleResult.RequireApproval("Workspace-write mode requires approval for elevated operations.", canRememberApproval: true),
                        cancellationToken).ConfigureAwait(false),
                _ => CreateDecision(request.ApprovalScope, context.PermissionMode, false, "The requested approval scope is not supported.")
            },
            PermissionMode.DangerFullAccess => CreateDecision(
                request.ApprovalScope,
                context.PermissionMode,
                true,
                "Danger-full-access mode allows the request."),
            _ => CreateDecision(request.ApprovalScope, context.PermissionMode, false, "The permission mode is not supported.")
        };
    }

    private async Task<PermissionDecision> EvaluateReadOnlyModeAsync(
        ToolExecutionRequest request,
        PermissionEvaluationContext context,
        CancellationToken cancellationToken)
    {
        if (request.ApprovalScope == ApprovalScope.PromptOutsideWorkspaceRead)
        {
            return await ResolveApprovalAsync(
                request,
                context,
                PermissionRuleResult.RequireApproval(
                    "Reading a file outside the workspace for prompt context requires approval.",
                    canRememberApproval: true),
                cancellationToken).ConfigureAwait(false);
        }

        var allowed = !request.IsDestructive && request.ApprovalScope is ApprovalScope.ToolExecution;
        return CreateDecision(
            request.ApprovalScope,
            context.PermissionMode,
            allowed,
            allowed
                ? "Read-only mode allows non-destructive tool execution."
                : $"Permission mode '{context.PermissionMode}' blocks destructive or elevated tools.");
    }

    private async Task<PermissionDecision> ResolveApprovalAsync(
        ToolExecutionRequest request,
        PermissionEvaluationContext context,
        PermissionRuleResult ruleResult,
        CancellationToken cancellationToken)
    {
        var approvalKey = CreateApprovalKey(request, context);
        var approvalMemorySessionId = GetApprovalMemorySessionId(context);
        var authenticatedHost = approvalPrincipalAccessor?.CurrentStatus is { Mode: not ApprovalAuthMode.Disabled };
        if (!authenticatedHost && !string.IsNullOrWhiteSpace(approvalMemorySessionId)
            && ruleResult.CanRememberApproval && sessionApprovalMemory.TryGet(approvalMemorySessionId, approvalKey) is { } rememberedEntry && rememberedEntry.Decision.Approved
            && (rememberedEntry.Decision.ExpiresAtUtc is null || rememberedEntry.Decision.ExpiresAtUtc > DateTimeOffset.UtcNow))
        {
            return CreateDecision(
                request.ApprovalScope,
                context.PermissionMode,
                true,
                $"Reused remembered approval for '{request.ToolName}'.");
        }

        if (!authenticatedHost
            && ruleResult.AllowAutoApproval
            && ruleResult.CanRememberApproval
            && TryResolveAutoApproval(request, context, out var autoApprovedDecision))
        {
            return autoApprovedDecision;
        }

        var approvalRequest = new ApprovalRequest(
            Scope: request.ApprovalScope,
            ToolName: request.ToolName,
            Prompt: $"{ruleResult.Reason ?? $"Approval is required for '{request.ToolName}'."}\nTool: {request.ToolName}\nDirectory: {request.WorkingDirectory ?? context.WorkingDirectory}\nArguments: {request.ArgumentsJson}",
            RequestedBy: "permission-policy-engine",
            CanRememberDecision: ruleResult.CanRememberApproval);

        var approvalDecision = await approvalService.RequestApprovalAsync(approvalRequest, context, cancellationToken).ConfigureAwait(false);
        if (!authenticatedHost && !string.IsNullOrWhiteSpace(approvalMemorySessionId) && approvalDecision.Approved && ruleResult.CanRememberApproval && approvalDecision.RememberForSession)
        {
            sessionApprovalMemory.Store(approvalMemorySessionId, approvalKey, new ApprovalMemoryEntry(approvalDecision));
        }

        return CreateDecision(
            request.ApprovalScope,
            context.PermissionMode,
            approvalDecision.Approved,
            CombineReasons(ruleResult.Reason, approvalDecision.Reason));
    }

    private bool TryResolveAutoApproval(
        ToolExecutionRequest request,
        PermissionEvaluationContext context,
        out PermissionDecision decision)
    {
        decision = default!;

        var settings = context.ApprovalSettings;
        if (settings is null
            || settings.AutoApproveScopes.Count == 0
            || !settings.AutoApproveScopes.Contains(request.ApprovalScope))
        {
            return false;
        }

        if (settings.AutoApproveBudget is not { } budget)
        {
            decision = CreateDecision(
                request.ApprovalScope,
                context.PermissionMode,
                true,
                $"Auto-approved '{request.ToolName}' for scope '{request.ApprovalScope}' via session settings.");
            return true;
        }

        if (autoApprovalBudgetTracker.TryConsume(context, request.ApprovalScope, budget, out var remainingBudget))
        {
            decision = CreateDecision(
                request.ApprovalScope,
                context.PermissionMode,
                true,
                $"Auto-approved '{request.ToolName}' for scope '{request.ApprovalScope}' via session settings. Remaining budget: {remainingBudget}.");
            return true;
        }

        return false;
    }

    private static PermissionDecision CreateDecision(ApprovalScope scope, PermissionMode mode, bool isAllowed, string? reason)
        => new(scope, mode, isAllowed, reason, DateTimeOffset.UtcNow);

    private static string? CombineReasons(string? primaryReason, string? secondaryReason)
    {
        if (string.IsNullOrWhiteSpace(primaryReason))
        {
            return secondaryReason;
        }

        if (string.IsNullOrWhiteSpace(secondaryReason) || string.Equals(primaryReason, secondaryReason, StringComparison.Ordinal))
        {
            return primaryReason;
        }

        return $"{primaryReason} {secondaryReason}";
    }

    // Session-local key for remembered approvals; plugin id and manifest trust avoid cross-plugin/tier reuse.
    private static string CreateApprovalKey(ToolExecutionRequest request, PermissionEvaluationContext context)
    {
        var trustSegment = context.ToolOriginatingPluginTrust is { } trust
            ? trust.ToString()
            : string.Empty;
        var pathSegment = request.ApprovalScope == ApprovalScope.PromptOutsideWorkspaceRead
            ? TryReadPathArgument(request.ArgumentsJson)
            : string.Empty;
        return string.Join(
            "::",
            request.ToolName,
            request.ApprovalScope,
            context.SourceKind,
            context.SourceName ?? string.Empty,
            context.TenantId ?? string.Empty,
            request.WorkingDirectory ?? string.Empty,
            context.ToolOriginatingPluginId ?? string.Empty,
            trustSegment,
            pathSegment,
            request.ArgumentsJson);
    }

    private static string GetApprovalMemorySessionId(PermissionEvaluationContext context)
        => string.IsNullOrWhiteSpace(context.TenantId)
            ? context.SessionId
            : $"{context.TenantId}::{context.SessionId}";

    private static string TryReadPathArgument(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.TryGetProperty("path", out var pathElement)
                   && pathElement.ValueKind == JsonValueKind.String
                ? pathElement.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
