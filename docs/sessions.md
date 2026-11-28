# Sessions

SharpClaw persists **per-workspace** conversation state under **`.sharpclaw/`** at the workspace root.

## Layout

Resolved by **`IRuntimeStoragePathResolver`** (`src/SharpClaw.Code.Infrastructure/Services/RuntimeStoragePathResolver.cs`), which also validates session and checkpoint IDs as single path segments. Embedded hosts with a storage root or tenant use a host-scoped root instead of `{workspace}/.sharpclaw`:

| Path | Purpose |
|------|---------|
| `{workspace}/.sharpclaw/sessions/{sessionId}/session.json` | **Snapshot** of **`ConversationSession`** (JSON via **`ProtocolJsonContext.ConversationSession`**) |
| `{workspace}/.sharpclaw/sessions/{sessionId}/events.ndjson` | **Append-only** newline-delimited **`RuntimeEvent`** JSON |
| `{workspace}/.sharpclaw/sessions/{sessionId}/checkpoints/` | Optional checkpoint JSON files (`ICheckpointStore`) |
| `{workspace}/.sharpclaw/sessions/{sessionId}/mutations/{id}.json` | **Mutation sets** for checkpoint-backed **`/undo`** / **`/redo`** (`MutationSetDocument`) |
| `{workspace}/.sharpclaw/active-session.json` | **Workspace attachment** — which session id is preferred when none is passed explicitly |

Creating a session ensures **`.sharpclaw`** exists (`ConversationRuntime.CreateSessionAsync`).

## Upgrading tenant storage

Workspace and user storage use a directory under `tenants-v2` for each tenant. Its name combines up to 24 characters of the old display slug with the full SHA-256 digest of the exact UTF-8 tenant ID. For example, `team+a` and `team-a` have distinct directories. The previous layout could assign both IDs the same slug.

1. Stop all hosts using the storage before upgrading. Session turn locks have moved to `turn-locks/{sessionId}.lock` so they stay in place during a bundle replacement.
2. Back up the old workspace and user storage, including any SQLite WAL and SHM files. The runtime reports both the legacy directory and the destination when migration is needed.
3. Verify ownership against your host's tenant registry or backups. If a legacy directory belonged to one tenant, copy it to that tenant's reported destination. If tenants shared the slug, restore each tenant's verified records separately. For a tenant with no prior records, create the empty destination after checking ownership.
4. Apply the same check to the user profile storage and every workspace storage root in use. Verify session lists and memory under each tenant before restarting writers. Retain the offline backup until verification is complete.

## Abstractions

- **`ISessionStore`** — `SaveAsync`, `GetByIdAsync`, `GetLatestAsync`, `ListAllAsync` (implementation: **`FileSessionStore`**).
- **`IMutationSetStore`** — durable **`MutationSetDocument`** payloads under **`mutations/`** (**`FileMutationSetStore`**).
- **`IWorkspaceSessionAttachmentStore`** — reads/writes **`active-session.json`** (**`FileWorkspaceSessionAttachmentStore`**).
- **`IEventStore`** — `AppendAsync`, `AppendRangeAsync`, `ReadAllAsync` (implementations: **`NdjsonEventStore`**, **`SqliteEventStore`**, selected per host by **`HostAwareEventStore`**).
- **`IRuntimeEventPersistence`** — bridges telemetry to the event store (**`EventStoreRuntimeEventPersistence`**).

When **`IRuntimeEventPublisher.PublishAsync`** is called with **`RuntimeEventPublishOptions`** that request persistence (see **`ToolExecutor`** / runtime), events are appended to **`events.ndjson`** for the active session.

## CLI inspection

```bash
dotnet run --project src/SharpClaw.Code.Cli -- session show
dotnet run --project src/SharpClaw.Code.Cli -- session show --id <sessionId>
```

REPL slash command: **`/session`** (optional session id argument) maps to the same **`InspectSessionAsync`** path.

Output includes **Protocol** **`SessionInspectionReport`** in JSON mode (includes optional **`UndoRedo`** snapshot when mutation state exists).

## Multi-session

- **`session list`** — machine-readable rows (`SessionSummaryRow`) with attachment markers.
- **`session attach --id`** / **`session detach`** — updates **`active-session.json`**; also use global **`--session`** on prompts.
- **Lineage** — fork metadata remains on **`ConversationSession`**; listing is ordered by `UpdatedAtUtc`.

## Undo / redo

SharpClaw records **file mutations** from successful tool runs (`write_file`, `edit_file`) into **mutation sets** keyed by checkpoint id. Undo/redo state is stored in session metadata (`SharpClawWorkflowMetadataKeys.UndoRedoStateJson`).

```bash
dotnet run --project src/SharpClaw.Code.Cli -- undo
dotnet run --project src/SharpClaw.Code.Cli -- redo
dotnet run --project src/SharpClaw.Code.Cli -- undo --id <sessionId>
```

REPL: **`/undo`**, **`/redo`**.

## Portable bundle export / import

Separate from Markdown/JSON transcript export:

```bash
dotnet run --project src/SharpClaw.Code.Cli -- session bundle --out ./snap.zip
dotnet run --project src/SharpClaw.Code.Cli -- session import --from ./snap.zip
dotnet run --project src/SharpClaw.Code.Cli -- session import --from ./snap.zip --replace --attach
```

Schema 1.0 bundles include the session snapshot, ordered event history, checkpoints, and session artifacts. The filesystem and SQLite stores can each export and import this format. Choose the destination backend with `--session-store`. To import the same ID into both backends, use separate workspaces or storage roots because the backends share an artifact directory.

Import validates the manifest and staged payload before taking the session lock and replacing live data. SQLite commits the snapshot and events in one transaction. A recovery record protects the previous artifact directory until installation completes. If a host exits during replacement, resuming a prompt by session ID or retrying the import recovers the interrupted installation. `--attach` sets the active session after a successful import.

REPL: **`/session import <pathToZip>`** (no flags; use CLI for **`--replace`** / **`--attach`**).

## IDE bridge (local)

Local JSON-lines ingress for **`EditorContextPayload`** (feeds **`RunPromptRequest`** metadata via **`IEditorContextIngress`**). Pick one transport:

```bash
# TCP (default): loopback only
dotnet run --project src/SharpClaw.Code.Cli -- bridge listen --port 17337

# Unix domain socket (macOS / Linux; also supported on recent Windows with a filesystem path)
dotnet run --project src/SharpClaw.Code.Cli -- bridge listen --unix-socket /tmp/sharpclaw-bridge.sock

# Named pipe (Windows only)
dotnet run --project src/SharpClaw.Code.Cli -- bridge listen --pipe SharpClawBridge
```

Send one JSON object per line (see **`EditorContextPayload`** in Protocol).

## In-memory vs durable

**`SessionApprovalMemory`** (permissions) is **process-lifetime only** — not the same as durable session files.
