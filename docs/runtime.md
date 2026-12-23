# Runtime

The **runtime** layer is centered on **`SharpClaw.Code.Runtime`** and especially **`ConversationRuntime`**, which implements:

- Session surface on **`IConversationRuntime`** — create/get session, **`RunPromptAsync`**
- **`IRuntimeCommandService`** — prompt execution plus status, doctor, session inspection, share/unshare, and compaction commands

Registration: `RuntimeServiceCollectionExtensions.AddSharpClawRuntime`.

## Turn execution

**`DefaultTurnRunner`** is the **`ITurnRunner`** implementation used for prompt turns. It:

1. Calls **`IPromptContextAssembler.AssembleAsync`** to build **`PromptContext`** (prompt text, metadata such as resolved **`model`**, and prior-turn conversation history assembled from persisted runtime events).
2. Maps **`RunPromptRequest`** + session into **`AgentRunContext`** (session/turn ids, working directory, permission mode, output format, **`IToolExecutor`**, metadata, and normalized caller interactivity).
3. Invokes **`PrimaryCodingAgent.RunAsync`**.

Before the agent runs, **`ConversationRuntime`** also layers in:

- merged SharpClaw JSONC config (`ISharpClawConfigService`)
- resolved agent defaults (`IAgentCatalogService`)
- persisted active-agent metadata from the session, when present
- auto-share policy checks (`ShareMode.Auto`)

The agent stack is described in [agents.md](agents.md).

## Agent tool loop

The current runtime supports provider-driven tool calling through the normal agent path.

- **`AgentFrameworkBridge`** resolves the effective allowed-tool set from agent metadata.
- It advertises only that filtered tool set to the provider.
- **`ProviderBackedAgentKernel`** runs the provider loop, dispatches tool-use events through **`IToolExecutor`**, and feeds tool results back into the next provider iteration.
- Tool execution still goes through the normal permission engine, so allowlists, approval requirements, plugin trust, MCP trust, and primary-mode mutation restrictions all apply consistently.

This means the model-visible tool surface and the executor-visible tool surface are derived from the same resolved policy input.

## Lifecycle and state

- **`IRuntimeStateMachine`** (`DefaultRuntimeStateMachine`) transitions **`ConversationSession.State`**.
- Failures (including **`ProviderExecutionException`** and cancellation paths) update session state and append **`SessionStateChangedEvent`** (and related events) when **`AppendEventAsync`** runs with persistence enabled.

## Context assembly

**`PromptContextAssembler`** pulls workspace/session-aware data (skills registry, todo state, durable project/user memory, workspace index status, and git context) into the prompt path before the agent runs.

It also includes a compact diagnostics summary from **`IWorkspaceDiagnosticsService`**, which currently surfaces configured diagnostics sources and build-derived findings for .NET workspaces.

Prompt references are resolved before provider execution. Outside-workspace file references are evaluated through the permission engine, and the approval path now respects the normalized caller interactivity mode:

- interactive CLI and REPL callers can participate in approval prompts
- non-interactive surfaces such as ACP and the embedded HTTP server cannot

When the effective **`PrimaryMode`** is **`Spec`**, the assembler appends a structured output contract that requires the model to return machine-readable requirements, design, and task content.

When the effective **`PrimaryMode`** is **`Plan`**, the assembler now appends a deep-planning JSON contract that requires the model to return summary, assumptions, risks, next action, and task data.

Conversation history is rebuilt from persisted session events, including completed primary-turn compaction snapshots and accepted steering. Before provider requests, automatic context maintenance can durably summarize older context while preserving recent complete tool exchanges. It no longer silently truncates history before maintenance. Assistant history prefers the persisted final turn output and only falls back to streamed provider deltas when needed. See [interactive runtime](interactive-runtime.md) for budgets, failure behavior, and live turn control.

Cross-session memory is sourced from:

- manual project instructions such as `SHARPCLAW.md`
- structured project memory stored under `.sharpclaw/knowledge/knowledge.db`
- structured user memory stored under the SharpClaw user root

The runtime injects only compact recall text and index freshness metadata. Detailed retrieval happens through explicit workspace-search tools and ACP/CLI search calls.

## Spec workflow

**`ISpecWorkflowService`** handles the post-processing path for **`spec`** mode:

- parses the model response as structured JSON
- derives a dated slug from the original prompt
- writes:
  - `requirements.md`
  - `design.md`
  - `tasks.md`
- places them under `docs/superpowers/specs/<yyyy-MM-dd>-<slug>/`

Each spec-mode prompt creates a fresh folder. If the same slug already exists, the runtime appends `-2`, `-3`, and so on instead of overwriting an existing spec set.

## Plan workflow

**`IPlanWorkflowService`** handles the post-processing path for **`plan`** mode:

- parses the model response as structured JSON
- persists the latest deep-plan summary and next action into session metadata
- synchronizes planning-owned session todos through **`ITodoService`**
- returns a structured **`PlanExecutionResult`** on the turn result contract

Planning-managed todos are isolated by owner id (`deep-planning`) so manual session todos remain untouched.

## Operational diagnostics

**`OperationalDiagnosticsCoordinator`** runs injectable **`IOperationalCheck`** implementations:

- Workspace, configuration, session store, shell, git, provider auth, local runtime catalog health, MCP registry/host, plugin registry.

Used by **`GetStatusAsync`**, **`RunDoctorAsync`**, and **`InspectSessionAsync`** to build **Protocol** reports (`DoctorReport`, `RuntimeStatusReport`, `SessionInspectionReport`).

`RuntimeStatusReport` now also carries:

- configured diagnostics source count
- current diagnostic error count
- current diagnostic warning count

## Config, agents, and hooks

The parity layer adds several runtime-owned services:

- **`ISharpClawConfigService`** — loads user/workspace `config.jsonc` + `sharpclaw.jsonc` and merges them by precedence
- **`IAgentCatalogService`** — overlays configured specialist agents on top of built-in agents
- **`IConversationCompactionService`** — creates manual `/compact` summaries stored in session metadata and project-scoped summary memory
- **`IAgentContextManager`** — performs automatic provider-context maintenance using durable compaction events; see [interactive runtime](interactive-runtime.md)
- **`IShareSessionService`** — creates and removes self-hosted share snapshots
- **`IHookDispatcher`** — executes configured hook processes for turn/tool/share/server events and exposes hook inspection/testing
- **`ITodoService`** — persists session and workspace todo items under session metadata and `.sharpclaw/tasks.json`
- deep plan mode also uses `ITodoService.SyncManagedSessionTodosAsync(...)` to reconcile planning-owned session tasks
- **`IWorkspaceInsightsService`** — reconstructs durable usage, cost, and execution stats from persisted event logs

These services are intentionally small and runtime-owned rather than separate orchestration subsystems.

## Embedded server

**`IWorkspaceHttpServer`** / **`WorkspaceHttpServer`** expose a minimal local HTTP surface for editor and automation clients.

The server refuses to start unless `SHARPCLAW_SERVER_TOKEN` holds a secret of at least 32 non-whitespace characters, and every endpoint (including `/s/{shareId}`) requires it as `Authorization: Bearer <secret>` or `X-SharpClaw-Server-Token: <secret>`. Use the header form when `Authorization` carries an OIDC approval identity. Requests with an unexpected `Host`, or an `Origin` other than the server itself, are rejected with 403, and request bodies must be `application/json`. Requests cannot choose a tenant: an authenticated principal or a `tenantId` in the body that differs from the host's tenant is rejected with 403. A host without a tenant serves each authenticated principal from that principal's own tenant. Request JSON cannot raise the host's permission mode or leave a host-selected Plan/Research mode, and session IDs must be single path segments.


- `POST /v1/prompt`
- `GET /v1/sessions`
- `GET /v1/sessions/{id}`
- `POST /v1/share/{sessionId}`
- `DELETE /v1/share/{sessionId}`
- `GET /v1/status`
- `GET /v1/doctor`
- `GET /s/{shareId}`

Prompt requests can return JSON or replay the completed runtime event stream as SSE.

The embedded server also exposes a tenant-aware admin/control surface under `/v1/admin`:

- `GET /v1/admin/providers`
- `GET /v1/admin/auth/status`
- `POST /v1/admin/sessions`
- `POST /v1/admin/sessions/{id}/fork`
- `GET /v1/admin/index/status`
- `POST /v1/admin/index/refresh`
- `POST /v1/admin/search`
- `GET /v1/admin/memory`
- `GET /v1/admin/events/recent`
- `GET /v1/admin/events/stream`
- `GET /v1/admin/tool-packages`
- `POST /v1/admin/tool-packages/install`
- `GET /v1/admin/usage/summary`
- `GET /v1/admin/usage/detail`

The admin event stream replays retained events in order, then follows live publications. A subscriber that falls behind the shared ring receives an SSE `gap` event before the connection closes. Reload the affected session from durable storage, then reconnect. The ring size is configured by `RuntimeEventRingBufferCapacity`.

Scheduled hosts sharing a storage root claim each due occurrence before executing the prompt. A host exit after the claim can leave that occurrence unfinished. The next occurrence remains scheduled, and an operator can request a manual run. Pausing, editing, deleting, or recreating a schedule during execution preserves the operator's changes. A failed verification is recorded as a failed schedule run. Custom stores can implement `IAtomicScheduledPromptStore` for native transactions. The scheduler coordinates other stores with a short file lock in the shared storage root.

Admin requests reuse the normalized `RuntimeCommandContext.HostContext`, so tenant id, host id, storage root, and selected session store backend remain consistent between CLI, SDK, and HTTP-hosted invocations.

Usage metering is persisted in a dedicated tenant-aware SQLite store under the resolved storage root. Workspace-local `usage`, `cost`, and `stats` continue to read the existing workspace insights model, while the admin and enterprise CLI surfaces query the normalized metering store for tenant/host reporting.

When approval auth is enabled, HTTP/admin requests resolve approval identity through either trusted headers or OIDC bearer tokens before approval-sensitive operations run. The resolved `ApprovalPrincipal` is then applied to authenticated approval transports and tenant-matching checks.

Webhook and SSE event delivery both use the same `RuntimeEventEnvelope` shape, which freezes the external event contract across in-process streams, HTTP event streams, and configured outbound webhook sinks.

## Hosted service

**`RuntimeCoordinatorHostedServiceAdapter`** is registered as **`IHostedService`** and currently logs start/stop only (placeholder for future lifecycle coordination).

## Key types (file locations)

| Type | Project / path |
|------|----------------|
| `ConversationRuntime` | `src/SharpClaw.Code.Runtime/Orchestration/ConversationRuntime.cs` |
| `DefaultTurnRunner` | `src/SharpClaw.Code.Runtime/Turns/DefaultTurnRunner.cs` |
| `OperationalDiagnosticsCoordinator` | `src/SharpClaw.Code.Runtime/Diagnostics/OperationalDiagnosticsCoordinator.cs` |
| `IRuntimeCommandService` | `src/SharpClaw.Code.Runtime/Abstractions/IRuntimeCommandService.cs` |
| `SharpClawConfigService` | `src/SharpClaw.Code.Runtime/Configuration/SharpClawConfigService.cs` |
| `ShareSessionService` | `src/SharpClaw.Code.Runtime/Workflow/ShareSessionService.cs` |
| `ConversationCompactionService` | `src/SharpClaw.Code.Runtime/Workflow/ConversationCompactionService.cs` |
| `WorkspaceHttpServer` | `src/SharpClaw.Code.Runtime/Server/WorkspaceHttpServer.cs` |

Workspace prompt diagnostics use cached authorized verification results. [Verification](verification.md) describes the shared worker and execution policy.
