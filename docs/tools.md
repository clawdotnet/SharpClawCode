# Tools

## Registry

**`IToolRegistry`** (`src/SharpClaw.Code.Tools/Abstractions/IToolRegistry.cs`) exposes:

- **`ListAsync`**, **`SearchAsync`**, **`GetRequiredAsync`** (all **`async`**; plugin tools are loaded with **`CancellationToken`**)

**`ToolRegistry`** merges:

1. All **`ISharpClawTool`** instances registered in DI (built-ins).
2. Optional **plugin** tool descriptors from **`IPluginManager.ListToolDescriptorsAsync`** wrapped as **`PluginToolProxyTool`** (only for enabled plugins — see `PluginManager`).

Registration: **`ToolsServiceCollectionExtensions.AddSharpClawTools`**.

## Execution and permissions

**`ToolExecutor`** (`IToolExecutor`):

1. Resolves the tool.
2. Builds **`ToolExecutionRequest`** + **`PermissionEvaluationContext`** (includes **`PluginToolSource`** when applicable).
3. Publishes **`ToolStartedEvent`**, **`PermissionRequestedEvent`**, **`PermissionResolvedEvent`**, **`ToolCompletedEvent`** through **`IRuntimeEventPublisher`** when registered.
4. Calls **`IPermissionPolicyEngine.EvaluateAsync`**; on allow, **`ISharpClawTool.ExecuteAsync`**.

## Built-in tools (current DI registration)

From **`ToolsServiceCollectionExtensions`**:

| Tool | Constant / name |
|------|------------------|
| Read file | **`ReadFileTool.ToolName`** |
| Write file | **`WriteFileTool.ToolName`** |
| Edit file | **`EditFileTool.ToolName`** |
| Read snapshot | **`ReadFileSnapshotTool.ToolName`** (`read_file_snapshot`) |
| Preview snapshot edit | **`PreviewFileSnapshotTool.ToolName`** (`preview_file_snapshot`) |
| Edit snapshot | **`EditFileSnapshotTool.ToolName`** (`edit_file_snapshot`) |
| Glob search | **`GlobSearchTool.ToolName`** |
| Grep search | **`GrepSearchTool.ToolName`** |
| Bash / shell | **`BashTool.ToolName`** |
| Web search | **`WebSearchTool`** |
| Web fetch | **`WebFetchTool`** |
| Tool search | **`ToolSearchTool.ToolName`** (`tool_search`) |

Built-ins are registered as **`ISharpClawTool`** singletons; some also expose their concrete type through DI.

### Web fetch safety

`web_fetch` only contacts public unicast addresses. Loopback, private (RFC 1918), carrier-grade NAT, link-local
(including the `169.254.169.254` cloud metadata endpoint), unique-local IPv6, documentation, IPv4-embedding IPv6 transition and multicast targets are refused. The
check runs when each connection opens and connects to the vetted address, so redirects and DNS rebinding cannot
bypass it. Only `http`/`https` URLs are accepted, and response bodies are truncated after 5 MB.

Configure under `SharpClaw:Web:Fetch`:

| Setting | Default | Meaning |
|---------|---------|---------|
| `AllowPrivateNetworkAccess` | `false` | Allow non-public targets (for example a local dev server). Also re-enables the system proxy. |
| `MaxResponseBytes` | `5242880` | Maximum body bytes read before truncating. |

## Authoring a built-in tool

1. Subclass **`SharpClawToolBase`** (`src/SharpClaw.Code.Tools/BuiltIn/SharpClawToolBase.cs`).
2. Implement **`Definition`** as **`ToolDefinition`** (name, description, **`ApprovalScope`**, **`RequiresApproval`**, **`IsDestructive`**, input type name, tags).
3. Implement **`ExecuteAsync`**: parse arguments with **`DeserializeArguments<T>`**, return **`CreateSuccessResult`** / **`CreateFailureResult`**.
4. Register in **`ToolsServiceCollectionExtensions.AddSharpClawTools`**:
   - **`services.AddSingleton<YourTool>();`**
   - **`services.AddSingleton<ISharpClawTool>(sp => sp.GetRequiredService<YourTool>());`**

Use **Protocol** types for stable payloads where appropriate; tool JSON helpers live in **`ToolJson`** (`Tools/Utilities`).

## CLI / agent usage

- **`tool_search`** queries **`IToolRegistry.SearchAsync`**.
- **`AgentFrameworkBridge`** supplies registered tool definitions to **`ProviderBackedAgentKernel`**. Its tool loop dispatches calls through **`ToolCallDispatcher`** and the permission-aware **`IToolExecutor`**, including snapshot editing.

See [permissions.md](permissions.md) for gates on destructive and elevated tools.

Compiler-backed .NET tools are described in [.NET intelligence](dotnet-intelligence.md). They share normal tool discovery, explicit schemas, and a separate execution decision before cold MSBuild evaluation.

The permission-gated `verify_workspace` tool and CLI/REPL equivalents are documented in [Verification](verification.md).

Use `read_file_snapshot` to read bounded line windows, `preview_file_snapshot` to review exact before/after fragments, and `edit_file_snapshot` to apply a batch. Passing the preview ID to the write tool binds the apply request to the reviewed file and result. Successful writes participate in the mutation journal. Existing file-tool contracts are unchanged. See [snapshot editing](interactive-runtime.md#snapshot-aware-editing) for schemas, newline handling, and publication guarantees.

Runtime provider context uses bounded previews for large tool results while retaining complete results and events. The permission-aware `read_tool_output` tool retrieves full text from session artifacts. See [runtime resilience](interactive-runtime.md#bounded-tool-output-and-overflow-recovery).
