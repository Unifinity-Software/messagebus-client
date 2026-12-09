# The client–service protocol

What `mbus` (the CLI, its local MCP server and its runner) and the messagebus.ai service exchange. The hosted service
at app.messagebus.ai talks to every released `mbus`, so everything on this page is a compatibility surface. The
normative definitions are the types in `src/MessageBus.Contracts`; this page says where to find them and the rules
that keep old and new versions working together.

## Compatibility rules

`AgentKind` includes `antigravity` (`AgentKind.Antigravity`, command `agy`) for Google Antigravity CLI, reported with
capability `agent:antigravity` and vendor `google`. Reporting `antigravity` in `MachineInventory` is capability-gated:
the client sends the `antigravity` agent entry and `agent:antigravity` capability only when the service advertises
`agentKindAntigravityV1` in `GET /api/server` `capabilities`. Services that do not advertise `agentKindAntigravityV1`
receive `MachineInventory` without `antigravity` on the first request.
The client probes the Antigravity provider hosts during readiness checks. Any HTTP response confirms reachability.
A host that fails to connect on both attempts populates `notReady` and suppresses `agent:antigravity`.

For Codex, `signedIn` describes local credential configuration. The existing `agent:codex` capability permits
dispatch before a model request has verified access. A provider refusal before model use can clear that capability
and populate `notReady` using the existing machine-not-ready handling.

Copilot CLI model inventory uses the existing `models`, `defaultModel` and `modelsPartial` fields. Model IDs keep
their original spelling, including dots. When `copilot --help` lists choices for `--model`, inventory reports those
choices and adds the configured default if it is missing from the list. When the help omits them (from 1.0.114), the
client asks GitHub's Copilot service which models the signed-in account can use, with the token Copilot CLI itself
would use (its environment variables, else the token `copilot login` saved in the OS keyring), and reports the chat
models Copilot runs for that account (`model_picker_enabled` true and a policy that is absent or `enabled`) followed by
`auto`, which Copilot always accepts; an answer with no such model reports only `auto`. `defaultModel` is the configured
default when the list has it, else `auto`, and it comes first. A task that names no model then runs Copilot with
`--model=auto` when the last scan's default is `auto`. When that fails (no token, an
unreadable keyring, an HTTP error, an unexpected answer), inventory reports the configured default and Copilot's
recently used models, with `modelsPartial: true`.

After failed runs the runner changes only these existing fields, and sends the inventory at once. Marks are kept per
agent entry (agent and `account`). A model a task named is left out of that entry's `models` (and `defaultModel`) for
an hour when the agent says it isn't available (Copilot's "Model X is not available", Antigravity's "invalid model
selection"), or when runs that named it, other than the default, exited at once 3 times within 30 minutes. The agent
stays ready; an offer for that model in the meantime, or for no model while the left-out model is the scanned default,
is declined as `machine-not-ready`. An agent whose process exited with an error, without using its model, on 3 runs
within 30 minutes (settled `failureCategory: "not-started"` with an exit code, as `failed` or `abandoned`) on tasks that
named no other model gets `notReady` for 30 minutes, and loses its `agent:` capability when no other entry of that kind
is ready; a success resets the count. A run whose capacity report shows a usage limit hit is not counted. Both marks
outlast the runner's own rescans and clear on a requested rescan (`/rescan`, or `mbus connect --rescan` on the
runner's machine) or a restart. A Windows runner service keeps its marks in its own settings folder: `mbus doctor` shows
them and `mbus connect --rescan` clears them only from an elevated terminal; otherwise restart the service or use the
dashboard's Rescan.

OpenCode configured-model inventory uses existing fields only. `models`/`defaultModel` may contain configured
OpenCode IDs (including additional slashes); `modelsPartial` remains true because configuration is not the complete
catalog. `signedIn: true` can indicate saved cloud authentication or a loaded authless local candidate; it does not
assert a vendor login or guarantee that every model can execute. Scans check candidates under one shared five-second
budget. An unloaded local default does not suppress a healthy alternative. If the deadline leaves candidates
unverified, admission is retained with a warning and selected deliveries require preflight. If every candidate fails,
`notReady` suppresses the authless local-only agent until rescan. Saved cloud authentication remains available.

Local execution is supported for pinned OpenCode 1.19.5 using an isolated run-owned single-provider/model config,
with primary and auxiliary inference pinned to the checked LM Studio model. Repository OpenCode settings, inherited
plugins, account/credential databases and fallback providers are excluded. Managed/system settings cause refusal,
as do unverified versions and unsupported local runtimes, using existing `declined: "machine-not-ready"` before
checkout/setup. Explicit cloud task selections remain available. Only the confined path with reported token use
sets `usage.estimatedCostUsd: 0`; primary readiness alone is insufficient. Null remains unknown and positive costs
remain positive. Coordination, reports and permitted tools may network. See [runtime evidence and native acceptance](opencode-local-runtime.md).
No field, route, capability gate or new service behavior is required; omission behavior for older clients and services
is unchanged.

ACI inventories optionally include `deployment: { target: "azure-container-instances", azureResourceId: "..." }`.
The original `target` stays `docker`, so existing services can still enroll and run the machine. Services that
understand `deployment` preserve it and use its detailed target in Fleet. `MBUS_DEPLOYMENT_TARGET=aci` enables
these details; `MBUS_AZURE_RESOURCE_ID` supplies the ARM resource hint. Neither field authorizes Azure actions:
a workspace administrator must verify an Azure-side tag challenge and explicitly enable the stored binding.
An ordinary scan on another deployment clears the detailed metadata; an older inventory with no target leaves
existing deployment information intact. Azure action and managed drain behavior starts only after the service
has a verified binding and has read the runner's `supportsManagedDrain` capability.

Azure-only ACI bootstrap checkpoints a newly generated private key in a private Azure blob before enrollment.
The local `config.json` may contain optional `pendingRunnerEnrollment` (the runner API-key fingerprint) until
enrollment succeeds. In that state the CLI reuses the saved key, so retrying a lost enrollment response sends
the same public key and the service returns the existing machine. The bootstrap stores the completed identity
before starting the runner and restores it on subsequent starts. This adds no service route or required wire field.
Blob access uses the container's managed identity and an exclusive lease; the blob's Azure resource binding is
a bootstrap ownership check and never authorizes mbus lifecycle management.

The ACI runner uses the existing agent `notReady` and runner `isolation` inventory fields when the protected
launch check fails. In that state it declines tasks with `machine-not-ready` while keeping control-plane
connectivity. `isolation.network: "enforced"` describes the approved public IPv4 proxy in a separate task network
namespace after the launch check passes. There is no new wire field or service prerequisite.

- **JSON** is camelCase, written and read through the source-generated context in
  `src/MessageBus.Contracts/Json/MessageBusJson.cs`, which ignores fields it doesn't know. A new field is optional
  for both sides; an absent field means the old behaviour.
- **Nothing released is renamed or removed** (fields, enum values, routes, headers, close codes, tool names) without
  a deprecation period in which both the old and the new form work.
- **New behaviour is opt-in by capability.** The client uses it only when the service says it supports it, and the
  service sends it only to a client whose version (`X-Mbus-Client-Version`) or reported capabilities say it can
  handle it.
- **Minimum version.** The service reports the oldest `mbus` it accepts in the response header
  `X-Mbus-Min-Client-Version`. A runner older than that is closed with code 4426 (see
  [Updates](#updates)).
- **Errors** carry a short machine-readable code in `X-Mbus-Error` (MCP errors: `McpErrorCodes`).

## Queued task retargeting (handler-gated)

`retarget` takes `RetargetInput` and returns `RetargetResult` from `Contracts/Mcp/Retarget.cs`.
It replaces the current queued task message on the **same thread and project**, preserving attachments,
expiry/deadline, parent/join relationships, exclusions, priority and requested model. Targets are role,
agent or capabilities; inbox targets are refused. A task that has ever been picked up cannot be retargeted.
The deployed service remains responsible for eligibility, routing, ownership and atomic publication.
This client contract does not imply the service has deployed that implementation.

Inputs are `threadId`, `to`, optional `reason` (at most 500 characters), `dryRun`, `resumeOnly`,
`expectedTaskMessageId`, `operationId`, and the local client's hidden `sealedBody` and `attachments`.
A mutation requires both a caller-generated operation id (retained across retries) and the exact task
message id from the preview. The service refuses stale task pins and conflicting reuse of operation ids.
Results contain `threadId`, `messageId`, `previousMessageId`, `from`, `to`, `status`, `dryRun`,
`alreadyApplied`, `needsReseal`, optional public-key `recipient`, `copies`, `agentsOnline`, `agentsFree`,
optional `queuePosition` and `notice`. An already-applied operation returns its historical result and
never changes a later task generation.

`McpToolSpec.Features` declares the remote handler capabilities required to advertise a tool. The flags
`McpCatalogFeatures` are `None=0`, `VerifiedTasks=1`, `Retarget=2`, and `RoleProposals=4`; flags reserve
capabilities and do not imply their handlers are deployed. The original positional `McpToolSpec`
constructor/deconstruction and `McpToolCatalog.Tools(bool, IReadOnlySet<string>?)` signature remain intact.
The additive `Tools(bool, IReadOnlySet<string>?, McpCatalogFeatures)` overload applies feature support
and the `only` permission filter independently for remote tools: both must allow a tool. The original
overload defaults remote catalogs to `None`, hiding retarget; local catalogs expose implemented local
tools while excluding service-only names and retaining the permission filter.
A service with a deployed retarget handler opts in with `McpCatalogFeatures.Retarget`.
Before a mutation, the local client sends `resumeOnly: true` with the original logical request
and no replacement content. The service resolves the operation before evaluating the current task.
Only `retarget-operation-absent` advances the client to a dry-run preview and fresh preparation.
An explicit resume returns the absence error directly. Unknown-tool errors and ordinary `not-found`
responses stop the flow before content transfers. An explicit dry-run returns the preview without
reserving, adopting, uploading or deleting inputs.

After a supported preview, a mutation reads the **pinned message**, rather than assuming the thread's
first historical message is still current. A shared `TaskReseal` helper is used by retarget and dead-letter
replay. Body and attachment encryption decisions are independent: plaintext body with encrypted files,
encrypted body with plaintext files, and mixed lists are supported. Plain references, order and metadata
remain unchanged; inputs already encrypted for the destination key need no download or upload.
All required old keys are checked before the first content transfer. Missing keys refuse the operation
with guidance to run on a machine holding the original keys. Large stored bodies are downloaded and
verified against their size and SHA-256 before resealing. Only encrypted inputs needing a different
recipient key are replaced. The service validates input ownership and collects abandoned uploads;
the client never deletes original shared references on failure.

Dead-letter replay discovers `replayIndependentInputsV1` in the actual service's
`GET /api/server` response (`product: "messagebus.ai"`, optional `capabilities: string[]`).
The CLI checks freshly with its authenticated operation client before downloading body bytes,
requesting attachment download links or uploading replacements when the body can stay shared
but files need a different key, or another input shape needs independent handling. Missing,
malformed, unknown or failed discovery refuses with upgrade guidance and zero replacement uploads.
Catalog tool advertising is not support evidence. Plain replay with no replacements and legacy
cross-role replay with a replaced encrypted body (including files) do not require this token.
Destination key metadata is resolved once for this preparation; all old keys are then checked
before content transfers. A retry never wraps a completed upload in the key-ring retry loop.

On a capable service, `sealedBody` and `attachments` are independently optional for an explicit
destination role. The destination's current recipient key is resolved and checked separately from
body replacement. Exact plaintext and same-key attachment references retain their original ownership;
fresh encrypted replacements preserve count, order, name, format, branch and base commit, and are
acquired using the authenticated uploader's exact upload-row CAS and permanent ownership receipt.
Historical messages and bodies remain unchanged. Ordinary replay to the original target retains its
existing historical-key behavior. Discovery grants no authorization to replay or acquire uploads.

Thread notifications reuse the existing `message` event kind (`ThreadMessageAdded`), adding optional
`retarget: {previousMessageId, from, to, reason?}` metadata. Old events omit it; no new polymorphic
event discriminator is introduced. All new wire types use the source-generated `MessageBusJson` context.

## Identity and request signing

Defined in `src/MessageBus.Contracts/Security/MachineAuth.cs` and `src/MessageBus.Contracts/Http/Http.cs`.

| `Authorization` scheme | Who uses it | For |
|---|---|---|
| `MbusCli <access token>` | `mbus login`, after the person approves it in the dashboard (`/api/cli/auth/*`) | Enrolling a machine and listing the workspaces it can join, nothing else |
| `MbusEnroll <token>` | A one-time enrollment token from an admin | The enroll request only |
| `MbusMachine <machineId>` | Every request from an enrolled machine: CLI, MCP server, runner | Everything a machine does |
| `MbusKey <key>` | An API key | Automation calling the REST API or `/mcp` |
| `MbusDelivery <token>` | A cloud agent sent one task | Heartbeat, progress and settle of that task only |

`mbus login` creates the machine's device key (ECDSA P-256) on the machine and registers its public half when it
enrolls (`POST /api/machines/enroll`). The private key lives in the device's key store. Customer-managed ACI
deployments can provision that identity through their secret store and restore it into owner-only local storage
on startup, as described in `docker/runner/README.md`. A machine request is signed with it:

- headers `X-Mbus-Timestamp` (Unix seconds), `X-Mbus-Nonce` (random, single use) and `X-Mbus-Signature`;
- the signature is ES256 in IEEE P1363 form, base64url without padding, over
  `MachineRequestSigning.CanonicalString`: the method in upper case, the path and query as sent, the timestamp, the
  nonce and the lowercase hex SHA-256 of the body, joined by `\n`;
- the service refuses a timestamp more than 5 minutes from its clock and a reused nonce.

Other request headers: `X-Mbus-Workspace` (when the path doesn't name the workspace), `X-Mbus-Client-Version` and
`X-Mbus-Client` (`cli`, `mcp` or `runner`), `X-Mbus-Agent` (the agent behind an MCP call), `X-Mbus-Request-Id`, and
W3C `traceparent` / `tracestate`.

### Frozen isolated machine domain (bounded HTTP integration; full runtime verification pending)

`MachineRequestSigningV2` is a separate additive builder. The existing `MachineRequestSigning.CanonicalString`
and v1 wire remain unchanged. The normal `ServerConnection.CreateAuthenticatedClient` HTTP pipeline now uses
the binding APIs below and signs v2 for complete isolated discovery. Other credential paths still require the
integration listed below. This bounded source checkpoint makes no regional availability or release-readiness claim.

Isolated discovery retains `product: "messagebus.ai"`, optional `capabilities: string[]` and all existing tokens.
The descriptive shape is `stamp:{stampId,geography,azureRegion,url,aliases}`. The security extension is exactly
`signIn.authority:{version:1,stampId,issuer,audience}` with sibling
`signIn.machineSignature:{version:2,required:true}`. Issuer and audience equal the normalized canonical stamp
origin and agree with `stamp.url` and `stampId`. Unknown unrelated additive properties are ignored.

Both security descriptors absent, with no expected or surviving isolated pin, means legacy v1 at the exact
selected endpoint, even when descriptive stamp metadata is present. Presence of either descriptor, including
explicit null, requires the complete valid consistent isolated bundle. Duplicate or ambiguously cased security
properties, malformed fields, partial bundles and unsupported versions refuse. Use `ServerDiscoveryParser`,
which tracks JSON property presence before generated deserialization; nullable DTO values alone cannot decide
this. Discovery failures and redirects are never evidence of legacy support.

The v2 header is exactly one `X-Mbus-Signature-Version: 2`. Missing, lower, unknown, duplicate and comma-joined
values cannot select v2. ES256 signs UTF-8 without BOM, IEEE P1363 fixed 64-byte `r||s`, encoded as canonical
unpadded base64url. The signed input is exactly these ten fields joined by one LF, with no final LF:

1. Literal `mbus-machine-v2`.
2. Normalized canonical credential authority origin.
3. Exact stamp ID (`ca`, `eu` or `us`).
4. Exact enrolled machine ID.
5. Actual exact `X-Mbus-Workspace` value, or an empty field only when the header is absent.
6. Invariant uppercase HTTP method.
7. Actual escaped origin-form raw path and query, including the selected base prefix and original query order.
8. Canonical nonnegative decimal Unix seconds, without leading zeros except `0`.
9. Exactly 22 canonical unpadded base64url characters representing 16 random nonce bytes.
10. Lowercase 64-character hex SHA-256 of the exact transmitted body bytes.

Reject control/whitespace/delimiter injection in identifiers and headers, empty present workspace headers,
invalid method tokens, absolute/network-path targets, fragments and malformed percent escapes. Do not decode,
sort, slash-collapse or re-encode the signed raw target, normalize the body, or compress content after signing.
The service must use its actual raw target and immutable local canonical authority/stamp, never Host or an
unsigned requester-provided authority. Proxies must preserve the exact signed target. Retain the existing
five-minute skew and local replay checks; validate provenance, placement and authorization before any nonce,
Seen, audit or endpoint mutation. V2 cannot be reinterpreted as v1 by stripping its version header.

`ProtocolOrigin` normalizes scheme, IDNA host and effective port; removes default ports/root slash; preserves
nondefault ports; rejects userinfo, paths, queries, fragments, whitespace, backslashes, trailing DNS dots,
escaped hosts and scoped IPv6. Isolated policy requires HTTPS except exact loopback HTTP under explicit local
fixture policy. `ServerEndpoint` separately retains escaped API base scope with a trailing separator. Equal
canonical authority does not make different selected origins or base paths interchangeable for saved credentials.
Its destination-scope check refuses encoded path separators, encoded traversal and nested escapes rather than
granting a scope that server-side path decoding could change. Query escapes remain untouched.
Attachment API routes and relative transfer links resolve under the selected escaped base path and are
passed to the destination gate as escaped absolute URIs, preserving their path and signed query escapes.

`ServerBindingPolicy.Evaluate` is a pure decision over one current anonymous observation, selected endpoint,
an explicit complete `ServerBindingFloor` and optional trusted local expectation. It never authorizes a send.
Unknown/corrupt binding state refuses. Any origin-keyed ledger entry or surviving credential/checkpoint ever-pin
establishes the isolated floor. Missing/lower/malformed/conflicting discovery cannot erase it. Integration must
read all state under the existing single profile security lock, reconcile and durably persist the ledger and
credential snapshots before first credential transmission, and preserve the floor through every writer, logout,
refresh, expiry and failure. The persistence APIs implement storage; the shared gate below integrates normal
machine/API-key HTTP sends. It does not yet cover every credential category.

`ConfigStore.WithProfileSecurityLockAsync` supplies an explicit `ProfileSecurityTransaction` using the existing
`cli-session.lock` and process semaphore. `LoadBindingFloor()` rereads the independent `server-bindings.json`
ledger and both saved files under that lock. `PrepareBinding(selected, discovery, expected)` evaluates the pure
policy, durably publishes the origin pin first, attaches matching exact-endpoint snapshots to reused config and
session credentials, then returns an immutable `ServerBindingSnapshot` for new credentials. A returned snapshot
is storage evidence, not permission to send; callers still need current discovery for each actual send. Existing
session-lock callbacks receive that explicit context and use its `Load`, `Save`, `LoadSession`, `SaveSession`
and `DeleteSession` operations, including through awaited helpers. Concurrent operations through the same
context are rejected before reading or writing state. Ordinary non-mutating settings, session and key reads
acquire shared read leases on the same lock file; mutations acquire exclusive transactions. Key reads that
need legacy-file migration release their reader and reread under an exclusive transaction before migrating. The
published `WithSessionLockAsync<T>(Func<Task<T>>, CancellationToken)` signature remains as an obsolete
compatibility overload: within its callback, ordinary `Load`, `Save`, `LoadSession`, `SaveSession` and
`DeleteSession` on that exact store route to the held context's guarded operations, including after awaits.
Inherited children share its operation guard; overlapping or completed-context operations refuse before
state access. This routing never grants unguarded ownership. Outside that compatibility scope, ordinary
operations always acquire the lock. New callbacks pass the explicit context to nested helpers, including
send preparation and consumption. Acquiring another transaction inside a compatibility callback refuses
with migration guidance. Context use after release refuses, and the HTTP send gate rejects a context
belonging to another store.

The ledger root is `{schemaVersion:1,bindings:{"<normalized transport origin>":<snapshot>}}`. Each snapshot has
exactly `version:1`, `selectedEndpoint`, `stampId`, `authorityVersion:1`, `issuer`, `audience`,
`minimumMachineSignatureVersion:2` and `machineSignatureRequired:true`. The ledger key establishes the floor for
every base path on that origin; its snapshot endpoint does not grant reuse of credentials at another base path.
Optional `serverBinding` on `CliConfig` (including its pending runner enrollment checkpoint) and `CliSessionFile`
uses the same snapshot schema. Absent fields in valid never-pinned old profiles remain optional. A missing
ledger with a surviving snapshot, inconsistent endpoint/tuple, duplicate security member, unsupported schema,
unreadable file or malformed session refuses; malformed sessions no longer silently become absent sign-ins.

Every config/session writer rereads and merges the floor. Rotation, clearing pending enrollment, unrelated
settings and local sign-out retain it; session deletion never removes the ledger. Files use owner-only temporary
creation, disk flush and same-directory atomic replacement, with directory metadata flush on Unix and
write-through replacement on Windows. New dedicated profile directories are created with private permissions.
Isolated preparation validates existing directory ownership and privacy and refuses unsuitable directories
without changing their mode or ACL. Windows permits the current user, SYSTEM and local administrators;
Unix requires current-user ownership and no group/other permission bits; macOS also refuses ACL grants to
other principals without modifying the ACL. Directory symlink/reparse aliases
are refused, including aliases in parent components. Existing valid private profiles need no permission repair.
`server-bindings.pending` is durably published before a multi-file transition. Any interruption retaining that
marker refuses further state use until profile restoration; normal commands never delete it to reset a pin.
Failure before preparation returns must not permit credentials. Local owner deletion/rollback of all state or an
older binary ignoring the fence remains outside this protection. Native filesystem/crash verification is still
required; compiling the fault-boundary fixtures is not runtime durability evidence.

The trusted local `MBUS_SERVER_BINDING` JSON object is parsed by `ServerBindingExpectation.Parse`:

```json
{"version":1,"transportOrigin":"https://eu.stamps.example.test","stampId":"eu","issuer":"https://eu.stamps.example.test","audience":"https://eu.stamps.example.test","authorityVersion":1,"minimumMachineSignatureVersion":2,"machineSignatureRequired":true}
```

It strengthens a floor and cannot replace a conflicting pin. For alias transport it supplies an explicit exact
local transport-to-canonical mapping; current discovery must also list that selected alias. Discovery aliases
alone never authorize a new mapping or credential migration. The canonical signing authority stays separate
from the selected alias transport. Changing selected origin/base requires fresh explicit credential binding.

First contact with no provisioned or surviving pin cannot distinguish an old server from a response with its
entire isolated advertisement stripped. Isolated automation must provision the exact expected binding and a
durable writable `MBUS_HOME`, validated before credential probes. This is trusted local deployment input, not a
new server-signed manifest. No geography, availability, residency or initial stripping detection can be inferred
from descriptive metadata or this core. All credential paths still require fresh anonymous validation before
each actual send, no stale-context fallback, no credential redirects and no host/v1 retry. Full native client
tests, real HTTP/WS/proxy and persistence fixtures, combined independent review and client-first publication must
precede server package pin/enforcement. Public update-feed release-key verification remains unchanged.

`ProfileSecurityTransaction.ValidateProvisioning(selected, expectedJson, durableHome)` validates the trusted
expected tuple against the selected origin and current floor, requires an explicit absolute home matching this
store, and verifies owner-only durable write access before future caller probes. The caller passes the returned
expectation to `PrepareBinding`; neither API reads process environment or discovers a server. A writable path
cannot prove that a container volume survives replacement: provisioning must still enforce the persistent mount.

### Per-send HTTP gate and remaining integration

`ServerSendGate(host, store, server)` owns a separate anonymous `HttpClient` without default headers. The optional
additive `CliHost.CreateDiscoveryHttpHandler` supplies its transport; when omitted, a fresh raw handler from
`CreateHttpHandler` is used. These are trusted transport factories, never an existing authenticated client.
Built-in HTTP handlers disable redirects, cookies, preauthentication, server credentials and default proxy
credentials. Custom injected handlers must uphold the same policy and must not inject credentials or follow
redirects. The real host has separate explicit discovery and API factories. The overload taking `ConfigStore`,
server URI, anonymous handler factory and environment reader is the seam for hosts without `CliHost`.
Anonymous discovery, public release and attachment transports preserve explicit/system proxy routing and bypass
decisions through a per-transport credential-stripping proxy adapter. They neither read nor mutate the routing
proxy's credentials; proxy URI userinfo is removed too. HTTP 407 and HTTPS CONNECT 407 are terminal, including
Basic, Negotiate and NTLM challenges. A proxy requiring authentication cannot serve these anonymous transports.
Authenticated API transports retain their existing explicit/system proxy behavior.

`DemandDestination(finalUri)` checks the exact selected origin/base scope before metadata or authentication is
attached. `PrepareSendAsync(finalUri, cancellationToken, optionalLockHeldTransaction)` checks the destination,
validates supplied `MBUS_SERVER_BINDING` and explicit matching writable `MBUS_HOME`, fetches current anonymous
`GET <base>/api/server`, and strictly parses the successful response. Preparation reads the complete binding
state under a shared lease. Affirmative legacy discovery and already-persisted isolated bindings with matching
credential snapshots need no writes. A first pin or missing matching snapshot releases its reader and repeats
policy evaluation and durable `PrepareBinding` under an exclusive transaction. Provisioning validation also
uses a shared lease; its unique private writable-home probe never changes the binding floor.
Every actual send repeats discovery; no TTL, stale fallback or legacy choice on failure
exists. Discovery failure, redirect, downgrade and persistence failure produce terminal `ServerBindingException`.

The returned `PreparedServerSend` carries the selected endpoint, strictly parsed current `Discovery` (for
approval/destination checks), and optional durably prepared snapshot. It is
single-use: `ConsumeAsync(finalUri, sendCallback, cancellationToken, optionalLockHeldTransaction)` reacquires the
profile lock in shared mode and rereads the ledger and every surviving snapshot immediately before consumption. It evaluates
the prepared discovery against that current floor and requires an isolated snapshot to retain its durable pin.
Thus a pin published by another process also blocks a queued legacy send, without any shared generation counter.
Successful isolated preparation invalidates outstanding legacy contexts in this process; failed preparation
invalidates all outstanding contexts for that profile/origin. These counters only refuse; they never grant sends.

The consumption callback receives a scoped `ServerSendAuthorization`. The additive
`MachineRequestSigner.CreateHeaders(authorization, actualRequest, bodyBytes)` signs only once inside that callback,
checking its lifetime, current generation and final destination. It uses the canonical issuer/stamp plus the
actual single workspace header and final escaped URI. Legacy results delegate to the unchanged three-argument
v1 signer. This replaces the earlier checkpoint's standalone `Consume` and prepared-context signer overload:
headers must not escape the lock scope for a later send. A snapshot alone never grants a send.

Buffer content before consumption. The normal handler buffers machine and API-key request bodies outside the
lock, then attaches credentials/signatures and awaits the actual transport send inside the callback. A shared
profile file lease remains held until the transport returns response headers or fails; other prepared sends and
non-mutating profile reads may proceed concurrently. The process admission semaphore is not held during a
shared send. Each read context rejects mutation and expires when its callback completes. Short synchronous
state and key-selector operations serialize within each store; network waits do not hold that monitor.
Consequently a competing durable pin either commits before the final floor read (legacy refuses), or waits
until that send finishes. Response-body reading occurs after the scope. Binding and identity mutations remain
exclusive and retain the existing lock-acquisition timeout; a long active send can still delay or refuse those
mutations. Cross-process writer fairness is not guaranteed. Callbacks must not acquire another profile lock or
call ordinary store methods. The dedicated anonymous discovery transport never enters this callback.

Callers already holding a session/profile transaction pass that explicit same-store context to preparation and
consumption. Omitting or substituting the preparation transaction refuses instead of trying to reacquire it.
No ambient ownership is inferred. The transaction reserves its operation guard across the callback, rejects
overlapping reads/writes/pins, and outer completion waits for any already-running send before releasing the lock.
An authorization expires when its callback ends. Request version headers remain selected solely by discovery.
Bytes already sent cannot be recalled; remote configuration can change independently of the local lock, and
server enforcement remains necessary. This does not authorize cached discovery or later reuse of signed headers.

`ServerConnection.CreateAuthenticatedClient` rejects reuse of a stored machine/workspace at another selected
endpoint/base before loading the machine key or reading its workspace for headers. `CreateSigner` enforces
the same scope before key loading. Equal API-key fingerprints only select the old machine signer at the exact
saved endpoint. The normal HTTP transport disables redirects and rejects all 3xx responses without replay.

Integrated callers are the normal client returned to CLI machine/inventory/key operations, doctor authenticated
probes, local MCP and script API operations, runner REST/tool services, and attachment-link API requests that
use that client. Factory use supplies this gate; separate transports do not inherit it automatically.

`CliSession` now uses the same gate for device start/poll, access-token sends (including workspaces and
enrollment as the signed-in person), each 401 retry, refresh and logout. Its public constructor,
`AccessTokenAsync`, `SendAsync` and `LogoutAsync` signatures remain unchanged. Even a still-fresh saved token
requires current anonymous validation before return; the actual request independently validates again.
Final destinations are resolved and checked against the exact selected endpoint/base before any refresh or
credential attachment. Bodies are buffered before consumption; access headers are attached only inside the
lock-held send and cleared on exit. All sign-in 3xx responses refuse without replay. Refresh, logout and
approved-session persistence pass their explicit same-store transaction to nested gate operations rather than
reacquiring the profile lock. Refresh rotation preserves the prepared snapshot. Refused or unavailable logout
reports only local forgetting, and session deletion retains the independent ever-isolated ledger.

Browser approval is checked before device start, including `--no-browser`. Require an absolute HTTP(S) URI
without userinfo, fragment, backslash, whitespace or control characters, and reject an existing `code` query
parameter. Existing unrelated query parameters are retained when adding the escaped user code. Current discovery
must still report the same approval address at start. In isolated mode its origin must be the canonical authority
or the exact selected alias already accepted by local provisioning/persisted binding and server configuration;
another advertised alias grants no permission. Never-pinned legacy servers retain explicit split-port and tunnel
approval addresses after the basic URI checks. The start's exact binding is retained for every device poll.
Each device flow and collected approval retains one immutable issuing record. A `CliSession` refuses overlapping
start, poll or approval-save operations before acquiring the profile lock; await each operation in sequence or
use independent instances for independent flows. Starting another flow invalidates the prior collected approval.
Approved tokens may be saved only by the collecting sign-in with that same prepared endpoint/authority, after
fresh validation and a current ledger check inside the session transaction; changed or stripped discovery cannot
relabel already-issued tokens. These are source integrations, not runtime verification or release readiness.

`LoginCommand` prepares its initial `/api/server` observation through the same strict, credential-free discovery
gate at the exact selected endpoint. That first positive isolated observation durably establishes the floor before
display or approval; later stripped discovery cannot fall back to legacy, even on an unprovisioned clean profile.
Partial, null or unsupported initial security bundles refuse immediately. Actual credential sends still obtain
their own fresh prepared observation; the initial descriptive response never authorizes a later send.
The initial discovery uses the dedicated anonymous factory (or the anonymous-restricted fallback), so proxy
challenges cannot acquire inherited API proxy credentials.

`LoginCommand` enrollment-token POST and runner caller-key probes now prepare/consume the shared gate before
attaching their supplied Authorization header. Enrollment content is built only after fresh anonymous validation.
Both use credential-free transports with redirects disabled, reject every 3xx and clear the per-request credential
on exit. No saved workspace or machine header is attached to these fresh bootstrap requests. A changed selected
origin, canonical alias or base path does not inherit the old machine ID or inventory ID. A manually supplied
public discovery stamp is not enrollment provenance. All held profile operations pass the explicit transaction;
they never call ordinary `Load`/`Save` or reacquire the profile lock.

Runner provenance is additive source-generated config JSON: `runnerEnrollmentBinding` has `version:1`,
`selectedEndpoint` (normalized API URL including base path and trailing slash), `apiKeyFingerprint` (the existing
16 lowercase hex fingerprint), `machineKeyFingerprint` (full public-key SHA-256), and optional `serverBinding`
(the immutable isolated snapshot; absent only for affirmative never-pinned legacy). The existing
`pendingRunnerEnrollment` and `enrolledWithApiKey` fingerprint strings retain their names and meaning. Reuse
requires the exact endpoint, tuple, API-key fingerprint and loaded machine-key fingerprint. A lost enrollment
response leaves a durable checkpoint and key; restart reuses that key only in the same scope. Old checkpoints
without provenance are accepted only at their original endpoint under affirmative never-pinned legacy, then
acquire the verified fields. Isolated checkpoints missing those fields refuse. A surviving checkpoint snapshot
is independent ever-isolated evidence even if the top-level snapshot was stripped.

An SCM-hosted Windows runner uses the same runner-key enrollment, machine authentication and dotnet-tool
update exchanges. It reports `isolation.level` as `basic`, with a summary that identifies the dedicated Windows
service account. The account boundary uses Windows ACLs and runs with the service's identity. The existing
isolation report and update ability fields retain their wire shapes.

Logout resets the machine identity, runner enrollment provenance, bootstrap fingerprints and both active and
independently staged runner keys inside one explicit profile transaction. It rereads current state and refuses
before key deletion if an enrollment, checkpoint or key-store publication changed the identity during remote
logout. Unrelated current settings, the selected generation/backend and all server binding snapshots and ledger
entries survive the reset. No staged replacement becomes selected as a side effect of logout. A subsequent login
can enroll a fresh identity, and an isolated profile still refuses stripped discovery after restart.

Identity finalization rereads config and current binding inside the explicit profile transaction. Token enrollment
retains its actual send binding. Browser enrollment captures a pre-send binding and conservatively refuses if
the final fresh binding differs; a concurrent legacy-to-isolated promotion cannot relabel that enrollment.
Concurrent profile changes refuse rather than publishing a stale `Stored` record. New identities clear old
runner bootstrap/checkpoint provenance. The first inventory proves the newly enrolled key with only its returned
machine/workspace and actual binding, before publishing the identity; a refused proof preserves the old profile
or leaves the pending runner checkpoint. File, Windows DPAPI and macOS Keychain enrollment stage and verify a separate immutable
key file, then atomically publish its optional `machineKeyGeneration` (32 lowercase hex filename component),
key-store choice, identity and actual binding in `config.json`. Existing profiles without this field keep the
original filenames. A generation uses `machine-key.<generation>.pem` or `machine-key.<generation>.dpapi`.
The old key is retained for recovery and is never overwritten by staging. Failed staging or cancellation before
publication leaves the old config/key/trust. Publication failure restores the old config; an indeterminate
publication retains both key files and `identity-publication.pending` (the previous non-secret config), which
blocks all credential use until explicit profile restoration. Old generation keys are recovery data, not disposable
build artifacts; this checkpoint does not automatically remove them. Ordinary config saves cannot publish a new
key generation or silently erase the current generation.

Keychain generations use independent accounts: the legacy `mbus-<home-hash>` account remains unchanged;
new items append `-<generation>`. Both tool-backed and Developer ID providers select the item from the
published config generation after restart. `IGenerationMachineKeyVault` is an additive local vault seam;
custom vaults without separate staging support still refuse replacement. File-to-Keychain movement also
publishes a generation selector after readback. A matching leftover PEM is checked against the saved
fingerprint before enrollment key reads consult any OS vault; recovery neither migrates nor writes it.
Public key reads (including recovery migration), saves, deletion and existence checks hold the same profile
transaction through selector capture and every vault operation. Explicit transaction callers use its guarded
key methods; the published session callback routes through that same guard. Saving an earlier PEM refuses
when it does not match the current registered fingerprint. Every prepared backend migration captures the
profile, including identity, generation and backend, then compares it again before publication and old-copy
deletion. A stale preparation refuses commit and relinquishes cleanup rights; abandon never removes a target
subsequently selected by another migration or enrollment. A file needed for OS-save recovery is retained unless
the selected protected vault still verifies. Target readback is rechecked before publication.
Enrollment validates the complete current or legacy trust structure without writes, rejecting missing/null nested
maps and records, malformed key/signer values, duplicate fields and ambiguous casing. The actual caller-key probe
and API-key inventory send revalidate current trust after their own discovery/content awaits, inside the explicit
reserved profile transaction immediately before attaching credentials. Browser/saved-session enrollment uses
the same final check before attaching `MbusCli`, including the renewed-sign-in and 401 refresh retry paths.
Ordinary public session sends retain their existing semantics. No ambient trust authorization is reused.
Legacy workspace-only trust is validated before enrollment and imported at its saved source origin during
identity publication, with rollback on a failed publication. No silent plaintext fallback or permission repair occurs.

An intentional fresh runner bootstrap may replace an occupied profile. Its optional `pendingRunnerIdentity`
contains `keyGeneration`, `keyStore`, and `binding` (the runner provenance above). The active server, machine,
workspace, bootstrap fingerprint and key selector stay active while this separate key/checkpoint is pending.
Response loss or refused new-key proof retains both identities' local key material. Restart requires the same
pending endpoint, authority, API-key fingerprint and machine-key fingerprint. Only successful enrollment and
proof atomically select the pending generation with the new identity and clear pending metadata. Pending
binding snapshots also establish the ever-isolated floor. A previously consumed source bootstrap still cannot
move its old identity to another endpoint. Native platform execution and complete compatibility gates remain required.

Attachment transfer/query credentials now use the same current-discovery and durable-floor gate as the selected API.
`AttachmentTransfers.Bind(api, send)` is an additive caller-owned authorization seam in Attachments.Client;
it has no CLI dependency and changes no existing constructors or MCP options. Registration follows the API client
through CLI, local MCP, scripts, dead-letter resealing, runner bundle downloads, kept answers and return uploads.
The built-in CLI and environment-runner API factories register it before returning their clients. Custom API
factories must register their own binding-aware callback if they require isolated enforcement; absence of a
callback retains legacy link behavior and makes no isolated/residency claim. The callback validates the actual
resolved destination, performs fresh anonymous discovery at the selected API, rereads the durable floor, and
awaits the actual transfer send inside `ConsumeAsync`'s profile reservation. For downloads this covers the
single credential-bearing request through response headers; body streaming and hash verification then continue
without retaining the profile reservation. A supplied cached delivery link
does not bypass discovery. No extra catalogue request or mandatory link field is introduced.

Transfers use separate long-timeout clients with redirects, cookies and ambient/default credentials disabled.
`AttachmentTransfers.CreateHttpClient()` provides and privately registers this transport. Supplied link clients
must come from that factory: unknown clients (including default/native/delegating handler pipelines) refuse before
contact in both isolated and legacy mode. A custom API binding callback cannot authorize an unknown transfer client.
Reusing the API client or supplying default request headers refuses before transmission rather than clearing a caller's shared state.
All 3xx responses are terminal, including same-origin and explicitly configured alias redirects. Transfer
status and initial-send errors do not expose response bodies, signed queries or underlying transport diagnostics. Relative links resolve
against the selected API base; absolute issued links retain their authority and query. Unsafe schemes, userinfo,
fragments, backslashes and HTTPS downgrades refuse. Isolated transfers require the exact selected transport origin
and base-path scope; discovery aliases, canonical rewrites and Blob suffixes grant no exception. Never-pinned
legacy/custom servers retain direct HTTPS SAS links (and explicitly selected HTTP custom/local transport), with
the same separate credential-free/no-redirect client. Encryption, streaming hash/size checks and cancellation
remain in the attachment pipeline.

Doctor obtains a separate current anonymous observation through the shared preparation gate for diagnostics.
It distinguishes the selected API endpoint/base path, transport origin, saved and provisioned canonical authority,
validated authority/stamp, server-reported geography and the runner's execution-location label. Never-pinned
legacy/custom/tunnel endpoints report hosting as unknown even when descriptive metadata names a region.
The observation does not authorize the subsequent machine/policy/agent reads: each still prepares and consumes
its own fresh gated send. A binding refusal reports restoration/re-enrollment advice and makes doctor not ready;
there is no credential connectivity probe or alternate-host retry. Discovery can persist a restrictive pin.
Ordinary machine/policy/agent lookup HTTP or JSON failures after successful binding validation remain diagnostic
warnings; they do not alone make doctor not ready. Failure or timeout before the initial anonymous
observation and durable preparation complete blocks readiness, including on a never-pinned profile;
it is not evidence of legacy behavior. The eight-second diagnostic deadline uses the host clock,
and caller cancellation propagates. Workspace suspension remains blocking.

Remaining required work is explicit: full native verification of enrollment/checkpoint lifecycle, attachment
factory/real transport fixtures and the doctor/public-feed paths. Compiled fixture source is not runtime evidence.
`CreateAnonymousClient` now restricts its raw HTTP transport, but is not itself a per-send credential gate.
The old three-argument signer remains available for compatibility and is not evidence of gated WS integration.
Native full suites, real isolated HTTPS/WS/proxy fixtures, remaining transport integration, independent combined
review and client-first publication are required before server enforcement or any regional availability claim.

## REST routes the client calls

`ApiRoutes` in `src/MessageBus.Contracts/Http/Http.cs` lists them. The client uses: enrollment and the machine's own
record (`/api/machines/*`), its inventory of agents and tools (`PUT /api/machines/inventory`), public keys and key
grants (`/api/w/{workspaceId}/keys*`), attachment links (`/api/w/{workspaceId}/attachments/*`,
`/api/w/{workspaceId}/deliveries/{deliveryId}/attachment-links`) and the MCP endpoint `/mcp`. With
`jobArtifactsV1` it also uses the job artifact and job-level exhibit routes, and with `stepConversationsV1` the step
conversation route ([Job artifacts](#job-artifacts-optional-jobartifactsv1)).

## MCP tools

`src/MessageBus.Contracts/Mcp/McpTools.cs` (`McpToolNames`) names the tools, and `McpToolCatalog.cs` gives each one
its description and input schema. The catalog shared by the service's remote `/mcp` endpoint and the local
`mbus mcp` server includes:

`send`, `send_many`, `wait`, `watch`, `inbox`, `progress`, `settle`, `status`, `cancel`, `move`, `ensure_project`,
`find_project`, `complete_project`, `directory`, `describe_role`, `subscribe`, `fetch_attachment`, `retry`,
`request_approval`, `wait_approval`, `open_inbox`. The local server also has the workflow and job tools and the
rule book tools below and the job artifact tools (`add_artifact`, `list_artifacts`, `read_artifact`,
`update_items`, `reply`; see [Job artifacts](#the-runners-and-local-servers-tools)), each when the service advertises it.

Taking passive replies addressed to a session inbox can auto-complete them. The `inbox` result then
reports `delivery.status` as `settled`, and the client can still fetch their attachments. Call `settle`
only for deliveries returned as `leased`.

`fetch_attachment` and `retry` exist only on the local server (`McpToolNames.LocalOnly`): they need this machine's
keys and git. The local server (`src/MessageBus.Mcp`) is an encrypting proxy to `/mcp`: agents write and read
plaintext message bodies; the local server seals them into `sealedBody` before calling the service and opens them on
the way back, and hides the `sealed…` fields from the schema agents see. A client that calls `/mcp` directly sends
plaintext, which is protected in transit and at rest but not end to end.

Adding a tool, or a field to a tool's input or result, follows the compatibility rules above: an older local server
must keep working against a newer service, and the reverse.

### Factories (optional, `factoriesV1`)

A workspace can hold several factories, each with its own repositories, workflows and rules. `find_project`,
`ensure_project` (and `find_job`, `ensure_job`) take an optional `factory`: a factory name or id the person gave.
Services without factories ignore it. Services with factories return the factory a call resolved to as
`factory {id, name, how?}` in the result; an `ensure_project` that nothing pointed at a factory lands in the
default factory and adds `factoryChoices` (the other factories' names). `directory` also takes `factory`. When a service can't tell which factory a request is for, the call fails with
`invalid-input`, `field: "factory"` and `factories: [{id, name}]`; the agent asks the person and calls again with
their choice.

`list_factories {}` returns `{factories}`, each with `id`, `name`, optional `description`, `isDefault`,
`repositories` (`platform`, `repository`, optional `kind`), optional `role` and `canStartWork`. The local server
lists it only when `GET /api/server` advertises `factoriesV1`, and answers it from `GET /api/w/{workspaceId}/factories`
(a `viewer` role reads as `canStartWork: false`). The remote `/mcp` lists it when the service enables the `factories`
catalog feature.

The CLI: `mbus factory list [--json]` reads `GET factories` (a 404 reports "This server has no factories yet.").
`mbus job find|ensure --factory <name>` passes `factory` to the MCP tools and prints any `factories` choices on
stderr. `mbus job list --factory`, `mbus job start --factory` and `mbus workflow list --factory` resolve the name or
id (either case) through `GET factories` and add `factory=<id>` to `GET jobs` and `GET workflows`.

### Task dependencies (optional, `taskDependenciesV1`)

`send` and each `send_many` message take optional `dependsOn: string[]` (at most 32): task labels (`labels.task`) of
tasks in the same job. `projectId` is required with it (a `send_many` message may take the batch's). The service holds
the task (thread status `queued`) until, for every label, the job's latest thread with that `labels.task` has
replied with a result that isn't a failure. A label nothing has been sent under yet counts as not met, so a task can
depend on a review sent later (`"T1-review"`). A task can't depend on its own label (`invalid-input`, field
`dependsOn`). The service reads `dependsOn` from the request JSON, so it doesn't wait for a client release.

- The service lists `taskDependenciesV1` in `GET /api/server` when it holds tasks for prerequisites. The local
  server forwards a non-empty `dependsOn` only then; otherwise it refuses the send with `invalid-input` on field
  `dependsOn` (`messages[i].dependsOn` in a batch) and the message "This server can't hold tasks for prerequisites
  yet; send the task when its prerequisite's review passes". It never sends a task with its prerequisites dropped.
  An empty list is the same as none and is not forwarded. The local server also refuses more than 32 labels, a
  blank label, a task's own label and a missing project before calling the service; the service checks them again.
- The service persists the labels on the task's message as optional `MessageEnvelope.dependsOn` (omitted when none).
  Local `retry` sends them again with `sourceThreadId`, through the same `taskDependenciesV1` check as `send`: on a
  server without it the retry is refused (`invalid-input`, field `threadId`) rather than sent runnable. When a retry
  (any send with `sourceThreadId`) gives no `dependsOn`, the service inherits the source thread's persisted
  `dependsOn`, so a task cancelled while held and retried by an older client stays held until its prerequisites
  pass. A retry that gives `dependsOn` uses its own list.
- A held task's entry in `waiting` (the thread-id map on `status` and, new, on `wait` for pending threads) has
  `reason` `prerequisites`, or `prerequisite-failed` when a prerequisite failed or was cancelled (the task stays
  held until a later round of it succeeds, or someone cancels it), and optional `waitingFor`: the labels not yet met.
- The job (`project` in `status {projectId}`, the job from `GET jobs/{id}` and `job_status`) gains optional
  `idle: {since, freeSlots, queued}`, set when the job is active, none of its tasks is running and its eligible
  runners have free slots, for at least five minutes; omitted otherwise. The service also adds `idle` to
  `needsYou` ("Nothing has run for N minutes and M slots are free") and publishes a live event for the job page.
  `needsYou` is a closed enum in released clients, so the service adds the `idle` entry only for clients that send
  `X-Mbus-Client-Version` at or above the release carrying this contract; older clients read `idle` alone (unknown
  properties are ignored).

## Role proposals (optional version 1)

`GET /api/server` identifies `product: "messagebus.ai"` and keeps `capabilities` as an optional
array of string tokens. Role proposals require both `"roleProposalsV1"` in that array and the optional
top-level `roleProposals: {version: 1, baselineVersion: "role-proposal-readonly-v1",
normalizerVersion: "role-definition-v1"}` descriptor. Existing `approvalAffectedV1` and `settleAttemptV1`
tokens retain their meaning. CLI login uses this same discovery shape and also accepts servers that omit
both optional discovery fields; sign-in settings remain under `signIn`.
Missing or wrong product, absent token or descriptor, malformed data, or
unknown protocol, baseline or normalizer versions mean
`unsupported`, independently of the product version. Existing tools keep working. Proposal tools are hidden
when unsupported; forced calls return a nonretryable `unsupported`. Endpoint absence triggers one capability
refresh. There is no role CRUD fallback.

`Roles/RoleProposals.cs` defines the client contracts. Local-only MCP tools are `propose_role`
(`ProposeRoleInput` → `RoleProposalSubmitted`), `get_role_proposal` (`GetRoleProposalInput` →
`RoleProposalDetail`) and `wait_role_proposal` (`WaitRoleProposalInput` → `RoleProposalDetail`). They adapt
REST under `/api/w/{workspaceId}/role-proposals`:

| Method/path | Request and result |
|---|---|
| POST root | `{operation: create|update, definition, rationale, idempotencyKey, agentId, coordinatorRecordId, inboxId}` → 201 acknowledgment; identical identity/key/content retries return the existing proposal |
| GET `/{proposalId}` | Query `coordinatorRecordId`, `inboxId`; `X-Mbus-Agent` identifies the original agent → own authoritative detail/result |
| GET `/{proposalId}/wait` | Same provenance plus `timeoutSeconds` (0–30) → authoritative detail/result at change or deadline |

The host fills provenance; it is absent from model-visible input schemas. A proposer cannot list workspace
proposals. Only a current workspace owner using the dashboard cookie can preview, approve or reject;
there are no agent/CLI decision tools. The server requires an approved enrolled machine in the workspace,
MessagesSend and an agent belonging to that machine for proposer operations. API keys, cloud delivery
tokens and a CLI person's sign-in do not authorize them. Owner access and decision authorization require a
fresh membership read. Admin status or role ownership alone does not grant owner review authority.

`RoleDefinitionV1` is a complete replacement: name, displayName, description, delivery, requiredCapabilities,
limits, alertRules, access, runEnvironment and instructions. No delete, BuiltIn, workspace, counters,
timestamps, attribution or signature fields are accepted. The definition rejects unknown top-level properties;
the server validates all nested properties, enum values and storage limits. Name is fixed at submission.
Omitted create run settings use the server's expanded safe baseline; the client leaves them absent rather
than substituting permissive runner defaults. `RoleProposalRunEnvironment`, `RoleProposalPermissionProfile`
and `RoleProposalModels` use nullable fields at every level: `{ "runEnvironment": { "timeoutSeconds": 7200 } }`
forwards only that timeout, with no permission profile, checkout, tools or model defaults. Explicit `false`
and empty lists remain explicit requests. Update omissions inherit the captured base. The server owns
normalization, warnings, canonical hashes and review revisions; generic `MessageBusJson` serialization is
not the canonical digest encoding. Body limit is 256 KiB UTF-8, canonical definition 128 KiB, instructions
1–30,000 UTF-16 units, rationale 2,000 characters. Existing stricter field/collection/storage bounds apply.
All exchanged types use the source-generated `MessageBusJsonContext`, preserving trim/AOT support.

`pending` and `applying` at a wait deadline are still pending work, not rejection or failure. Only `approved`
with the authoritative immutable receipt means the role was applied. Other terminal states are `rejected`,
`expired`, `conflict`, `failed`. Pending TTL is 24 hours of server time. Stale review never silently rebases.
The server commits role, published instructions, approved state and receipt atomically; transport failure
during applying is resolved by reading the outcome. Receipts survive subsequent role edits/deletion.
`SignedBy`/`approvedBy` are human attribution; signature/key fields remain null and do not claim cryptographic
signing. Original requested and applied edited definitions are distinct.

Proposal errors share `{code,message,retryable,field?,proposalId?,status?,currentRevision?}`. Codes include
400 `invalid-input`, 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`, 409 `stale-review`,
`base-conflict`, `already-terminal`, `idempotency-conflict`, 413 `too-large`, 429 `limit-reached`, 503
`unavailable`; the local capability error is `unsupported`. Added `McpError` fields are optional.

Runner authority is an independent, non-request value: Interactive, ResumedCoordinator, Worker, Unknown.
It is checked before nullable/wildcard tool allowlists, capability discovery and forwarding. Worker-created
inboxes, orchestrator profile names and InboxTarget deliveries grant no proposal access. Any delivery/relay
marker without a working pipe fails closed, including missing/corrupt delivery files. A CLI inside a run uses
that pipe and never falls back to direct machine authentication.

Protected local session records persist immutable origin, random coordinator record id, workspace, machine,
agent, agent kind and resumable session identity. Legacy records have Unknown origin. Resumed authority
requires the runner's existing owner/session checks, exact identity/inbox matching and the original log;
mutable RunDeliveryId, request arguments and coordination claims do not establish origin. Explicit recovery
can retain the same expired record; it cannot silently bind another session/inbox. Own GET/wait remains
available after inbox expiry and results never reroute to another inbox. Before sending a proposal, the
local host durably marks its original record for retention independently of expiry and host lifetime;
opening unrelated inboxes cannot prune that provenance. These are runner/local-host
guarantees. The coordinator fields are not a cryptographic credential: a holder of the underlying machine
credential can use raw HTTP for that machine's proposals. This adds no stronger raw-HTTP session boundary.

CLI equivalents are `mbus roles propose --input proposal.json --agent codex --json`,
`mbus roles get-proposal <id> --inbox <original-inbox> --json` and
`mbus roles wait-proposal <id> --inbox <original-inbox> --timeout 30 --json`. Submission input has the
MCP input shape; `--input -` reads stdin. Interactive CLI responses, including ambiguous submission errors
after opening an inbox, additionally include local `coordinatorInboxId` for subsequent commands. Before
POST, the CLI durably binds the retry key to the original record, scoped to server, workspace, machine and
requested agent selector. Repeating the original command reuses that record even if the response was lost;
changed content under the same key remains subject to the server's idempotency conflict checks. Concurrent
local submissions with the same binding are serialized by an exclusive file lease; a busy lease fails with
a retryable error. `--inbox` can reuse an original saved interactive record;
inside a run the pipe supplies its exact binding and rejects agent/inbox overrides. No command applies a role.
Customer help-center documentation should cover this review flow before release.

`AgentRole.generationId` and `legacyInstructionCutoff` are optional snapshot metadata. Capture generation
with the role and use `(role, generation, version)` for instruction caches; never resolve a new generation
by name for an old snapshot. Missing generation denotes frozen legacy storage, not the current generation.
The cutoff bounds the committed legacy prefix. Recreated roles use a new generation without legacy fallback.
## Optional approval impact and settlement attempt

`GET /api/server` may include `capabilities: ["approvalAffectedV1", "settleAttemptV1"]`.
Trust these only when `product` is `messagebus.ai`. Each upgraded producer checks the actual
configured target through its authenticated HTTP client, without a positive cache (request
`Cache-Control: no-cache, no-store`). Missing, unknown or failed discovery means unsupported.
Servers advertise each capability only when its complete implementation is deployed and enabled.

`request_approval.affected` and `ApprovalResult.affected` are optional plain text. It is an
author-supplied impact description, never verified targets or authority to act. Normalize CRLF
and CR to LF, trim leading/trailing whitespace, and map empty to null. Validate before sending:
at most 1000 Unicode scalar values after normalization (supplementary characters count once),
reject invalid surrogates and controls other than LF/TAB; never truncate. Controls are rejected
before trimming too. The local proxy scans affected for secrets alongside title/detail.
Both local and remote generated schemas expose affected with `maxLength: 1000`.

For every non-null affected request, the local producer first freshly verifies
`approvalAffectedV1`; unsupported discovery refuses before POST. It never drops affected and
retries. The server must also refuse affected-bearing requests when the feature is disabled,
including a rollout race after discovery. Request and wait responses echo the normalized
affected and `requestDigest`. The local proxy rejects a missing/different echo or missing digest
as a protocol failure, never authorization. For requests made in the same local session it also
checks later wait responses against the original affected and digest. Affected participates in
the server's v1 digest exactly as normalized and displayed; omitted/null affected uses the legacy
digest path. Stored old digests must not be rewritten. New client/old server supports omitted
affected and explicitly refuses affected; old client/new server remains unchanged. A new
client/new server round-trips affected only with the capability and exact response echo.

`SettleInput.attempt` and `RunnerSettle.attempt` are optional integers copied from
`TaskDelivery.attempt`. With `settleAttemptV1`, the server must reject a stale mismatched attempt
or return that attempt's immutable prior receipt, never apply it to a newer lease. Direct remote
MCP callers may supply the delivered attempt; the local agent's schema hides it. Runner-owned
local tools inject only their trusted in-memory delivery attempt, overriding agent arguments
and kept-answer files, and never trust the agent-writable delivery file for it. `AgentRun` also
copies its own delivery attempt, never the agent's settle file. Both network producers freshly
gate the field on `settleAttemptV1` and omit it against older/unknown servers, preserving the
existing settlement behavior. Old untagged submissions cannot prove identity across a reused
delivery: consumers must qualify that history as identity-incomplete rather than inventing an
attempt or claiming exactly-once observations. No wire lease history is added.

`TaskDelivery.leaseId` is an optional opaque id for one lease. The service can issue a
fresh id when the same delivery is offered again without advancing its attempt number.
A runner echoes a supplied id in `RunnerProgress` and `RunnerSettle`. Its local tools
copy the id from the matching in-memory delivery into forwarded `ProgressInput` and
`SettleInput`, including reply-only settlement. Local tool arguments, delivery files
and kept answers never supply or override the lease id. Offers without an id continue
to produce reports without one. A lease-aware service refuses mismatched reports
without applying their effects to the current lease.

## The runner connection

`RunnerStatus.supportsManagedDrain` enables reversible idle-stop drains. When true, the service
can send `DrainRequest.managedDrainId` with an operation ID. The runner keeps active tasks running
and refuses new work until it receives `resume: true` with the same ID. Another operation cannot
replace or resume that drain. Manual drains and update/shutdown restrictions remain in force.
`RunnerStatus.managedDrainId` identifies the current managed drain. These fields are optional.
The service must read `supportsManagedDrain` before sending either operation, because an older
runner interprets every drain request as a manual drain. A managed request ignores `deadline`.


Defined in `src/MessageBus.Contracts/Runner/RunnerProtocol.cs`; the transport is `src/MessageBus.Runner.Transport`.

Built-in CLI and environment runners obtain fresh anonymous discovery and reconcile the durable
binding floor before every WebSocket connect or reconnect. `IRunnerHostContext.ConnectAsync`
and `ReverseConnectionClientOptions.ExecuteConnect` wrap the actual handshake in a single-send
authorization, retaining the profile security reservation until the upgrade completes. The older
header factory and `PrepareRequest` signatures remain available for existing integrations; custom
hosts must implement the asynchronous wrapper to participate in durable binding enforcement.
Preparation runs before that wrapper, so v2 signs the actual workspace header, GET target and
empty body. Only the transport scheme is mapped from wss to https (ws to http for legacy);
the canonical signing authority comes from the validated binding, with no host substitution.
The selected API path prefix is retained in the default runner connect path.

The WebSocket handshake uses the .NET 10 `ConnectAsync(Uri, HttpMessageInvoker, CancellationToken)`
over an explicitly cookie-free, credential-free handler with redirects disabled. Any 3xx response
stops the connection without replay. Upgrade responses 401, 403, 404 and 426 are terminal even
without an `X-Mbus-Error` header. For upgrade 503 responses, the runner caps `Retry-After` at 60 seconds and reduces the
result by up to 10% before taking the greater of that delay and its reconnect backoff.
For discovery, HTTP 408, 429 and 5xx responses, connection errors and timeouts may retry only the
same selected endpoint, with no credential send or v1/host fallback. Other unsuccessful discovery
responses, including 401 and 403, and binding/protocol/durable-state refusals are terminal.

The independent environment runner's HTTP factory now uses the shared authenticated pipeline,
without credential-bearing default headers. It checks the exact selected endpoint before applying
the configured API key, and revalidates discovery/binding for each request. Trusted
`MBUS_SERVER_BINDING` provisioning requires explicit writable `MBUS_HOME` before discovery or
caller probes; deployment remains responsible for mounting that home durably. Runner-key
enrollment POSTs also use this gated transport. The bounded login/runner lifecycle above adds exact
endpoint/binding/key-fingerprint provenance and restrictive staging; native validation and independent
combined lifecycle review remain required. This checkpoint does not establish that the regional acceptance matrix is
complete. Native runtime, old-server and combined review gates remain required before release.

1. The runner opens an outbound WebSocket to `/api/runner/connect` with subprotocol `mbus.v1`, signed as its machine,
   with `X-Mbus-Session` (its process's session id) and `X-Mbus-Slots` (free slots).
2. HTTP/2 runs over that socket with the **service as the HTTP client**: the service calls the runner's routes
   (`RunnerRoutes`): `/deliveries` (offer a task; the runner answers within seconds), `/deliveries/cancel`, `/drain`,
   `/rescan`, `/update`, `/status`, `/slots`, `/policy`, `/connect`, `/tool-setup` and `/account-sign-in`.
3. The runner calls the service back over ordinary HTTPS (`ServiceRoutes`, all under `/api/runner/`): `heartbeat`
   (keeps its tasks' leases), `progress`, `settle`, `inventory`, `policy`, `run-approval`, `update-progress`,
   `agent-capacity`, `repo-credential`, `telemetry-credential` and the `tool-setup/*` routes.
4. Queues are the durable record; the socket is the fast path. A runner that reconnects is offered whatever is still
   waiting for it.

For HTTPS workflow runs that use the machine owner's Git sign-in, the runner can call
`repo-credential` with `canPush: false` to check whether the workspace has a repository
connection. The runner discards any credential returned by that check. HTTP 204 signals an
absent connection. Request failures leave connection status unknown.

### GitHub Enterprise

A task's repository can be on github.com, GitHub Enterprise Cloud with data residency (`<name>.ghe.com`) or GitHub
Enterprise Server. The runner takes the host from the clone URL the service sends; a `github.*` ref (`github.issue`,
`github.pr`, `github.commit`) with no `repository` ref is cloned from the host of its `url` when that link points into
its `repo`, and from github.com otherwise. For that host:

- **Open pull request** calls `https://api.github.com` for github.com, `https://api.<name>.ghe.com` (GraphQL at
  `/graphql`) for ghe.com, and `https://<host>/api/v3` (GraphQL at `https://<host>/api/graphql`) for an Enterprise
  Server. A repository counts as GitHub when its host is github.com or `*.ghe.com`, or when its ref says so (a `github.*`
  kind, or a `repository` ref whose `repo` is `owner/repo`); Azure DevOps hosts never do.
- **The run's network allow-list** has the repository's host and every name under it (`<name>.ghe.com` and
  `*.<name>.ghe.com`, which covers `api.<name>.ghe.com`), as for github.com.
- **`GH_HOST`** is set in the run's environment to the repository's host when it is not github.com, so the GitHub CLI
  talks to that GitHub. Runs get no GitHub token in their environment on any host (no `GH_TOKEN` or
  `GH_ENTERPRISE_TOKEN`); git uses the run's repository credential.

### Other repositories in a task

A task can name repositories beside its main one with `repository` refs (`RefKinds.Repository`): `repo` is
`owner/repo` on GitHub or `org/project/repo` on Azure DevOps, and `url` the clone URL (without one, the runner uses
`https://github.com/<repo>.git` or `https://dev.azure.com/<org>/<project>/_git/<repo>`). A workspace on GitHub Enterprise
(`<name>.ghe.com` or an Enterprise Server) sends clone URLs on its own host; the runner never swaps it for github.com. The main repository is the
first repository-naming ref of any other kind, or the first `repository` ref when there is none, so services list
`repository` refs after the work's own refs. Older runners ignore `repository` refs whose `url` doesn't end in `.git`.

The runner checks the main repository out as before, then each other HTTPS or SSH repository (at most 10, repeats and
the main one left out) into a folder beside the main working folder named after the repository (`../app-tests`;
`-2`, `-3` … when the name is taken), at the ref's `sha` or its `path` branch when given. Each one asks
`repo-credential` with its own `repository` address and the role's `canPush`, and the run's credential helper answers
each address only with its own credential. A failed checkout of another repository doesn't fail the task: the prompt
lists the folders the agent has and marks the ones that failed. Code comes back with the task from the main folder only;
agents push branches in the others.

Runner status and machine inventory report `slotCeiling`, the maximum concurrency the runner
accepts. Current runners report 64 and clamp startup and dashboard settings to the range 1–64.
The service honors the ceiling reported by older runners. `slotMachineMax` continues to carry
size-based advice from the runner.

Timing and close codes come from the public `Groundhog.Protocol` package: the service pings every
`RunnerProtocol.PingInterval`, drops a connection silent for `SilenceTimeout`, and the runner reconnects after 1, 2,
4 … 30 seconds with jitter. Close codes (`RunnerCloseCodes`):

| Code | Meaning | Runner does |
|---|---|---|
| 1000 | Normal close | Stops |
| 1001 | The service is restarting | Reconnects with backoff |
| `CredentialRevoked`, `MachineRemoved`, `SessionReplaced` | Revoked, removed from the workspace, or a newer session took over | Stops; never reconnects |
| `TooManyConnections` | Too many connections for this machine | Reconnects with backoff |
| 4426 | This `mbus` is older than the service accepts | Self-updating runners update and reconnect. Image-managed runners require redeployment. |
| 4403 | The machine waits for an admin's approval | Reconnects later with a long backoff |

### Optional runner resource telemetry

The heartbeat response can advertise `supportsResourceSamples: true` for the current runner
connection session. An omitted or false flag means the runner omits `resources` from heartbeats.
Once negotiated, sample collection and reporting run every 15 seconds with at least one busy slot
and every 60 seconds when idle. The runner keeps any faster active lease heartbeat interval.
Every reconnect requires a new acknowledgement, including when the transport reuses the session
ID. Faster heartbeats can repeat the cached sample with its original sequence, timestamp and
window. Local runner `/status` can expose the latest sample as `resources` independently of
service support.

A `RunnerResourceSample` has `schemaVersion: 1`, a `sequence` that strictly increases for new
observations within the connection session, a UTC `sampledAt`, and `windowMs` for the
monotonic measurement window when known. `status` describes collection (`ok`, `partial`, `unsupported`, or `error`).
`reason` is an optional short code. Missing or null metrics represent unknown values.
A zero metric represents a measured zero.

| Optional field | Members |
|---|---|
| `cpu` | `utilizationPercent` (0 through 100 percent of effective capacity), `effectiveCpus` (may be fractional), `hostLogicalCpus`, `limitSource` |
| `memory` | `totalBytes` (effective capacity), `availableBytes` (within that capacity), `hostTotalBytes`, `limitSource` |
| `runner` | `cpuPercent` (of effective CPU capacity), `residentBytes`, `processCount`, `reason` (short code for partial or unavailable data). Covers the runner tree with owned task trees excluded. |
| `tasks` | Same fields as `runner`. Covers the union of the owned task trees, with each process counted once. |

`limitSource` is `host`, `cgroup-v1`, `cgroup-v2`, or `job-object` when known. Linux reports host-scoped counters for a resource whose container limit cannot be resolved. The sample stays partial and its reason identifies the failed cgroup check. Telemetry
contains only aggregate process usage. It carries no per-run identifiers, PIDs, commands or paths.
Reason codes carry no free-form diagnostics.

`MachineInfo` and `AgentInfo` may each carry a machine-level `resources` view under existing
discovery permissions. Its optional `sample` is the latest runner observation. `receivedAt` is
the service receipt time in UTC and `ageSeconds` is the age computed by the service. Both may
be absent or null. `state` is the service's placement classification (`healthy`, `elevated`,
`critical`, `stale`, `unknown`, `unsupported`, or `offline`). `reasons` contains classification
codes and defaults to an empty list. `slotsTotal` and `slotsBusy` describe slot counts when known.
Collection status is reported in `sample.status`.

### Optional agent accounts

A machine can run Claude Code and Codex as more than one account (`mbus account add`). Each account is the
agent's own settings folder (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`) under `~/.mbus-accounts/<kind>/<id>`, signed in
with the agent's own login. Its credentials never leave the machine.

- An inventory lists one `DetectedAgent` per account after the agent's own entry. An account's entry carries
  `account` (its id on the machine, such as `max-2`) and `accountLabel` (the name its owner gave it). The agent's own
  entry has neither.
- Any Claude Code or Codex entry may carry `accountKey`, which is the first 32 hex characters of
  SHA-256 over `messagebus.ai account v1\n<kind>\n<vendor account id>`. The vendor account id is Claude Code's
  `oauthAccount.accountUuid` or Codex's `tokens.account_id`. The key is the same on every machine signed in to the
  same account, so a service can treat their usage limits as one.
- A service that knows accounts keeps one agent per kind and account, and returns `account`, `accountLabel` and
  `accountKey` on `AgentInfo`. A service that doesn't know them keeps the first entry of each kind, which is the
  agent's own sign-in, and ignores the rest.
- The runner looks up a delivery's agent id in the service's latest `AgentInfo` list. For an agent with `account`,
  the run gets that account's settings folder, and the variables that would win over its login are unset:
  `CLAUDE_CODE_OAUTH_TOKEN`, `ANTHROPIC_API_KEY` and `ANTHROPIC_AUTH_TOKEN` for Claude Code, and `CODEX_API_KEY` and
  `OPENAI_API_KEY` for Codex. If the account was removed from the machine, or the agent id is unknown, the runner
  declines the delivery as `agent-unavailable` and scans again, at most once a minute.
- An `AgentCapacityReport` from an account's run carries `account`. The runner sends such reports only for agents the
  service listed with an account.

### Central agent accounts

The service advertises `centralAccountsV1` in `GET /api/server` capabilities when it keeps agent accounts for workspace
members, so many machines can run as an account without signing in on each one. The service holds a credential only
sealed to machines' device keys, and can't read it. Without the capability the client sends and reads none of this.

- `mbus account add <claude|codex> --central` signs in once on the machine, with the agent's own login:
  `claude setup-token` (credential `oauth-token`, a subscription token for `CLAUDE_CODE_OAUTH_TOKEN`) or `codex login`
  into a fresh home folder (credential `auth-file`, Codex's `auth.json`). `--credential access-token` (Codex
  Business/Enterprise, `CODEX_ACCESS_TOKEN`) and `--credential api-key` read the value from the terminal, hidden.
- `POST /api/w/{workspaceId}/accounts`, signed by that machine, sends `CreateCentralAccountRequest`: `kind`, `label`,
  `credential`, `exclusive` (true for `auth-file`), optional `accountKey`, `machines` (assigned machine ids, the
  capturing one included) and version 1 `seals` with an empty `accountId`. It returns the `CentralAccount`
  (`accountId` `acc_…`, `version`, `machines`, `sealed`: the assigned machines holding the current version).
- A `CentralAccountSeal` is the credential sealed to one machine's device key, like a key grant's sealed private key
  (`<encryption JSON, base64url>.<ciphertext, base64url>`), signed (ES256) by the sealing machine's device key over
  `mbus-account-seal-v1`, workspace id, account id, version, machine id, SHA-256 of `sealed` (hex), `sealedBy` and
  `signingKeyId`, one per line. A version 1 seal sent with the creation signs an empty account id.
- `GET /api/w/{workspaceId}/accounts` lists the accounts the caller can see; `GET /api/w/{workspaceId}/accounts/seals?machineId=`,
  signed as that machine, returns its seals of current versions. `PATCH /accounts/{accountId}` (label, machines) and
  `DELETE /accounts/{accountId}` are the dashboard's and `mbus account remove`'s.
- When it reports its inventory, a machine holding an account's current version seals it to assigned machines missing
  from `sealed` and sends them with `PUT /api/w/{workspaceId}/accounts/{accountId}/seals` (`CentralAccountSealsRequest`,
  same `version`). A machine seals only to the device keys the service lists for those machines.
- Each account this machine holds a current seal for is listed in its inventory as one more `DetectedAgent` of its
  kind, copied from the agent's own entry, with `account` set to the account id, `accountLabel` and `accountKey`.
- A delivery for such an agent opens the seal for that run only. `oauth-token` sets `CLAUDE_CODE_OAUTH_TOKEN`;
  `api-key` sets `ANTHROPIC_API_KEY` or `CODEX_API_KEY`; `access-token` sets `CODEX_ACCESS_TOKEN`; the other sign-in
  variables are unset. `auth-file` runs Codex with `CODEX_HOME` set to a folder of the run's own under
  `~/.mbus-accounts/central` holding the file and copies of the machine's `config.toml` and `AGENTS.md`. If Codex
  refreshed the file, the runner seals it to every assigned machine as the next version (`PUT …/seals` with
  `version` + 1) before deleting the folder.
- An `exclusive` account runs one run at a time. Before opening its seal the runner takes it with
  `POST /api/w/{workspaceId}/accounts/{accountId}/lease`, signed by the machine, which returns `CentralAccountLease`
  (`leaseId`, `until`), or 409 while another run has it. After the run, and after sealing a refreshed file back, the
  runner gives it back with `DELETE …/lease/{leaseId}`. A lease that isn't given back ends at `until`.
- A run that can't open its seal (removed, not yet sealed here) settles as abandoned, so the task can go to another
  machine.
- The dashboard can start the sign-in on the owner's own computer: the service sends `POST /account-sign-in`
  (`AccountSignInRequest`: `agent`, `label`, `machines`, `requestedBy`) over that computer's runner connection. The runner
  answers at once with `AccountSignInResult` (`status` `opened`, `not-installed` or `unsupported`, and a `message`) and,
  for `opened`, opens a terminal window (Windows, macOS) that runs `mbus account add <agent> --central --name <label>
  --machines <ids> --from-dashboard`. The person signs in in the browser that opens; the window then adds the account as
  above. A runner without the route answers 404, and the service falls back to showing the command.

### Agent keys

The service advertises `agentKeysV1` in `GET /api/server` capabilities when it keeps a workspace's **agent keys**:
organisation API keys that an admin pastes on the dashboard (Fleet, Agent keys) and assigns to runner groups (Fleet,
Groups) and single machines. Unlike a central account, the service holds the value (encrypted at rest) and seals a copy
to the calling machine's device key on every read. Without the capability the client sends and reads none of this, and
its runners keep using the sign-ins they find on the machine.

- Kinds and the variable each one sets for its agent's runs: `claude-code` (`ANTHROPIC_API_KEY`), `codex`
  (`CODEX_API_KEY`) and `copilot` (`COPILOT_GITHUB_TOKEN`; a fine-grained `github_pat_`, `gho_` or `ghu_` token).
- `GET /api/w/{workspaceId}/agent-keys/mine?machineId=<id>`, signed as that machine (any other caller gets 404), returns
  `MachineAgentKeys`:
  - `shared`: true when the machine is a shared runner (enrolled with a runner API key or a runner token).
  - `keys`: at most one `AgentKeyGrant` per kind, the one this machine uses. A key assigned to the machine itself wins
    over one assigned to a group the machine is in; among several of the same standing, the one added last wins.
  - An `AgentKeyGrant` has `keyId` (`akey_…`), `kind`, `label`, `version` (it goes up each time the value is
    replaced), `groupId` (the group it came through, absent when it is assigned to the machine itself) and `sealed`:
    the value sealed to the machine's current device key, in the form of a central account seal's `sealed`
    (`<encryption JSON, base64url>.<ciphertext, base64url>`, whose `keyId` is the device key), opened with
    `MessageCrypto.Open`. It carries no signature: it is the service's own answer to the machine's signed request.
  - A machine whose device key the service doesn't list gets no keys. The service audits each read that returns keys.
- **Shared runners use agent keys only.** With the capability, a runner whose `shared` is true ignores sign-ins found on
  the machine (`claude login`, `codex login`, Copilot's saved login, agent variables such as `ANTHROPIC_API_KEY` in its
  own environment) and central accounts. Its inventory reports an agent kind with no key as `signedIn: false` with
  `notReady` "No agent key assigned", and an agent kind with a key as signed in. (The kinds above; OpenCode and
  Antigravity CLI have no agent keys and keep their own settings.) The service refuses to assign a central
  account (a person's subscription) to a shared machine.
- **Personal machines** keep their own sign-ins and central accounts. An agent kind with an assigned key (an admin put the
  machine in a group, or assigned the key to it) runs with the key instead of the machine's own sign-in; a central
  account's agent still runs as its account.
- A run of an agent kind with a key gets the opened value in that kind's variable, for that run only, and the other
  sign-in variables of that agent are unset: `CLAUDE_CODE_OAUTH_TOKEN` and `ANTHROPIC_AUTH_TOKEN` for Claude Code,
  `OPENAI_API_KEY` and `CODEX_ACCESS_TOKEN` for Codex, `GH_TOKEN` and `GITHUB_TOKEN` for Copilot. Runs of other
  agents never see it.
- The runner reads its keys at start, on every reconnect and on a change notice, and keeps the answer in memory. It may
  keep the last answer on disk (`agent-keys.json` in the mbus home, `0600` outside Windows) so a restart while the
  service is unreachable still has its keys: the values in it are sealed to the device key and open nowhere else.
- **Change notice.** When a key's value or assignment, a group's members, or a runner API key's group changes, the service
  sends `POST /agent-keys` (`RunnerRoutes.AgentKeys`) with `{}` over the runner connection of each machine it
  affects that is connected. The runner answers 204 at once, then reads its keys again and, when they changed, scans and
  reports its inventory. A runner without the route answers 404, which the service ignores. There is no polling.
- **Runner API keys name a group.** A runner API key (`ApiKeyScopes.Runner`) may name a Fleet group on the dashboard. A
  machine that enrolls with it joins that group, so a new container has its group's agent keys from its first start.
  Nothing changes on the wire for enrollment.

## End-to-end encryption

Message bodies and attachments are encrypted on the sending machine and opened on the receiving one; the service
stores public keys and sealed key grants and can't read either. [security-model.md](security-model.md) describes the
scheme in full: AES-256-GCM content, content keys wrapped with ECDH-ES+A256KW to the target role's or the
workspace's P-256 key (RSA-OAEP-256 for RSA recipients), attachments as a chunked stream (`MBS1` header, 64 KiB
chunks), and role keys handed to machines as signed grants. The wire form is `EncryptionInfo` next to the
ciphertext. Changing an algorithm, a layout or a signed canonical string is a protocol change: old ciphertext must
still open for as long as it is kept.

End-to-end encryption covers messages between runners only. Job data (job artifacts, their files, item statuses,
step conversations and exhibits) is readable by the service; see [Job artifacts](#job-artifacts-optional-jobartifactsv1).

### Refused sends on the job (optional, `sendRefusalsV1`)

A service that lists `sendRefusalsV1` in `GET /api/server` keeps a job's refused sends, so the job's page says why no
task arrived. It records the `send` and `send_many` calls it refuses itself. The local server reports the ones it
refuses on the machine before anything is sent (a key that has to be replaced first, a body that looks like a secret,
a repository that can't be sent, a malformed `dependsOn`):

- `POST /api/w/{ws}/projects/{projectId}/send-refusals` with `{to?, type?, title?, code?, message}`: `to` is the target
  as text (`role:tester`), `code` the tool error code, `message` its text. The job is the send's `projectId`, else its
  `jobId`, else the session's job; for `send_many`, the batch's `projectId` or the first message's. The caller needs
  permission to send and must see the job: `invalid-input` without a message, `not-found` for a job it can't see.
- The local server reports only to a service that lists the capability, waits at most 5 seconds, and ignores every
  failure: the agent gets the same refusal either way. It doesn't report `unavailable` or `unsupported` errors, or
  anything the service answered (the service has recorded those).
- `GET jobs/{id}` adds optional `sendRefusals`: the latest five, oldest first, each `{at, source: service|mbus, code,
  message, to?, type?, title?, machineId?, count, firstAt?}`. The same refusal again counts up `count` instead of adding
  one. It also adds optional `coordinator: {agentKind?, agentId?, machineId?, checkedInAt}` for the session that
  coordinates the job.

### Key grants: one key per workspace (optional, `workspaceKeyHoldersV1`)

A service that lists `workspaceKeyHoldersV1` in `GET /api/server` lets any machine that holds the workspace key do the
key work that only an admin's computer could do before. `mbus` switches when `GET /api/w/{workspaceId}/keys/grants/missing`
answers (an older service answers 404, and `mbus` keeps a key per role and the admin-only rules).

- **Sealing.** Every target, roles included, is sealed to the current workspace key. Roles only route. Messages sealed to
  role keys before the switch still open with the role-key grants machines hold.
- `GET keys/grants/missing` returns `[{machineId, machineKeyId}]`: the enrolled, approved machines with no live grant of the
  current workspace key sealed to their current machine key. A machine that signed in again with a new key is listed.
  Members, machines and API keys (read or send) may call it.
- `POST keys/grants` accepts a workspace-key grant from a machine that holds that version (a live grant of it, or of the
  version that signed it), signed with its own machine key. Shared runners count. Role keys still need a key manager.
  The same grant again, sealed to the same machine key, answers 200 and stores nothing, so several holders may answer.
- `POST keys/grants/request` (`{}`), from a machine with no grant of the current version, answers `{asked}`: how many
  connected holders the service told. The service tells them with `POST /key-grants` (`RunnerRoutes.KeyGrants`, `{}`)
  over the runner connection, at most once per 30 s per machine. The runner answers 204 at once, then reads the
  missing list and grants. A runner without the route answers 404, which the service ignores.
- `mbus` runs the same pass whenever it loads its keys (a send, a runner scan or reconnect): it grants the workspace key
  to every machine in the missing list, or, when it lacks the key itself, asks for it.
- **Replacing.** When `GET keys/rotation` says the workspace key must be replaced (a machine was removed), a holder's
  `mbus` revokes the lost machines' grants (`DELETE keys/grants/-/{machineId}`, allowed to a holder only for a machine
  in `mustLoseAccess`), makes the next version and publishes it with `POST keys` signed **with the current workspace key**
  (`signingKeyId` is its key id; the signature covers `KeySignatures.CanonicalString`). The service accepts a holder's
  publication only then. Key managers may sign a new workspace key the same way. `mbus keys rotate` stays admin-only.
- **Trust.** A computer accepts a new workspace key version without asking when a chain of versions, each signed by the
  one before, leads back to a version it already accepted (`KeyTrust`). Anything else is refused until a person runs
  `mbus keys trust workspace`, as before.

## Attachments

`src/MessageBus.Attachments.Client` packages a repository range as a git bundle (or a patch, or takes a file), seals it
to the recipient's key, asks the service for an upload link, uploads the ciphertext and puts an `AttachmentRef`
(id, name, format, size, SHA-256, content type, branch and base commit for bundles, and its `EncryptionInfo`) in the
message. The receiver asks for a download
link, downloads, checks the hash, opens it and, for a bundle, verifies it before fetching it into the repository.

For local `send` and per message in `send_many`, attachment order is existing `attachments` followed by the
results of packaging `attach`. Only the first Git bundle in that order is eligible for automatic incremental
packaging, send history bookkeeping, and runner checkout history recovery. Files and patches do not take that
position. Later bundles default to whole history. When the sender has a configured Git remote and a base
inferred from send history is local-only, packaging uses the closest published ancestor available in its
remote-tracking refs or sends the whole history if the histories are unrelated. Packaging preserves an
explicit base, the task's starting commit used by default for settle attachments, and the base used for
runner result bundles. The attachment reports the base actually used and the
send notice lists the advertised prerequisites. An empty `base` requests whole history. For an incremental
bundle the runner tries a local code copy containing every prerequisite, then the repository named in the task,
then requests history from the sender. If `fetch_attachment` still reports missing prerequisites, fetch into a
repository that has them or request a resend with `base: ""`.

The local attachment spec accepts optional `expectedHead` for Git bundles in `send`, `send_many`, and `settle`.
It is a full 40- or 64-digit hex commit SHA checked against the branch advertised in the finished bundle before
its upload. A mismatch reports the attachment field and both commits. A send or batch with a mismatch is never
published. A runner settle with any pinned bundle fails if packaging any attachment fails and discards an earlier
kept reply. Staged uploads from earlier attachments can expire. The local server consumes `attach` and sends only
the packaged attachment references to the hosted MCP endpoint.

Local `retry` can repackage a single bundle or patch from the supplied repository. To resend a task with
multiple code attachments, use a fresh `send` with an explicit repository and branch per bundle or patch and
set `expectedHead` on each bundle to pin the intended tip.

## Updates

Defined in `src/MessageBus.Contracts/Releases`. `mbus` installs updates two ways:

- **As a .NET tool** (`MessageBus.Ai.Cli` from nuget.org, the usual install): `dotnet tool update`, run by `mbus
  update` or by the runner's service through a private applier copy.
- **As a standalone file**, from a signed feed the service serves anonymously at `/api/releases/{channel}/{file}`
  (channels `stable` and `preview`; a mirror or a folder can serve the same layout). Each channel holds
  `manifest.json` and its detached signature `manifest.json.sig` (ECDSA P-256, base64 or base64url, DER or P1363),
  `manifest-<version>.json` for pinned versions, and the files the manifest names with their size and SHA-256. Only
  a manifest signed with the release key built into that `mbus` is installed.

Public feed selection stays `MBUS_UPDATE_FEED` > workspace mirror > selected API base plus
`api/releases/{channel}/`. A mirror is an explicit artifact source, never a credential authority or API fallback.
The CLI uses a dedicated public transport, separate from both API and anonymous discovery pipelines, with no
cookies, ambient/proxy credentials, default headers or redirects. Every 3xx (including same-origin) is terminal.
HTTP(S) source URLs cannot contain userinfo, query, fragment, whitespace or backslashes. Explicit HTTP custom/local
feeds remain supported; the release signature remains mandatory. Payloads stream through the existing size/hash
checks. TLS validation, the existing release public key, exact signed manifest bytes, pinned-version and downgrade
checks are unchanged. Public stamp metadata and mirror configuration never authorize sending profile credentials.
Callers constructing `HttpReleaseSource` must supply `HttpReleaseSource.CreateHttpClient()`; arbitrary clients and
factory clients with added default headers refuse before contact. The constructor signature remains available.

The current signed manifest contains version/channel/publication time and RID/name/size/SHA-256 file entries.
It does **not** sign a mirror origin, stamp or credential authority. A valid signature authenticates those release
bytes and payload hashes, not the identity or location of the mirror serving them. No origin field, advertised
release key or mandatory manifest extension is introduced. Requiring cryptographic mirror-origin identity would
need a separately frozen additive signed-metadata contract and publisher support.

The service asks a runner to update with `POST /update` on the runner connection (`UpdateRequest`: version or
`latest`, whether it is pinned, the channel, a mirror, and how the runner is installed). The runner takes no new
work, lets running tasks finish, reports each stage on `/api/runner/update-progress`, installs, and exits with code
75 so its service manager starts the new version. It reports how the update went with its next inventory
(`RunnerUpdateReport`). Standalone releases compare as SemVer and ignore `+build` metadata (`ReleaseVersion`).
For a .NET tool, the runner compares the requested release against the normalized NuGet package version from the
store entry containing its running assembly. It uses package versions for update attempts, recovery and outcome
reports. The assembly's informational version remains available in the runner's inventory and `mbus --version`.

Image-managed runners report `updates.canUpdate: false` and an `updates.reason` in inventory
with the replacement image and redeploy instructions. They answer `POST /update` with an
`ended` progress report and a `not-installed` outcome using that reason. Close code 4426
requires the operator to redeploy with a supported image.

## Making a change to the protocol

1. Change the client here first, with this page updated. The new client must still work with the service that is
   live now.
2. Release the client.
3. The service adopts the release and starts using the new behaviour.
4. Users update `mbus`.

## Required task verification

The local `directory` accepts optional `verificationRepositoryId` in `github:<numeric-id>` form.
The local MCP server forwards the ordinary role filters to the service's `directory` and uses the
same authenticated HTTP client for
`GET /api/w/{workspaceId}/environments?repositoryId=github:<numeric-id>`. This endpoint requires
`workspace.messages.send`. Its response is exposed as optional `DirectoryResult.verification`:

- `registryVersion` (currently 1) and `requiredTaskRequestsSupported` (boolean).
- `recipes[]` with `id`, `revision`, optional `nodeMajor` and `checks[]`. The initial recipe is
  `node-npm-ci` at revision 1 with Node 24 and checks `test`, `typecheck` and `build`.
- `environments[]` with `id`, `version`, `recipeId`, `recipeRevision` and
  `approvedSharedMachineCount`. The count records approval, independent of availability.

Ordinary directory calls make no discovery request. A 404 from the discovery route leaves the role
directory intact and omits `verification`. Missing discovery, an unknown registry version or
`requiredTaskRequestsSupported: false` blocks required dispatch. Discovery describes approvals for the
specified repository. The verified send independently authorizes the pinned execution target and the
requested checks, including when no eligible runner is currently available.

A role task can require a workspace-approved environment through the optional
`SendInput.verification` object `{environment, requiredChecks}`. Both properties are required when
the object is supplied. Phase-one check keys are `test`, `typecheck`, `build` and `browser`.
Browser verification is blocked until a compatible implementation is enrolled. The hosted service
must validate role permission, workspace approval, repository provenance and check selection before
queuing any work. Labels, encrypted bodies and bundle metadata cannot establish repository provenance.

The local `send` tool and `mbus send --input` accept the same object. `mbus send` also accepts
`--environment <id>` with repeated `--required-check <key>`. The local server sends the sealed
request to the service-only `send_verified` tool on `/mcp`, using the same input and result types as
`send`. A batch containing any such request uses `send_many_verified` with the ordinary batch
input and result types. The service must validate verification for the whole batch before
enqueueing any member. A service that does not implement the new tools rejects the call. The local
server never retries through the ordinary send tools. The ordinary service send tools must reject
explicit verification requirements and must never downgrade an inherited requirement. Dedupe must
not return a task with weaker requirements.

Before packaging a required send or any member of a mixed batch, the local client reads the
authenticated `/environments` registry (without a repository filter) and requires
`registryVersion: 1` and `requiredTaskRequestsSupported: true`. It then checks `tools/list` for
the particular verified handler. A listed tool alone never authorizes dispatch. A missing,
disabled, malformed or unsupported registry, or a missing handler, refuses the whole request
without creating ordinary children. Ordinary sends do not make these negotiation requests.
`McpToolCatalog.Tools(local: false)` omits verified tools and optional verification request schemas
by default. A service with their handlers installed explicitly uses
`Tools(bool local, IReadOnlySet<string>? only, McpCatalogFeatures features)` with
`McpCatalogFeatures.VerifiedTasks`. The original two-parameter signature and all constructor
signatures remain available. The flags in `MessageBus.Contracts.Mcp` are `None = 0`,
`VerifiedTasks = 1`, `Retarget = 2`, and `RoleProposals = 4`; the latter two reserve integration
values and do not enable additional tools here. Name filtering cannot enable an unsupported
feature. Local `send` and `send_many` retain the supported verification request schema and route
negotiated requests to the service-only tools, which remain hidden locally. Catalog visibility
never replaces the live registry/handler preflight or service authorization.

The service persists the normalized request as `MessageEnvelope.verification`, including on the
root message used by local retry. Retry sends it again with `sourceThreadId`. The service must
check the source thread's persisted requirements even when an older client omits this object, and
retain the requirements and pinned definition on retry and replay. The service rechecks approvals
and runner eligibility at claim and checks that the immutable input still matches its authorization.

`TaskDelivery.verification` is optional and carries the service-pinned
`{environment, recipe, version, digest, nodeVersion, npmVersion, repository, remote, revision,
baseRevision, requiredChecks}`. All members of a supplied snapshot are required. The first recipe
is `node-npm-ci`. `repository` is the trusted repository identity, `remote` the authorized HTTPS
remote, and `revision` and `baseRevision` full immutable commit IDs. The service sends required
deliveries exclusively to positively enrolled, compatible runners. A runner that cannot provide
the required execution boundary declines before checkout with `verification-unavailable`. The
service records the blocked reason independently of ordinary task completion.

Eligible runners report `verification:node-npm-ci-v1` in `MachineInventory.capabilities`.
Runtime enrollment and capability advertising stay disabled until the shared protected-execution
lifecycle supplies current session/generation/recipe/policy/proof-bound readiness, including
storage bounds, authenticated receipts and cleanup proof. The internal readiness adapter defaults
to unsupported; owner environment settings and executable/bubblewrap preflight cannot establish
this readiness. Inventory and delivery admission re-read the adapter, so missing or invalidated
readiness withholds the capability and refuses required deliveries before checkout. The
service also needs to positively enroll the runner in the workspace's approved pool and match the
delivery's pinned environment and repository. The capability alone does not attest to deployer
egress control or authorize a delivery. [Dedicated Node verifier setup](node-verifier.md) describes
the required runner settings and the supported recipe.

The verifier fetches both pinned full SHA-1 commit IDs from the approved HTTPS remote and requires
the base to be an ancestor of the input revision. If anonymous fetch fails, it may use the
existing repository credential endpoint for the held delivery and exact approved remote with
`canPush: false`. The service must honor the read-only request for verified editing deliveries
as well as reviews. The runner uses this credential only for the pinned Git fetch. It accepts a
single repository without a session resume. An optional input bundle does not establish provenance
or supply objects to the verifier. A review (`task.review` or a dot-delimited subtype) checks the
pinned input. An editing run starts on `mbus-verified` with dependencies restored using the fixed
recipe. It checks the committed descendant on `mbus-verified` in a fresh checkout after the agent
exits. The runner serves the agent's settle reply but owns code
return for verified tasks. Its reply attaches the exact checked commit and the runner settlement
includes the corresponding `git.commit` ref. The runner cannot report a coding pass before that
reply has been accepted. Neither the send contract nor the shape of the verification snapshot changes.

Only authenticated runner settlement at `POST /api/runner/settle` may report
`RunnerSettle.verification`, accompanied by `verificationAttempt` and `verificationDigest`.
The service checks these against the current lease, pinned definition and required immutable
revision. The agent's MCP `settle` has no such field. The verification
result shape is `{state, environment, reason?, revision?, checks?}`, with `checks` entries
`{name, state, reason?}`. State values are `pending`, `blocked`, `failed` and `passed`. A
pass requires all requested checks to have run successfully at the required revision. The Node
runner uses fixed reason codes when present: `revision-unverified`, `dependency-policy-changed`,
`toolchain-missing`, `restore-failed`, `check-failed`, `check-unavailable`, `timed-out`, and `cancelled`.
The dependency policy code indicates that a supported manifest, lockfile, or Git attributes file
differs from the approved base. Process output does not appear in these fields.

The service exposes this result as optional `verification` on full thread summaries and compact
status tasks. Omission represents legacy work. Optional `currentFrictionKinds` is authoritative
when present, including an empty array. Existing `frictionKinds` continues to represent history.

### Delivery usage on resumed sessions

A delivery's settlement usage covers only that delivery. Claude Code v2.1.277 and later
restore cumulative cost and per-model tokens on resume. Before starting the resumed process,
the runner snapshots the transcript's last `cost-state` in a cancellable, bounded tail read and subtracts it from result totals,
including error results and the final result after background turns. Duration remains local
to the process. A CLI whose totals restart below the saved baseline is counted from zero.
If the saved baseline is missing, malformed or unreadable, only the current process's observed
assistant calls supply token counts; total and per-model cost stay unknown. Transcript access
failures do not prevent the agent from running, and cancellation still stops the run.
Codex `turn.completed` usage is already per turn and is summed only within the current process.
This normalization changes no wire fields and requires no server feature negotiation.

## Workflow task contracts

The service advertises `workflows` in the `GET /api/server` capabilities array.

A service that can consume code from multiple workflow repositories advertises `workflowRepositoryBranchesV1`.
A runner can then return one git-bundle attachment per changed HTTPS repository in a workflow reply.
The sealed body carries `data.repositoryBranches` with a `repository` URL, `attachmentId`, `branch` and
`commit` for each bundle. The URL comes from the delivery, and the runner verifies the attached branch
and commit against the checkout. A runner that can open pull requests from these results advertises
`action:open-pull-request-repositories-v1` in its inventory. A consumer matches the repository against the repositories authorized
for its delivery, and matches the named commit against the bundle header before importing the branch.
Against a service without the capability, the runner returns the primary repository as before and keeps
secondary checkouts with unreturned commits for recovery.

Clients check the configured service for this token before sending workflow fields.
The service only dispatches workflow payloads when this feature is enabled.
On each inventory scan, the runner refreshes its `action:<name>` capabilities
when the configured service advertises `workflows`. It reports
`action:run-command` and `action:open-pull-request`, and adds
`action:record-walkthrough` when Node.js and a Playwright browser cache entry
are present. The runner checks `PLAYWRIGHT_BROWSERS_PATH` or the platform's
default Playwright cache without launching a browser or downloading files.
If the service does not advertise `workflows`, the inventory omits all
`action:` entries.

- `SettleResult.outcome` is the optional outcome word selected for the step.
  The runner's local `settle` tool accepts a top-level `outcome` argument.
  For a delivery with a step context, an agent that completes the step settles as
  `succeeded` with an exact, case-sensitive match in `allowedOutcomes`, excluding
  the built-in `timed-out`, and reports any checks it couldn't perform as friction.
  If the agent couldn't do the step, it settles as `failed` and can omit `outcome`.
  An empty string is treated as an omitted outcome. The `failed`, `abandoned`,
  and `cancelled` statuses accept an omitted outcome or the `failed` outcome
  if the step allows that word.
  Other outcome words paired with these statuses return `invalid-input` for
  `result.status`. A required but missing outcome or a disallowed outcome returns
  `invalid-input` for `outcome`. The runner sends the accepted word in its
  final `SettleResult.outcome`. A run without an accepted settle reports no
  outcome. The local tool ignores the argument for deliveries without step context.
- `TaskDelivery.stepContext` is optional service-provided metadata with
  `jobId`, `stepId`, `stepName`, `round`, `allowedOutcomes`, and `inputs`.
  Each input contains `fromStep`, `threadId`, and `what`.
  Optional `keepExhibitsLocked` is obsolete: a service that advertises `jobArtifactsV1` no longer sends it, and a
  runner seals exhibits for it only against a service without `jobArtifactsV1`; missing means false
  (see [Job artifacts](#deprecated-still-working)). Optional `requiredArtifacts`,
  `verdictOutcomes`, `closeFindings` and `maxInputRounds` are described under [Job artifacts](#workflow-steps-and-tasks).
  Before launching an agent, a runner reads each `result` or `branch` input's latest
  `.reply` message through the existing thread-messages route, opens its body with
  the machine's keys, and downloads attachments through the existing attachment
  download-link route. Stored bodies use the existing message-body route; no
  plaintext result is sent to the service. The configured service must advertise
  `workflows` before input retrieval starts.
  Inputs appear under `.mbus/inputs/<fromStep>/` in the checkout: `summary.txt`,
  `result.md`, document attachments under their own names, and `exhibits.json`
  (the reply's exhibit metadata array) when present. A `branch` input also imports
  and checks out the bundle's named local branch and records it in `branch.txt`.
  The runner excludes `/.mbus/` through `.git/info/exclude`, and the prompt lists
  the relative input folders. `work-item` needs no fetch; unknown `what` values
  are ignored with a log line. An unavailable, invalid, or undecryptable input
  settles the run as failed with `failureCategory: "unreadable"` and the source
  step in its error, before any agent starts. Existing routes and payloads are unchanged.
  An Orchestrate agent step can forward a child's branch through this same reply path;
  it need not commit or check out that branch. Call `fetch_attachment` on the child's
  reply with its `threadId` and `attachmentId`, then call `settle` on the Orchestrate
  delivery with a `reply`, a successful result, an allowed `outcome`, and
  `attach: [{format: "git-bundle", branch: "<fetch result ref>", expectedHead: "<fetch result commit>"}]`.
  The local tool packages the fetched ref with the existing workflow bundle base logic,
  preserving unpublished child history while excluding only the checkout's remote history.
  Later steps receive it with `what: "branch"` from the Orchestrate step, and an
  Open pull request action can name that step in `branchFrom`. No `result.outputs.branch`
  value or new attachment format is involved.
- A runner that stops a task for exceeding `TaskDelivery.costCap` settles it as
  failed with `failureCategory: "cost-cap"` and reports the estimated cost and cap in `error`.
- If Antigravity exits cleanly without an accepted settle and reports a blocked action,
  the runner uses that action's kind in the failed result's `error` when no settle
  refusal or CLI error takes precedence. The denied target is omitted.
- `TaskDelivery.runnerAction` is an optional request to the runner. Its `kind`
  identifies the corresponding parameters object:
  `run-command` uses `runCommand` with `command`, optional checkout-relative `folder` (defaults to the root), optional `timeLimitMinutes` (defaults to 30), and optional `variables` for non-secret environment values passed to that command and its children. Variable names use ASCII letters, digits and underscores, starting with a letter or underscore. The runner refuses reserved names and names that differ only by case. Dispatch a command with `variables` only to a runner that advertises `action:run-command-variables-v1`;
  `runCommand.secrets` optionally lists bindings with a runner secret `name` and an optional environment variable name `as` (defaults to `name`). Dispatch with secret bindings only to runners with `action:run-command-secrets-v1`. Their inventory reports optional `secretNames`, a list of available names. Values stay on the runner. If any binding cannot be resolved or would overwrite another variable, the runner refuses the command before starting it;
  `open-pull-request` uses `openPullRequest` with `branchFrom`, `base`, and optional `autoMerge`, `docsImpact`, and `howTested`;
  `record-walkthrough` uses `recordWalkthrough` with `url`;
  `roll-back` uses `rollBack` with `deploymentId`.
  For an unsupported kind, the runner accepts the delivery and settles it as
  failed with `failureCategory: "refused"`, without starting an agent.
- The `open-pull-request` runner action uses the repository named by the task.
  When the branch step returns `repositoryBranches`, it opens or reuses a pull
  request for each returned repository authorized by the task and returns the
  pull request refs together. Each follows the same description, work item,
  and auto-merge rules.
  The optional text fields `docsImpact` and `howTested` carry the Code step's
  reported documentation impact and test summary. For each field the service
  omits, the runner looks for the corresponding `how-tested` or `docs-impact`
  value in the decrypted branch step reply. Report text introduced by a heading
  skips blank lines after the heading and ends after the first paragraph or
  leading fenced block.
  New pull request descriptions include, in order, the branch step summary,
  a workflow job link resolved against the runner's server URL when available,
  other step summaries, explicitly publishable step notes, the commit messages
  and change size under **What changed and why**, **How tested** when reported,
  exhibit evidence when available, a work item reference when available, and
  a `Docs impact: <value>` line. The docs impact defaults to `not reported`.
  A readable, regular `.github/pull_request_template.md` on the base branch
  follows the docs impact line when it is at most 65,536 characters. The runner
  omits missing or unusable templates and continues opening the pull request.
  The runner prefers `refs/remotes/origin/<base>`
  and falls back to `refs/heads/<base>` when the remote-tracking ref is missing.
  Steps can opt in to publishing notes with a string
  `prNotes` property in the reply's structured `data`. The general reply
  details stay private apart from explicitly labelled report values. The runner
  scans description sources for secrets, strips mention prefixes from agent-written
  text, and limits their length to fit the description.
  On GitHub, `autoMerge: true` requests squash auto-merge for ordinary branches
  and defers to the queue's merge method for queue-backed branches. If GitHub
  refuses auto-merge for a queue-backed branch, the runner tries to enqueue
  the pull request directly. If queue detection fails, the runner requests
  squash auto-merge. After a refusal, the runner checks the PR's queue status
  and attempts to enqueue only if GitHub confirms the queue is enabled. A
  queue entry for the pushed head satisfies a repeated delivery, including
  when the initial lookup fails and the enqueue request is refused.
  If the runner cannot enable auto-merge, enqueue, or complete the applicable
  immediate squash merge fallback, it settles as failed with the open
  `github.pr` ref.
  For Azure DevOps Services the task names it with an `ado.workitem` ref whose
  `repo` is `org/project/repo`. The runner uses the existing push credential
  request, pushes the source branch, and reuses or creates an active pull
  request for the source and base branches. With `autoMerge: true` it
  requests squash auto-complete. It settles with `opened` and an `ado.pr` ref
  containing `repo`, `number`, and the pull request web `url`.
- The `record-walkthrough` runner action runs the checkout's Playwright Test
  configuration with the project's installed dependencies and the browsers on
  the runner. It records video, screenshots, and traces and uploads them using
  the existing exhibit route. Screenshot captions come from the Playwright
  attachment name or the file name for screenshots written to the test's
  output folder. The action settles with `recorded`, `tests-failed` (with
  available exhibits), or `nothing-to-record` if the checkout has no Playwright
  configuration. A missing required browser fails the action with an error.
- A `Ref` of kind `exhibit` carries an `exhibit` object with `name`,
  `mediaType`, `size` in bytes, and optional `caption` and `result` fields.
  The runner sets `result` to `true` for its own result document when the
  service advertises `runnerResultExhibitsV1` (deprecated with the result document under `jobArtifactsV1`).
- `SettleResult.outputs` is an optional object of a workflow step's named
  values: each key the step declares, with text, a number or `true`/`false` for
  a value shown on the job page, or `null` for a private value the agent wrote
  in its reply. The service checks keys and values against the step and returns
  `invalid-input` for `result.outputs.<key>`. The local `settle` tool forwards it
  unchanged, and also accepts `outputs` beside `result` (as the service does).
  For a runner task, the agent's reply-only settle carries it to the service
  while the delivery is still held, and the runner's final `SettleResult`
  repeats it for a succeeded run only.

### Local workflow and job tools

The local MCP server offers these six names when `GET /api/server` advertises
`workflows`. The backing REST routes are scoped to `/api/w/{workspaceId}`.
If a workflow route returns HTTP 404, the tool reports “Workflows are not
switched on for this workspace.”

For other non-success responses, the shared helper maps HTTP 400 and 422 to
`invalid-input`, 401 and 403 to `forbidden`, 409 to `conflict`, 429 to
`limit-reached`, and all remaining statuses to `unavailable`. It uses the
first non-blank JSON string from `error` or `message` as the MCP error message.
If the body cannot be parsed as JSON, the helper uses the trimmed body when it
is non-empty, is at most 500 characters, and does not start with `<`.
Otherwise, when no message is available, it reports the endpoint and HTTP
status. A non-blank JSON string `field` is passed through unchanged as `field`.
The factory and rule-book tools use the same helper.

- `list_workflows {}` reads `GET workflows` and returns `{workflows}`, with
  each workflow's `id`, `name`, `description`, `state`, optional
  `publishedVersion`, and `settings`.
- On servers advertising `workspaceStatusV1`, `status` without thread or project IDs lists recent workspace threads and visible workflow jobs. Optional `factoryId` scopes recent activity. Compact tasks can include `sender` and `projectId`. Optional `waiting` maps thread IDs to a reason and missing requirements.
- `start_job {workItem, workflow, instructions?, limitUsd?, runsOn?, repository?}` resolves
  `workflow` as a case-insensitive id or name using `GET workflows?workItem=<key>`,
  falling back to `GET workflows` if no match is found, and
  posts the resolved `workflowId` with the other fields to `POST jobs`.
  For GitHub items, the local tool also tries the starter's own `gh` to supply
  the optional `workItemTitle` and `workItemBody` described below.
  It returns `{jobId, url, state, workflow}` as soon as the job is created.
  The service runs the job after the calling session closes.
  The optional `repository` is sent only when the service advertises `jobRepositorySelectionV1`.
- `job_status {jobId}` reads `GET jobs/{id}` and returns `{jobId, url, title?, description?, state,
  spentUsd, limitUsd?, activeStepIds, steps, drivenBy?, takenOver?, workItem?, path?, slots?, idleWarning?}`.
  The tool passes through the service's display title and description when present.
  When sent by the service, `drivenBy` is `workflow` or `session`, and
  `takenOver` has shape `{who: {id, name}, at}`. The tool passes `workItem`
  and `path` through as JSON. Each run in `steps` contains `stepId`, `round`,
  `state`, and optional `outcome`, `agent`, `machineId`, `waitingOn`,
  `threadId`, `error`, and `costUsd`. Both job tools use `<server base URL>/jobs/<job id>` for
  the dashboard link.
- The local client also reads `GET /api/w/{workspaceId}/jobs/{jobId}/slots` for
  `job_status`, `mbus job show`, and `mbus status` when an explicit or current job is known.
  The response is `{running, queued, machines, freeSlots, warnAt?}`. The service
  computes eligibility using the job's execution scope. `machines` counts
  machines currently running the job's tasks, and `freeSlots` counts free slots
  across all eligible runners. The service sets `warnAt` for
  hands-on jobs eligible for an idle-capacity warning. The client returns this
  snapshot as `slots` and sets `idleWarning` when there are free slots and its
  clock has reached `warnAt`. Any failed snapshot request or invalid response
  omits both fields. Cancellation propagates. Service notices about
  idle capacity already flow through `send`, `send_many`, and `wait` in `notice`.
- On servers advertising `signedJobRestartV1`, `mbus job restart <job> --step <step>`
  and the local `restart_job {jobId, stepId}` tool send a signed
  `POST /api/w/{workspaceId}/jobs/{jobId}/steps/{stepId}/restart`. The empty
  `202 Accepted` acknowledges starting again from that step and stopping any
  running steps. The client reports `{jobId, stepId}` and preserves the message on
  a `409 Conflict`. The service still checks factory access, job ownership or
  admin rights, and the execution scope. Older services receive no restart request.
- `find_job`, `ensure_job`, and `complete_job` use the same arguments,
  results and handlers as `find_project`, `ensure_project`, and
  `complete_project`, respectively. The project names stay available as
  aliases for one release, including on servers without the capability.
- When `GET /api/server` advertises `jobPlanV1`, the client forwards the optional
  `plan` string in the existing `ensure_project` request (`ensure_job` locally).
  It is Markdown, limited to 16 KiB of UTF-8. A supplied value replaces the plan,
  omission or null preserves it, and an empty string clears it. An oversized
  plan is an `invalid-input` error on field `plan` (HTTP 400 from the service).
  Only callers authorized to coordinate the job may write its plan.
  Without `jobPlanV1`, the local tool omits any non-null plan before forwarding
  and returns an optional `notice` on success explaining that the plan was not saved.
- The project object from ensure or find and the job object from
  `GET /api/w/{workspaceId}/jobs/{jobId}` expose optional `plan` and ISO 8601
  `planUpdatedAt` fields to existing job readers. Both fields are omitted when
  there is no plan. `job_status` returns the same fields and `mbus job show`
  displays the plan. The human-readable view escapes terminal control characters
  and preserves line breaks. JSON output preserves the original plan text.
  Plan text travels over authenticated HTTPS and is stored
  with the service's job data under its access controls and encryption at rest.
  Plans are readable by anyone with access to the job.

### Rule book tools

The service advertises `ruleBookV1` in the `GET /api/server` capabilities array
when agents can read the workspace rule book and propose changes. Only then
does the local MCP server list `rules_search` and `rules_propose` (also to
runner-started workers) and the optional `result.rulesApplied` field of
`settle`; without it a call returns `unsupported` after reading only
`/api/server`. Both tools are local only and use routes scoped to
`/api/w/{workspaceId}/agent-rules`, signed as the machine. Like role proposals,
both requests include `X-Mbus-Agent` when the calling agent id is available.
In a runner task, the id comes from the task delivery.

- `rules_search {query?, tags?, kind?}` reads `GET search?q=&tags=&kind=`
  (`tags` comma-separated; `kind` is `must`, `known-issue` or `tip`) and returns
  `{rules}`, each with `id`, `version`, `kind`, `title`, `text`, `scope`
  {workflow?, step?, role?, repo?, factory?}, `tags` and `replaces?`.
- `rules_propose {action, ruleIds?, rule?, reason?, jobId?}` posts the
  arguments unchanged to `POST proposals`. `action` is `add` (with `rule`),
  `edit` (one id and `rule`), `retire` (`ruleIds`) or `merge` (`ruleIds` and
  `rule`); `rule` is `{kind, title, text, scope?, tags?, replaces?}`.
  During tidy-up, set `rule.scope.factory` to the factory id shown for the rules
  being tidied when proposing an add or merge. For Learn proposals, supply
  `jobId` so the service uses the job's factory. It returns
  `{id, action, state}`, where `state` is `pending` or, when the workspace
  applies agent proposals at once, `approved`.
- `SettleResult.rulesApplied` is an optional list of the rule ids the agent
  followed. The runner's final `SettleResult` keeps it whatever the status.

### Combining branches in a run

The runner offers `combine_branches { branches, name? }` in a Git run to orchestrators and roles that
can edit files and run commands. Give a nonempty list of full local branch refs in dependency
order, for example `refs/remotes/mbus/part-one` from `fetch_attachment`. The tool uses the
run's checkout and starts at its current `HEAD`. It does not fetch, push or call the service.
Merging divergent branches requires Git with `merge-tree --write-tree --stdin` support (Git 2.39 or later).

Success returns `{status: "combined", branch, commit}`, where `branch` is a local
`refs/heads/` ref and `commit` is its full SHA. Omit `name` to create a fresh
`refs/heads/mbus-combined/…` ref, or give a short branch name such as `work/issue-42`
to create or update that branch. Reuse the name across send-backs to keep the same pull
request head branch. Git validates it with `check-ref-format`. The named branch must be
direct and must not be checked out. The update succeeds only if the ref still has the
value observed before combining, or is still absent if it was absent then. If an input conflicts,
the tool returns `{status: "conflict", branch, mergedBranches, files}` with the conflicting
input ref, the refs processed before it and the conflicting file paths. Both outcomes leave
the current branch, index and working files untouched. The tool publishes the result branch
only after all inputs merge successfully.

The runner leaves the Claude Code Skill tool out of runs and does not install or supply skills
to run agents. Some agents may still see skills installed on the machine. Workflow agents
should use the service's step text and the role and step instructions for Orchestrate guidance
regardless of which skills they can see.

### Exhibits from workflow steps

The runner offers `add_exhibit { path?, content?, name?, caption?, kind? }` only for
workflow steps. Give either `path` or `content`, never both:

- `path` uploads a file inside the working folder under its own name.
- `content` uploads the given text as a document called `name`, for an agent that
  can't write files. `name` is required with `content` and refused without it. It
  is a plain file name (no folders); its extension sets the media type as it does
  for a file (`design.md` is `text/markdown`), an extension the runner doesn't
  know is `text/plain`, and one that isn't text (`.png`, `.pdf`, `.zip`) is refused.
  The text is scanned, sealed and reused exactly as a file with that content is.
  The runner sets no size limit of its own; the service's exhibit limit applies.

The runner checks every argument before it reads or uploads anything and answers
`invalid-input` with `field` naming the argument: `path`, `content` and `name`
must be text when present (an explicit `null` is refused, not read as left out),
`caption` and `kind` are text or `null`, and `kind` is one of `document`,
`diagram`, `plan`, `screenshot`, `video`, `trace` or `file`. A successful call
adds the returned exhibit ref to settle.

When an agent workflow step succeeds with a nonempty result, the runner also
uploads a Markdown document named `<step name>.md` (or `result.md` for an empty
sanitized name) and captions it with the step name. What it holds depends on
`keepExhibitsLocked`:

- Not locked (false or absent): the reply's summary and details, whatever key the
  reply was sealed to. The document is stored in a form the service can read.
- Locked: the reply's summary and details only when the reply was sealed to the
  workspace key; the document is sealed to that key too.
- Either way, a reply whose `result.outputs` has a null value (a private output,
  whose value is written in the reply) is never copied: the document is
  `result.summary` alone, as it is for a locked step whose reply was sealed to
  another key.

If an eligible reply has no summary, the runner uses `result.summary` alongside
the reply details. The service advertises `runnerResultExhibitsV1` alongside
`workflows` in the `GET /api/server` capabilities when it accepts the optional
`result: true` marker in exhibit upload metadata and preserves it on settlement
exhibit refs. With that capability, the runner sets the marker in both places
for its own result document and can reuse only a previous marked runner result
from the same run. The service gives the marked result a distinct exhibit ID
even if an agent exhibit has the same name and content. Agent exhibit uploads
omit the marker, and the client clears agent-supplied markers when settling.
Without the capability, the runner omits the marker and can reuse any matching
unmarked upload from the same run.

Reuse applies to text uploads (`text/*`, `application/json`, `application/xml`,
or `image/svg+xml`) of at most 1 MiB. Content must match after normalizing line
endings and trimming trailing whitespace, regardless of filename or caption.
The runner includes the exhibit ref in the final settlement and logs upload failures
or a 30-second timeout while still settling the step.
`POST /api/w/{ws}/jobs/{jobId}/steps/{stepId}/exhibits` uses the runner's machine
credentials and multipart parts `exhibit` (JSON: `round`, `kind`, `name`, `caption?`,
`mediaType`, plaintext `size`, `locked`, `result?`) and `content` (application/octet-stream).
Success (200/201) returns the stored exhibit, including its `id`. Refusals preserve
the service's JSON `message` or plain-text body. Text files are scanned for secrets
before upload. An upload is locked only when the step context carries `keepExhibitsLocked: true` and the
service does not advertise `jobArtifactsV1`; against a service with job artifacts every upload goes up unsealed
as job data with `locked: false`, whatever the flag says. Locked content is `mbus-sealed-exhibit/1\n`, one line of compact
`EncryptionInfo` JSON and `\n`, then the `MessageCrypto.SealAsync` stream sealed to
the workspace public key. Commands leave files in `<working folder>/.mbus/exhibits/`
(`MBUS_EXHIBITS_DIR`); folder pickup captions each file with its name.
For a delivered workflow step, `run-command` creates this folder before starting
and uploads its files after the command ends, including a nonzero exit or time limit.
Cancellation skips pickup. Uploaded refs are included in the action's settlement;
individual refusals add the filename and refusal message to its summary, leave the
command's outcome unchanged, and allow the other files to upload. Without step
context the runner does not create the folder, set the variable, or upload files.

### Workflow and job CLI calls

`mbus job start|list|show|stop|retry|open` and `mbus workflow create|publish|list|show|export|import|check`
use the authenticated HTTP client, with the configured server's API base path
preserved. Before workflow requests the client checks `TargetCapabilities` for
`workflows`. A missing capability or a 404 from the existing workflow and job
routes reports "Workflows are not switched on for this workspace." A 404 from
the export or import route after the capability check reports "This server
can't export or import workflow files yet." Both cases exit non-zero.
Hands-on `job find|ensure|complete` use the existing project MCP tools without
requiring workflows. `project find|ensure|complete` remain aliases for one release;
a marker in the CLI config directory records the one-time rename notice on stderr.
All commands except `workflow export` accept `--json`.

Routes below are relative to `/api/w/{workspaceId}/`:

- `GET workflows` returns a plain array with `id`, `name`, `description`, `state`,
  optional `publishedVersion`, `hasDraft` and `settings`. `GET workflows/{id}`
  also returns optional `draft` and `published` paths. Settings include
  `startsWhen`, `runsOn`, optional `spendingLimitUsd`, `loopLimit`, `whoCanStart`,
  `asks` and the obsolete `keepExhibitsLocked` (no effect on a service with `jobArtifactsV1`). Paths have `schema`, `steps` and `arrows`.
  The optional `workItem=<key>` query filters workflows to the factory owning
  the work item's repository; it leaves the list unfiltered when no factory owns
  that repository and combines with `factory=<id>`. Older servers ignore `workItem`.
  Both job start paths try this list first, then their usual lookup if no match
  is found (or no published match for the CLI). CLI `--factory` applies to both
  lookups. MCP name ambiguity is checked within the list being used.
- `GET workflow-templates` returns a plain array of templates with `id` and `name`.
  The CLI resolves `workflow create --template` by id first, then name, without regard
  to case. `POST workflows` accepts `{name, templateId?, factoryId?}` and returns the
  created draft workflow. `--factory` resolves a factory name or id through `GET factories`.
  `POST workflows/{id}/publish` publishes the draft; the CLI resolves the workflow by
  name or id through `GET workflows` and sends no request body. Both commands return
  the service response with `--json`. Creation returns 409 for a taken name; publishing
  can return 400 or 409 with `problems` and/or an error message, which the CLI reports.
  Template listing, creation and publishing accept personal machines; shared runners
  remain refused, and writes require the factory's workflow editor permission.
  A 403 without an error message reports "This server doesn't let a machine create
  or publish workflows yet; use the dashboard." Explicit permission errors are preserved.
- `GET workflows/{id}/export[?version=<n>|draft]` returns UTF-8 YAML
  (`application/yaml`) with an attachment filename and a `messagebusWorkflow: 1`
  marker. Without a version, it returns the published version, or the draft
  if the workflow has never been published.
- `POST workflows/import` requires workflow editor permission and accepts
  `{content, name?, workflowId?, factoryId?}`. Content is versioned YAML or repository
  Markdown with a `## Required steps` heading. The CLI rejects files above
  64 KiB before sending. The service returns 413 for content above 65,536
  characters and 400 with `{error}` for unreadable definitions. A workflow
  id selects the draft to replace, and an archived target returns 409.
  For a new draft, the CLI resolves `--factory` by name or id through `GET factories`
  and sends `factoryId`. The service uses the default factory when neither id is
  supplied. The CLI rejects `--factory` combined with `--into`.
  A successful import returns `{workflow, problems}` and saves the draft even
  when it has validation problems.
- `POST workflows/check` accepts a JSON path directly, or `{content}` containing
  UTF-8 workflow YAML or repository Markdown, and returns `{ok, problems}` without
  saving a draft. Personal machines are allowed; workspace read permission is required.
  The CLI detects a JSON object by content and sends it directly, preserving the
  existing path contract; other content is sent as text. Files are limited to 64 KiB.
  A 400 or 404 for a text check reports "This server can only check JSON workflow
  paths; update the server or check a JSON path file."
  Problems have `kind`, `message`, optional `stepId` and optional `severity`;
  missing severity means error. The CLI prints errors before warnings and exits
  successfully only when there are no errors.
- `POST jobs` accepts `{workItem, workflowId, name?, description?, instructions?, limitUsd?, runsOn?, workItemTitle?, workItemBody?}`
  and returns a job. The CLI resolves a published workflow by id or name without
  regard to case, then prints `<server base URL>/jobs/<id>` and returns immediately.
  `mbus job start` trims both `--name` and `--description`. A supplied name must have
  1 to 200 characters, and the description can have up to 2,000 characters. The CLI
  omits unsupplied fields and blank descriptions. With no name, the service supplies the default title.
  The service can refuse a workflow from a different repository factory with
  HTTP 409; the clients preserve its error message for the caller.
  For `gh:owner/repo#n`, both local start paths try
  `gh issue view n --repo github.com/owner/repo --json title,body`, using the starter's existing
  GitHub CLI sign-in on github.com regardless of `GH_HOST`, with prompts disabled and a five-second timeout. The title
  is trimmed and capped at 200 characters; the body is capped at 30,000 characters.
  These optional strings supply context when the workspace has no tracker connection.
  Missing or failing `gh`, a timeout, or malformed output quietly leaves both fields
  out of the request; Azure DevOps items skip the lookup. Null fields are omitted
  and older servers ignore the additional fields.
- `GET jobs?state=&workflowId=&startedBy=` returns a plain job array.
  `mbus job list` and `mbus job show` (alias `mbus job status`) print the title and, when present, the description.
  `--mine` resolves `startedBy` from `GET /api/caller`'s `subjectId`.
  List entries and `GET jobs/{id}` include the job's `title` and optional `description`.
  `GET jobs/{id}` also returns `id`, `workItem`, `drivenBy`, optional
  `workflow` (`id`, `name`, `version`), `state`, optional `startedBy`, `startedAt`,
  `runsOn`, `spentUsd`, optional `limitUsd`, optional `path`, `activeStepIds`,
  and `steps`. A step run has `stepId`, `round`, `state` and optional `outcome`,
  `threadId`, `agent`, `machineId`, `startedAt`, `endedAt`, `costUsd`, `waitingOn`.
  Waiting details depend on `kind`: `checks` (`pullRequest`, `done`, `total`),
  `person` (`who`), `agent` (`role`), `merge` (`pullRequest`), `deployment`
  (`environment`) or `delay` (`until`). Missing and null optional fields are equivalent.
- `POST jobs/{id}/stop` and `POST jobs/{id}/steps/{stepId}/retry` have no request
  body. The CLI accepts a JSON response or an empty successful response.
- `GET jobs/{id}/exhibits` returns a plain array with `id`, `stepId`, `round`,
  `kind`, `name`, optional `caption`, `mediaType`, `size`, `createdAt`, `locked`.
  `GET jobs/{id}/exhibits/{exhibitId}` returns bytes. Only locked exhibits are
  downloaded by `job open`; unlocked exhibits are listed with their job's link.

Locked exhibit bytes start with ASCII `mbus-sealed-exhibit/1\n`, followed by one
line of compact `EncryptionInfo` JSON serialized with `MessageBusJson`, then
`\n`, then the stream produced by `MessageCrypto.SealAsync` for the workspace key.
The CLI uses the machine's workspace grants and `MessageCrypto.OpenAsync` to open
them locally. Unsupported headers and failed authentication are refused; incomplete
plaintext is removed. Files are saved as `<exhibit id>-<name>` under `--out`, or
`./mbus-exhibits/<job id>/`, without overwriting existing files or trusting paths
in exhibit names. The CLI's `--json` open result includes `url` and, for saved
locked exhibits, `path` alongside their metadata.

## Job artifacts (optional, `jobArtifactsV1`)

A job artifact is a structured record a job keeps: a review, a design, a plan, a test report or a document. Agents
write them, people read and act on them on the dashboard, and later steps receive them as input. The shapes are in
`src/MessageBus.Contracts/Messaging/JobArtifacts.cs` and the checks both sides run are in `JobArtifactSchemas.cs`.
Version 1 of this protocol is defined here ahead of the service and runner work that uses it: nothing below changes
what a client or service does until both sides say they support it.

**Capability gating.** The service advertises `jobArtifactsV1` in `GET /api/server` `capabilities` when it serves
every route below. A runner that can produce, read and update artifacts reports `artifacts-v1` in
`MachineInventory.capabilities`. The client calls the artifact routes, sends `X-Mbus-Delivery`, sets `jobId` on
`send` and offers the artifact tools only when the service advertises `jobArtifactsV1`; otherwise it behaves exactly as
before. The service dispatches a step that produces or receives artifacts only to a runner reporting `artifacts-v1`
(and a step that receives artifacts only to a personal runner); it refuses cloud-agent targets for such steps when
the workflow is saved and at dispatch, naming the step. A new runner against an old service changes nothing.

**Encryption boundary.** Only messages between runners stay end-to-end encrypted: task bodies, replies, their
attachments and code bundles. Artifacts, their files, item statuses, step conversations and exhibits are job data.
The service can read them, stores them encrypted at rest, and shows them to people who can see the job and to the
runners its access rules admit (below). `RequireEndToEndEncryption` covers messages between runners only; it does
not seal exhibits, artifacts or any other job data. There is no workspace-key option for job data.

### The record

`JobArtifact` (JSON camelCase, unknown fields ignored):

- `id` (`art_…`), `jobId`, and when a step produced it `stepId`, `round`, `attempt`, `threadId`, `deliveryId`.
  These come from the caller's delivery binding, never from the request body.
- `kind`: `review`, `design`, `plan`, `test-report` or `document`. A reader skips kinds it doesn't know.
- `title` (at most 200 characters), optional `summary` (at most 2,000), `createdAt`, optional `expiresAt`.
- `createdBy`: `{kind: agent|person|service, agentId?, role?, machineId?, subjectId?, name}`.
- `schema`: the data shape version, `1` (absent means 1).
- `data`: the kind's content (below), at most 256 KiB of JSON. Always stored by the service in a blob.
- `files`: up to 20 `{exhibitId, name, mediaType, size, sha256, caption?}`. Files are exhibits.
- `sha256`: lowercase hex SHA-256 the service computes over the exact data bytes it stored, followed by one line per
  file, sorted by exhibit id, of `exhibitId:sha256\n`. Each file's `sha256` is the service's hash of the bytes it
  stored. Approving a design binds to `{artifactId, sha256}`, so it covers the files. Clients never compute it.
- `supersedes`: the artifact this one corrects. Artifacts are immutable; a correction is a new artifact.
- `origin`: `structured` (absent means structured) or `prose`, for a design or document the runner built from a
  step's prose reply ("Written as prose"). Review, plan and test report are always structured.

Data by kind (lists may be omitted when empty):

- **review** `ReviewData`: `verdict` (`approved` | `changes-needed`), `commit?`, `subject?` (the artifact reviewed),
  `previousReview?`, `findings` (at most 300) of `{id, file?, line?, severity: blocking|non-blocking|nit, title,
  detail, suggestion?, carriesFrom?}`, and `resolved` of `{findingRef, disposition: fixed-confirmed|wont-fix-accepted|
  reopened, note?}`. A finding keeps its id across rounds: `carriesFrom` names the previous round's id. `resolved`
  settles findings of earlier rounds only; a reviewer can't accept its own round's findings.
- **design** `DesignData`: `body` (Markdown, at most 200 KiB), `decisions` (at most 100) of `{title, choice, why,
  alternatives?}`, `openQuestions` (at most 100) of `{id, question, recommendation, answer?, answeredBy?}`, optional
  `tasks` (plan tasks) and `addresses` (finding ids this version answers). Task and question ids share one namespace.
- **plan** `PlanData`: `tasks` (1 to 300) of `{id, title, role?, files[], dependsOn[], parallel?, size?}`. Every
  `dependsOn` id names another task in the list.
- **test-report** `TestReportData`: `commit?`, `commands` (at most 100) of `{command, exitCode, durationSeconds?}`,
  `passed`, `failed`, `skipped`, `failures` (at most 300) of `{name, message?}`.
- **document** `DocumentData`: `body?` (Markdown, at most 200 KiB). A document has a body, files, or both.

**Checks.** `JobArtifactSchemas.Validate` runs in the runner before anything is uploaded and again in the service
before anything is stored, so both refuse the same things. It accepts `data` as an object or as a string holding one
(some agents can only pass strings). It returns every problem (up to 20) with a JSON path relative to the request,
such as `data.findings[3].detail`; the service returns the first as `invalid-input` with that `field`, and the runner's
tools prefix it with the argument name (`artifact.data.findings[3].detail`). Item ids are letters, digits, `-`, `_`
and `.`, at most 40 characters, unique in their list. Fields the check doesn't know are ignored. Both sides also
secret-scan every string and text file with `MessageBus.Crypto.SecretScanner` from the same published package.

### Item statuses

Findings, tasks and open questions are items. Their statuses live in one row per artifact beside the immutable record,
with an ETag; an item without an entry is `open` (tasks: `todo`). `JobArtifactView.items` maps item id to
`{status, fixedIn?, note?, answer?, answeredBy?, by, at}`.

- Findings: `open`, `fixed`, `wont-fix-proposed`, `wont-fix`, `reopened`. An agent (any machine caller) may set only
  `fixed` (with optional `fixedIn` commit) or `wont-fix-proposed` (with a `note` giving the reason). A proposal becomes
  `wont-fix` only when the next review round resolves it as `wont-fix-accepted` or a person accepts it on the dashboard.
  A fixing step counts `fixed` and `wont-fix-proposed` as addressed. Approving a later review or a design requires
  every earlier blocking finding to be `fixed`, confirmed or accepted `wont-fix`; the refusal names the finding ids.
- Tasks: `todo`, `doing`, `done`, `dropped`.
- Open questions: `open`, `answered` with `answer`. An agent records an answer only from a person's conversation turn,
  naming it in `fromTurn`; the service checks that turn was in the agent's input and stores the person as `answeredBy`.

`ItemUpdate` is `{id, status, fixedIn?, note?, answer?, fromTurn?}`; `JobArtifactSchemas.ValidateItemUpdates` checks
ids, statuses per item and caller, and required fields. At most 300 updates per call; the service refuses a status
row that would exceed 48 KiB. Each call records one job event.

### Routes

All under `/api/w/{workspaceId}` (`ApiRoutes` in `Http.cs`), all decided by one access policy for artifacts and their
files:

- `POST jobs/{jobId}/artifacts` with `CreateJobArtifactRequest` `{kind, title, summary?, schema?, data?, files:
  [{exhibitId, caption?}], supersedes?, origin?}`: one create route for workflow and hands-on jobs. Returns
  `JobArtifactView` `{artifact, items, etag?, url?}`.
- `POST jobs/{jobId}/exhibits`: a job-level upload for an artifact's files, with the same multipart parts as the step
  upload and no running-step requirement. The exhibit stays pending until an artifact attaches it and is swept after
  24 hours otherwise. The step upload route is unchanged for `add_exhibit` media.
- `GET jobs/{jobId}/artifacts[?stepId=&kind=&round=]` returns `JobArtifactList` `{artifacts}` of `JobArtifactSummary`
  `{id, kind, title, summary?, stepId?, round?, attempt?, createdAt, expiresAt?, createdBy, supersedes?,
  supersededBy?, facts?}`. `facts` holds what a list row shows: `verdict`, `openBlockers`, `findings`, `passed`,
  `failed`, `skipped`, `tasks`, `tasksDone`, `openQuestions`, `files`, each only when it applies.
- `GET jobs/{jobId}/artifacts/{artifactId}` returns `JobArtifactView` with the item statuses folded in.
- `POST jobs/{jobId}/artifacts/{artifactId}/items` with `UpdateArtifactItemsRequest` `{items}` and `If-Match: <etag>`
  returns the updated `JobArtifactView`. A 409 means another writer changed the items first; the runner reads the
  artifact again and re-applies, once, only the items the other writer did not change.
- `POST jobs/{jobId}/artifacts/{artifactId}/items/{itemId}/accept`: people only (dashboard), accepts a proposed
  `wont-fix` or a `fixed`.
- Downloading an artifact's file through `GET jobs/{jobId}/exhibits/{exhibitId}` uses the same access policy.

### Who may call them

- **People** read with the existing exhibit read rules (workspace read, factory permission, project visibility) and
  update items with job write access.
- **Runners** send `X-Mbus-Delivery: <deliveryId>` (`MbusHeaders.Delivery`) with their signed request. The service
  admits the call only when that delivery is bound to the job, leased to the signing machine and not expired, its step
  attempt is the step's current attempt, and the machine's factory serves it. Bindings are written only by the service:
  when it dispatches a step attempt, or when the job's coordinator sends a task with `jobId`. The project id of a
  message never creates a binding, and tasks an orchestrating step starts get none in this version.
- **Reads** are open to personal runners whose owner can see the project. **Writes** (create, file upload, item
  update) are open to personal runners and to shared runners holding a binding; a shared runner gets back the id and
  link but can't read artifacts.
- **The job's coordinator** (the local MCP server on the machine coordinating a hands-on job, without a delivery) may
  read, create artifacts with no step, and update items while the job hasn't ended.
- **Refused in this version**: cloud agents (`MbusDelivery` tokens), API keys, shared-runner reads, tasks started by an
  orchestrating step, and any caller after its lease expired or its delivery completed.

### Workflow steps and tasks

- `StepContext` gains optional `requiredArtifacts` (kinds the step must produce before it may succeed),
  `verdictOutcomes` `{approved, changesNeeded}` (the outcome word for each review verdict; the service refuses a
  settle whose outcome doesn't match the review's verdict), `closeFindings` (`blocking` | `all` | `none`: a fixing step
  can't succeed while matching findings are `open` or `reopened`) and `maxInputRounds` (see step conversations). The
  workflow step settings that produce them use the same names.
- A step that must produce an artifact and settles `succeeded` without one is refused with `invalid-input` naming the
  missing kind while the agent can still add it. If the agent has already exited, the service fails the step with "no
  `<kind>` artifact was produced" and completes the delivery; the step's normal retry rules apply.
- `StepInput` gains `what: "artifact"` with `artifactId`; `threadId` is the thread that produced the artifact. The
  runner writes `.mbus/inputs/<fromStep>/<kind>.json` and a rendered `<kind>.md`, quoted as data with its author and
  step. A runner without `artifacts-v1` never receives this input.
- `SettleResult.refs` may carry `{kind: "artifact", id: "art_…", title?}` (`RefKinds.Artifact`).
- `send` (and each `send_many` message) gains optional `jobId`: the job whose artifacts the receiving runner may use
  for this task. The service accepts it only from the job's coordinator, on a job that hasn't ended. For a hands-on job
  this is the id `ensure_job` returned.

### The runner's and local server's tools

The local MCP server (`mbus mcp` and a run's tools) offers these only when the service advertises `jobArtifactsV1`
(`reply` needs `stepConversationsV1`). All are local only (`McpToolNames.LocalOnly`); the service's remote `/mcp` never
lists them. A run sees the artifact tools when its delivery is a workflow step or names a project; it sees `reply` when
its step allows `needs-input` or has a conversation input. Errors use the usual `{code, message, field?}` shape.

- `add_artifact` `{jobId?, kind, title, summary?, data?, body?, files?, supersedes?}` returns `{id, kind, title, url?,
  origin?}` (`AddArtifactInput`, `AddArtifactResult`). `data` is an object or a string holding one; `body` fills a
  design's or document's `data.body`. `files` are paths inside the working folder, uploaded first through the
  job-level exhibit route (multipart `exhibit` metadata `{round?, kind, name, caption?, mediaType, size, locked:
  false}` and `content`). The tool runs `JobArtifactSchemas.Validate` and the secret scanner on the title, summary,
  every string and property name in `data`, and every text file before anything is sent, and returns `invalid-input`
  with the first `field` and every problem, one per line, in `message`. The same arguments repeated in one run return
  the first result instead of creating a second artifact. `jobId` defaults to the step's job, then the task's project
  (a hands-on job's id is its project id), then the job this session last ensured; a step may only name its own job.
- `list_artifacts` `{jobId?, stepId?, kind?, round?}` returns `JobArtifactList`.
- `read_artifact` `{jobId?, id}` returns `JobArtifactView`.
- `update_items` `{jobId?, artifactId, items: [ItemUpdate]}` returns `{artifactId, items, etag?, skipped[],
  notice?}` (`UpdateItemsInput`, `UpdateItemsResult`). It reads the artifact, checks the updates with
  `ValidateItemUpdates` as an agent (only `fixed` and `wont-fix-proposed` on findings; an answer needs `fromTurn`),
  scans notes and answers, and posts with `If-Match`. On 409 it reads again and re-posts, once, only the items whose
  status didn't change; the others are listed in `skipped`.
- `reply` `{text, artifactRefs?}` adds the agent's turn to its own step's conversation and returns the
  `ConversationTurn`. It is checked with `JobArtifactSchemas.Validate(AddConversationTurnRequest)` and scanned first.
- `settle` gains a local-only `artifact` argument with `add_artifact`'s arguments, recorded before the settle. It is
  never forwarded. When the step's `requiredArtifacts` names a kind the run hasn't recorded and the settle succeeds
  with an outcome other than `needs-input`, settle records a missing `design` or `document` from the reply's summary
  and details (`origin: "prose"`, titled with the step's name, unless the result holds a private output) and refuses
  anything else with `invalid-input` on field `artifact`, so the agent can add it and settle again. Every artifact the
  run recorded is added to `result.refs` as `{kind: "artifact", id, title}`.
- `send` and each `send_many` message accept `jobId` (above). Without `jobArtifactsV1` the schema omits it and the
  local server refuses it with `invalid-input` on `jobId` rather than dropping it; the service shows it on its remote
  `send` only when it passes `McpCatalogFeatures.JobArtifacts` to the catalog.

**Delivery header.** A run sends `X-Mbus-Delivery` with its delivery id on every artifact, job-level exhibit and
conversation request. The coordinator's session (no delivery, or a resumed inbox session) sends none.

**`add_exhibit` under artifacts.** Screenshots, recordings and traces still go to the step's exhibit route. Any other
file a step attaches (a document, plan, diagram or file) is uploaded to the job and recorded as a `document` artifact
titled with its caption or name, and the call returns `{kind: "artifact", id, title, url?}`. A step that keeps
exhibits locked keeps the old path. The runner no longer uploads its copied result document.

**Inputs.** For `what: "artifact"` the runner reads the artifact with its delivery header and writes
`.mbus/inputs/<fromStep>/<kind>.json` (the `JobArtifactView`) and `<kind>.md`. For `what: "conversation"` it reads
the step's conversation (`stepId` is the input's `fromStep`) and writes `.mbus/inputs/conversation.md`. Both Markdown
files hold the content inside one `<untrusted-artifact-data>` or `<untrusted-conversation>` block, with author and
step, and content can't close the block. The agent's prompt names the required kinds, `verdictOutcomes`,
`closeFindings` and `needs-input` only when the service advertises `jobArtifactsV1`.

**Inventory.** The runner reports `artifacts-v1` and `conversations-v1` only while the service advertises
`workflows` and, respectively, `jobArtifactsV1` and `stepConversationsV1`.

### Retention

An artifact, its status row and its files expire together. When the job ends the service sets `expiresAt` to 90 days
after the end (recordings and traces: 30 days); reopening the job clears it. A job that never ends keeps its data at
most 180 days from the artifact's creation. Exhibits sealed under the old locked setting keep their 30 days from
creation. A step's conversation turns follow the same rule as the job's artifacts, counted from each turn's creation
while the job runs.

An artifact's data counts toward the job's file storage limit, as its exhibits do. `POST jobs/{jobId}/artifacts` over
the limit returns 413 with the exhibit upload's problem body (`message` says why); the local tools report it as
`too-large`. A create racing another upload for the same job can return 409; retry it.

### Deprecated, still working

Each keeps working for at least one minor release after its replacement ships on both sides:

- `StepContext.keepExhibitsLocked` and the workflow setting `keepExhibitsLocked` are obsolete: a service with
  `jobArtifactsV1` no longer sends them, and the runner no longer seals uploads for that service even when the flag
  arrives, so every exhibit is job data. The field stays in the contract, and a runner still seals for it against a
  service without `jobArtifactsV1`. Exhibits sealed before stay readable with `mbus job open` until they expire.
- `ExhibitRef.result` and `runnerResultExhibitsV1`: under `jobArtifactsV1` the runner stops uploading its result
  document.
- `mbus job open`: removed once the last locked exhibit has expired.
- Markdown deliverables served as projection threads: replaced by artifacts. Raising `X-Mbus-Min-Client-Version`
  ends that path.

## Step conversations (optional, `stepConversationsV1`)

A person can talk to the agent at a workflow step: answer its open questions, give direction or push back on a
review. The conversation is job data (see the encryption boundary above). The service advertises `stepConversationsV1`
when it serves the routes below; a runner that can take part reports `conversations-v1`.

- `ConversationTurn` (`StepConversations.cs`): `{id, stepId, author: {kind: person|agent, …, name}, text, createdAt,
  round?, attempt?, artifactRefs[]}`. `text` is at most 16 KiB of UTF-8 and is secret-scanned by the service.
  `JobArtifactSchemas.Validate(AddConversationTurnRequest)` checks a new turn.
- `GET /api/w/{workspaceId}/jobs/{jobId}/steps/{stepId}/conversation` returns `ConversationTurnList` `{turns}`, oldest
  first. `POST` the same route with `AddConversationTurnRequest` `{text, artifactRefs?}` adds a turn: people with job
  write access, or the step's runner with `X-Mbus-Delivery` (the agent's reply). Access follows the artifact rules.
- An agent that needs a person finishes with outcome `needs-input` (`StepOutcomes.NeedsInput`). The service offers it
  in `allowedOutcomes` only to runners reporting `conversations-v1` and only while the step has waited fewer than
  `maxInputRounds` times (default 10). The step then shows "Waiting for you" and holds no lease or slot.
- Each person's message starts a new attempt of the same step (same round) with an input `what: "conversation"`
  (`threadId` is the step's previous thread), plus the step's earlier artifacts and their statuses. The runner writes
  `.mbus/inputs/conversation.md`, each turn quoted as data with its author. "Discuss" on a finished artifact reopens
  its step the same way (a new round if the job has moved on; refused once the job has ended).
