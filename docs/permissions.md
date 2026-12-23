# Permissions

## Modes

**`PermissionMode`** (Protocol) is selected via CLI **`--permission-mode`** (`GlobalCliOptions`):

| CLI value (examples) | Enum |
|----------------------|------|
| `readOnly`, `read-only` | **`ReadOnly`** |
| `workspaceWrite`, `workspace-write`, `prompt`, `autoApproveSafe`, … | **`WorkspaceWrite`** |
| `dangerFullAccess`, `danger-full-access`, `fullTrust`, … | **`DangerFullAccess`** |

Default: **`WorkspaceWrite`**.

## Bounded auto-approval

The CLI and REPL now support finer-grained approval control without switching all the way to **`DangerFullAccess`**.

- CLI:
  - `--auto-approve shell,network`
  - `--auto-approve-budget 3`
- REPL:
  - `/approvals`
  - `/approvals set shell,promptRead 2`
  - `/approvals reset`

`ApprovalSettings` flow through `RuntimeCommandContext`, `RunPromptRequest`, `ToolExecutionContext`, and `PermissionEvaluationContext`.

Behavior:

- matching scopes are auto-approved only when the current rule/mode path would otherwise ask for approval
- explicit deny rules still win
- remembered approvals still short-circuit before budget consumption
- when the configured auto-approve budget is exhausted, the engine falls back to the normal approval transport

The auto-approve budget is process-local and session-scoped, similar to remembered approvals.

## Policy engine

**`PermissionPolicyEngine`** evaluates **`ToolExecutionRequest`** with **`PermissionEvaluationContext`** by running an ordered list of **`IPermissionRule`** instances:

1. **`WorkspaceBoundaryRule`**
2. **`AllowedToolRule`**
3. **`DangerousShellPatternRule`**
4. **`PluginTrustRule`**
5. **`McpTrustRule`**

Rules return **`PermissionRuleOutcome`**: Abstain, Allow, Deny, or **RequireApproval**.

Mode restrictions and every denial take precedence over approvals or allowances. **ReadOnly** blocks mutations and elevated scopes; Plan/Research also deny mutating operations. `RequiresApproval` is enforced outside DangerFullAccess, except for workspace file writes in WorkspaceWrite. Approval prompts include exact arguments and working directory, and remembered grants are scoped to those arguments. Authenticated hosts revalidate identity on every approval, before any memory or auto-approval shortcut.

WorkspaceWrite allows file writes inside the workspace without a prompt, so unattended runs can edit files. Other tools run only when they do not explicitly require approval. Shell, network, and session operations require approval. Non-rememberable security gates (dangerous shell patterns and plugin processes) cannot use scope auto-approval. A plugin manifest or workspace session file cannot authorize its own executable code. Plugin process tools are blocked in read-only workflows. `web_fetch` uses network scope and restricts connections, DNS answers, and redirects to public HTTP(S) destinations.

The dangerous-shell patterns are an additional approval gate, not an OS sandbox or a complete shell-language classifier. Approved shell commands still execute with the user's OS privileges. Subprocesses have a two-minute deadline and a one-MiB character output cap per stream.

## Approvals

**`IApprovalService`** implementation **`ApprovalService`** delegates to:

- **`ConsoleApprovalService`** when **`PermissionEvaluationContext.IsInteractive`** is **true**
- **`NonInteractiveApprovalService`** otherwise — approvals are **denied** with a fixed reason

**`ConsoleApprovalService`** prints the tool name, scope, prompt, optional “may be remembered” line, and waits for **`y`/`yes`**.

### Authenticated approval transports

Embedded hosts can enable approval identity independently from provider auth. The current runtime supports:

- **trusted-header** mode, where an upstream host supplies subject, tenant, role, and scope headers
- **OIDC** mode, where the embedded/admin HTTP surface validates a bearer token against discovery + JWKS metadata

`ConfiguredApprovalIdentityService` resolves the current `ApprovalPrincipal`, and `AuthenticatedApprovalTransport` approves or denies requests before the console/non-interactive transports are considered.

Two host flags matter:

- `RequireForAdmin`: admin routes must present a valid approval identity
- `RequireAuthenticatedApprovals`: approval-required operations are denied when no valid approval identity is present, even if the caller is otherwise interactive

Authenticated approvals are tenant-bound. If the runtime host context carries `TenantId`, an approval principal with a different tenant is denied before any remembered approval or console fallback path is used.

### Remembered approvals

**`ISessionApprovalMemory`** (**`SessionApprovalMemory`**) stores **approved** decisions in a **process-scoped** dictionary keyed by **`sessionId`** and a composite key (**tool name, scope, source, working directory, originating plugin id/trust, and the exact tool arguments**). Expired entries are ignored, and authenticated hosts revalidate every approval instead of reusing memory.

When a rule returns **`RequireApproval`** with **`CanRememberApproval`**, an approved outcome may be **`Store`**d and reused via **`TryGet`**. In embedded-host flows, the remembered approval remains scoped to the current session and tenant context.

### Auto-approve budget tracking

**`IAutoApprovalBudgetTracker`** (**`AutoApprovalBudgetTracker`**) tracks how many elevated operations have been auto-approved for the current session/tenant key.

When `ApprovalSettings.AutoApproveBudget` is set:

- the first matching operations consume the budget and are auto-approved
- later matching operations are no longer auto-approved and go through the normal approval path

## Tool execution context

**`ToolExecutionContext`** (`src/SharpClaw.Code.Tools/Models/ToolExecutionContext.cs`) carries **`IsInteractive`** (default **true** on the record). Parity tests set **`interactive: true/false`** to exercise approval vs deny paths.

**`ToolExecutor`** passes **`TrustedPluginNames`** and **`TrustedMcpServerNames`** into **`PermissionEvaluationContext`** when supplied.
