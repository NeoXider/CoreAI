# Runtime Backend Switching (`CoreAiBackend`)

Switch the active LLM backend **at runtime** — between an OpenAI-compatible HTTP API, the LLMUnity local model, and
Offline mode — without restarting the scene or rebuilding the DI container. Includes hot model / key / URL changes and a
health probe with latency. **Index of all Docs:** [DOCS_INDEX.md](DOCS_INDEX.md).

- **API:** static facade **`CoreAiBackend`** (namespace `CoreAI`) —
  `Assets/CoreAiUnity/Runtime/Source/Api/CoreAiBackend.cs`.
- **Runtime UI:** the Hub **AI Settings** page (`com.neoxider.coreaihub`, see [§2](#2-hub-ai-settings-editor)) edits the
  same settings through `CoreAiBackend`. The former uGUI `CoreAiBackendPanel` component and prefab were removed in
  6.0.0.
- **Backend modes reference:** [DEVELOPER_GUIDE.md §4](DEVELOPER_GUIDE.md)
  and [../../CoreAI/Docs/LLM_ROUTING.md](../../CoreAI/Docs/LLM_ROUTING.md).

---

## 1. Quick start

### Multiple active APIs and per-agent routing (5.9)

The `CoreAiBackend.Apply*` methods update the legacy fallback client (the route reported with the reserved
profile id `"fallback"`). New code should resolve
`ILlmEndpointRegistry` from the running scope and register named endpoints/profiles. Multiple HTTP APIs and
LLMUnity may stay active simultaneously; assigning a different profile changes only subsequent requests for
that role. In-flight requests retain the endpoint generation they started with.

The Hub Settings page provides endpoint creation, editing and assignment for built-in or custom runtime agent
roles. In Chat, open the endpoint menu and choose **Use for chats** to change the shared route. **Use for
<role>** assigns just the current role. **Automatic** clears the current role's exact assignment so normal routing
can choose the endpoint. **Automatic for chats** clears the shared player assignments. Custom roles keep their
separate assignments when the shared route changes. The menu shows each endpoint's status and the registry saves
the routing changes. An inactive endpoint starts activation when selected.

The registry supports zero, one, or many configured endpoints. With zero endpoints, legacy/default routing (including
Offline) remains usable. With one endpoint, it can be assigned to any number of agents. With
many endpoints, HTTP APIs and separately hosted LLMUnity endpoints can serve different agents concurrently.

### Configuration preservation

`ConfigureHttpApi`, `ConfigureClientOwnedApi`, `ConfigureClientLimited`, and
`ConfigureServerManagedApi` accept nullable temperature, timeout, token-cap, and temperature-override
options. Omit an option (or pass `null`) to keep its current value. Explicit positive `maxTokens`
enables the output cap; zero disables it. Backend switches retain the temperature override flag.

Hub endpoint edits expose reasoning effort/dialect, nullable temperature, output-token cap, and its
override flag. Editing clones the existing descriptor and merges exposed values, preserving hidden
fields such as tool channel, legacy thinking controls, and provider body parameters. HTTP endpoints require an explicit
model; the LLMUnity HTTP adapter also requires its loaded model name rather than substituting `local`.
Runtime HTTP endpoints use the same transport timeout as the legacy path: the HTTP timeout (zero by
default, which means no ceiling), limited by the rounded-up positive orchestration ceiling. A non-positive orchestration
ceiling leaves the HTTP timeout in force. Orchestration concurrency honours `MaxConcurrentOrchestrations`
(including 1 or 2); legacy LLMUnity hosts use `LlmUnityMaxConcurrentChats` for native parallel prompts.
Named LLMUnity endpoints continue to use their descriptor's `ParallelSlots`.

Primary `ReasoningEffort` / `ReasoningDialect` and fallback `SecondaryReasoningEffort` /
`SecondaryReasoningDialect` are independent asset settings. Their defaults (`Default` / `Auto`) keep
legacy reasoning bytes unchanged. Each legacy HTTP adapter copies its own reasoning mode, thinking
budget, and provider body JSON; the fallback never inherits the primary provider's body or dialect.
Presets and runtime switches preserve reasoning settings and keep current temperature/token limits
when their nullable arguments are omitted. `ApplyServerManagedApi` also preserves the temperature
override flag. Named endpoints use their own descriptor reasoning and provider body values, including
LLMUnity endpoints, whose Auto dialect resolves to `QwenTemplate`.

Call settings override agent settings, then the selected profile/endpoint, then global defaults.
An endpoint temperature of null inherits; a value (including zero) overrides. A positive endpoint
`MaxTokens` enables a cap. `OverrideMaxTokens = true` with zero explicitly removes inherited caps.
The [portable request-settings reference](../../CoreAI/Docs/LLM_ROUTING.md#request-sampling-and-reasoning)
lists sampling controls, dialect mapping, and typed-value precedence over provider body JSON.

### Routing metadata and endpoint health (5.9)

- **`ILlmClientRegistry.ResolveRouteForRole(roleId, explicitProfileId)`** returns one atomic
  `LlmRoleRouteSnapshot` — client, effective profile id, context window, profile `MaxOutputTokens`, execution mode
  (`Mode`),
  `IsRouted` and endpoint `Generation` —
  observed under a single lock acquisition, so a concurrent endpoint switch can never pair one endpoint's
  client with another endpoint's metadata. `IsRouted == false` means the reserved `"fallback"` diagnostic:
  the legacy backend serves the request and the context window is a settings default, not endpoint knowledge.
- **Tool strategy and context budgeting follow the route.** The orchestrator asks
  `SupportsNativeToolCallingForRole(roleId, profileId)` and `ResolveContextWindowTokensForRole(roleId,
  profileId)` on the routed client, so an agent re-routed mid-conversation adopts the new endpoint's
  native/text tool contract and its context window (min-ed with the role's configured budget).
- **Endpoint health is not sticky.** When a routed request fails with an endpoint-level code —
  `AuthExpired`, `PaymentRequired` or `BackendUnavailable` — the routing client calls
  `ILlmClientRegistry.ReportRouteFailure(profileId, generation, errorCode, error)` and the endpoint snapshot
  reports a `Degraded: …` error while staying Ready (routable — a transient outage needs no manual
  re-activation); `Changed` fires for UI refresh, and the next successful request clears the note. Health
  judges the code the **endpoint** reported, not the code the caller sees: a permanent refusal (`AuthExpired`,
  `PaymentRequired`) is reported even when a caller cancel raced it (the refusal is found through the
  `InnerException` chain of the cancellation, `LlmCancellation.FindClientException`), while a transport,
  timeout or provider fault that happened after the caller cancelled is never reported. Reports are
  **generation-stamped**: the client echoes the
  `LlmRoleRouteSnapshot.Generation` the request started on, so a late failure from a replaced endpoint cannot
  degrade its successor (mismatched or `0` generations are dropped). Both streaming and non-streaming
  completion paths publish the report.
- **Descriptor behavior fields.** `LlmEndpointDescriptor` carries per-endpoint request shaping for HTTP
  and LLMUnity endpoints — `Temperature`, `MaxTokens`, `OverrideMaxTokens`, `ReasoningEffort`,
  `ReasoningDialect`, `ReasoningMode`, `ThinkingBudgetTokens`, `ExtraBodyJson` — validated by
  `Validate()`, persisted, and part of the client fingerprint (editing them re-activates the client).
- **Endpoint id helpers.** `LlmEndpointDescriptor.DeriveEndpointSlug(displayName)` and
  `EnsureUniqueEndpointId(slug, existingIds)` are the portable id-derivation used by the Hub editor.

### Switching keeps the conversation

Endpoint/profile selection is independent of role-keyed agent state. Switching a role to another endpoint
or provider changes only where its subsequent LLM requests run; it does not recreate the agent or clear its
conversation history, long-term memory, registered tools, or policy configuration. The agent continues the
same conversation through the new backend, while an in-flight request finishes on the endpoint generation
where it started.

`Active = true` allows new routing. `KeepWarm = true` keeps an inactive endpoint initialized for a later
switch without routing new work to it. Active and keep-warm endpoints repeat readiness on restart. A saved
`*` HTTP selection overrides startup-asset Offline, but not explicit session Offline. Native local hosts
remain suppressed under Offline; persisted descriptors stay available for display and explicit activation. HTTP
readiness prefers `GET {BaseUrl}/models` (normally `/v1/models`); a `404`/`405` falls back to a minimal
`POST {BaseUrl}/chat/completions`, where a handler-level response proves readiness. Authentication,
missing-route, server, and network failures remain failures. LLMUnity has no models route, so
CoreAI waits for native startup and then probes `POST /v1/chat/completions`; an HTTP response proves the
socket/route is accepting connections, while `401`/`403` remain failures when authentication is configured.
Redirects are terminal readiness failures and are not followed with endpoint credentials.
The native phase uses cancellable `LLM.WaitUntilReady()` and does not send a warmup prompt. An exact named
inactive `LLMAgent` is configured before CoreAI activates it. CoreAI records an ownership lease only for a
host it activated itself; deactivation/removal/disposal drains tracked calls, waits for any native startup to
finish, calls `LLM.Destroy()` to unload llama.cpp, and restores that host to inactive. Already-active scene
hosts remain externally owned and are never destroyed by endpoint lifecycle operations.
Endpoint descriptors, profiles, and role assignments persist to
`Application.persistentDataPath/CoreAI/llm-endpoints.json` and WebGL writes call the persistence sync bridge.

Readiness has an explicit host boundary. CoreAI defines `ILlmEndpointReadinessProbe` and provides the
`HttpClientOpenAiReadinessProbe` implementation for ordinary .NET applications. CoreAiUnity registers
`UnityWebRequestOpenAiReadinessProbe` and uses that same instance for runtime endpoint activation and normal
LLMUnity autostart. Only the HTTP probe is portable: finding/configuring `LLMAgent`, waiting for native
`LLM.WaitUntilReady()`, ownership leases, and unloading llama.cpp remain in CoreAiUnity.

### Switch to another OpenAI-compatible server mid-game

```csharp
using CoreAI;

// LM Studio / llama.cpp server / OpenRouter / OpenAI — anything OpenAI-compatible.
bool live = CoreAiBackend.ApplyHttpApi(
    baseUrl: "https://openrouter.ai/api/v1",
    apiKey: userProvidedKey,
    model: "openai/gpt-4o-mini");
// Optional overrides: temperature, timeoutSeconds, maxTokens (null keeps configured values).
// live == true  → the running client was hot-swapped; the very next request uses it.
// live == false → only settings changed (no live scope yet); bootstrap picks them up.
```

For a backend-managed proxy (no provider key in the client):

```csharp
CoreAiBackend.ApplyServerManagedApi("https://api.mygame.com/llm", "gpt-4o-mini", backendAuthToken: jwt);
```

### Switch to the LLMUnity local model

```csharp
// Keep the currently configured GGUF path and agent:
CoreAiBackend.ApplyLlmUnity();

// Or point at a specific model file / agent / GPU layer count:
CoreAiBackend.ApplyLlmUnity(
    ggufModelPath: "Models/qwen3.5-4b-q4_k_m.gguf",
    agentName: null,          // null keeps the configured LLMAgent name
    numGpuLayers: 32);
```

### Offline mode (stub)

```csharp
// Plain deterministic stub:
CoreAiBackend.ApplyOffline();

// Fixed custom response for conversational roles:
CoreAiBackend.ApplyOffline(useCustomResponse: true,
    customResponse: "The oracle is silent today.");
```

### Auto mode

```csharp
// LLMUnity/HTTP priority resolved from CoreAISettingsAsset:
CoreAiBackend.ApplyAuto();
```

### Hot model / key / URL change

Mutate the current backend configuration without changing mode; the next request uses the new value:

```csharp
CoreAiBackend.SetModel("your-model-id");
CoreAiBackend.SetApiKey(newKey);
CoreAiBackend.SetApiBaseUrl("http://localhost:1234/v1");
```

For `ILlmEndpointRegistry.AddOrUpdateEndpointAsync`, credential updates are intentionally tri-state:
`sessionApiKey: null` preserves the current session key, `sessionApiKey: ""` explicitly clears it, and a
non-empty value replaces it. Keys never enter the JSON snapshot. The Hub remembers per-endpoint keys by
default through the separate device PlayerPrefs store: `CoreAiDeviceKeys.Set(id, key, remember)` and
`Forget(id)`. Replace `CoreAiDeviceKeys.Store` with an `ICoreAiDeviceKeyStore` for host-specific storage.
Turning Remember off removes the disk copy but keeps the session key; Forget removes both. Keys never enter
world exports or project assets. `LlmEndpointDescriptor.SecretReference` remains an alternative: the default
`ILlmEndpointSecretProvider` interprets it as an environment-variable name and can also be replaced.

### Health check with latency

`VerifyAsync` sends a tiny completion through the active backend (`SmartChat` role) and never throws — safe to call from
UI:

```csharp
CoreAiBackendHealth health = await CoreAiBackend.VerifyAsync(timeoutSeconds: 15);
if (health.Ok)
{
    Debug.Log($"Backend OK: {health.Mode} ({health.Model}) in {health.LatencyMs:F0} ms");
}
else
{
    Debug.LogWarning($"Backend check failed: {health.Error}");
}
```

### Test a server, use it, remember it (the player's path)

In AI Settings, **Fetch models** fills an empty Model field when the server advertises exactly one model. When
several models are available, the picker highlights the draft's model if the server listed it. An ID typed by
hand stays in the field until you change it or pick another model. The Thinking track and its editable text field
share the same selection. The text accepts effort names
without regard to case. On OpenAI's own API, tool turns of reasoning models with an effort other than Off use the
Responses API, so tools and thinking work together; GPT-6 Astra and GPT-6.1 Sol or Terra map Off to Low. An
endpoint whose API surface is set to Chat Completions keeps text chat for those models (see
[Chat Completions and the Responses API](../../CoreAI/Docs/LLM_ROUTING.md#openai-chat-completions-and-the-responses-api)).

`VerifyAsync` probes the active backend. `ConnectHttpApiAsync` tests a typed server, uses it and remembers it.
It backs **Test connection** only in the legacy plain HTTP UI without a registry; the registry endpoint UI
uses a read-only probe. Choose **Edit** in **Endpoints** to open the endpoint and its **Advanced** fields in
**Current**. **Save** writes the draft under the existing endpoint ID and preserves the configured chat routes by
default. Enable **Use for chat on Save** to assign the saved endpoint as the default and for both standard chat roles.

```csharp
CoreAiConnectResult result = await CoreAiBackend.ConnectHttpApiAsync(
    "http://127.0.0.1:1234/v1", apiKey: "", model: "qwen3-4b");
```

`result.Check.Message` explains success or failure; `result.Applied` reports session selection and
`result.Remembered` reports device persistence of the address and model, separately from device-key storage.

- `CheckConnectionAsync(baseUrl, apiKey, model)` runs the check alone and changes nothing. It lists the models
  (`GET {base}/models`), then sends one short completion (`POST {base}/chat/completions`), and turns every failure
  into one sentence: no address or not a web address; nothing answered (no server, wrong port, refused); a host
  that cannot be found; in a browser, a server that sends no CORS headers (it names LM Studio's Enable CORS and the
  repository's `tools/G11Proxy`) or an https page calling an http address on another host (mixed content: a page
  from `http://localhost` may call http servers, an https page may not); a missing or refused key (401/403); a
  model the server does not have, with the models it offers; a timeout; an address that is not an OpenAI-compatible
  API (with the `/v1` hint). With no model typed it uses the server's only model. A model missing from the list
  still connects when the server answers for it (llama.cpp lists only its loaded file).
- The engine-free logic is `LlmConnectionCheck` (core, `CoreAI.Ai`); the HTTP is a port, `ILlmConnectionHttp`.
  `CoreAiBackend.ConnectionHttp` defaults to `UnityWebRequest`, so the check and `ListModelsAsync` (Fetch models)
  work in a WebGL player too.
- **Remembered server.** On success `ConnectHttpApiAsync` saves `LlmRememberedBackend` (mode, base URL, model and
  whether a key was used, never the key) through `CoreAiBackend.RememberedBackendStore`, by default
  `FileLlmRememberedBackendStore`: `persistentDataPath/CoreAI/remembered-backend.json`, which a WebGL player keeps
  in IndexedDB through the engine's automatic persistence (`CoreAiWebGlPersistence`; when the page has it off the
  result says the server is used until the page closes). `RestoreRememberedBackend()` applies it as a session
  override at the next start; the play world's Hub module calls it before the scopes build. Restore retains
  endpoint/model/thinking/routing even without a key and tries the actual server: only a 401/403 becomes a readable
  request to enter a key in F2. `ForgetRememberedBackend()` clears the legacy remembered server.
- **Where the key lives.** Direct runtime switches keep keys in the session unless explicitly remembered through
  `CoreAiDeviceKeys`. The Hub's Remember switch defaults on and stores keys separately per endpoint, never in the
  asset or remembered-backend file. Its actual key field stays masked and retains its value across tabs and edits.

### Reading state and subscribing to changes

```csharp
CoreAiBackendStatus status = CoreAiBackend.Status;
Debug.Log($"{status.Mode} | {status.BaseUrl} | {status.Model} | live={status.IsLive}");

CoreAiBackend.OnBackendChanged += s => Debug.Log($"Backend switched to: {s}");
```

`OnBackendChanged` fires after every successful `Apply*` / `Set*` call — including settings-only changes when no live
scope exists (the settings **did** change). Handler exceptions are caught and logged, never propagated to the caller.

For your own in-game settings UI (uGUI, UI Toolkit, anything), call the same `CoreAiBackend.Apply*` /
`Set*` / `VerifyAsync` members from your buttons and subscribe to `OnBackendChanged` to stay in sync with
switches made elsewhere. Keep key fields masked and exclude credentials from logs and exported settings.

---

## 2. Hub AI Settings editor

The runtime **AI Settings** page ([Hub README](../../CoreAIHub/README.md)) has two inner tabs: **Model** and
**Statistics**. Everything about endpoints is on **Model** (its element and `SelectTab` key stay `Current`;
`SelectTab("Endpoints")` opens Model with the endpoint list unfolded).

On first run, any reachable local model server appears under **Model** as **Found a model server at … - Use it**.
A no-backend reply offers the same action in chat. Discovery reads the model list with a two-second timeout per
address and uses its first model. Hosts can set `CoreAiBackend.LocalModelAddresses` to their own loopback addresses
or an empty list, and toggle `CoreAiBackend.LocalModelDiscoveryEnabled` at runtime. Concurrent requests share one scan
and a runtime change cancels stale work and clears Hub suggestions.

A blank new draft can take its Base URL from discovery or the configured live HTTP backend. You can edit it
before saving. If there is no address to suggest, the field shows an example prefixed with `e.g.`. Enter a name
to keep it when saving, or leave Name blank to derive it from the address and chosen model.

### Model (one path to a working chat)

The Hub chat's endpoint button opens the shared and current-role choices and shows each endpoint's readiness.
The selected action takes effect immediately and is saved. An inactive endpoint starts checking when picked.
Escape, an outside click, or moving focus away closes the menu. It also links to **AI Settings > Model**.

Both player chats offer **Agent** by default. A host can call `AgentMemoryPolicy.ApplyRoleDefinition` to register
a custom role, then `SetPlayerChatRoleOffered(roleId, true)` to offer it in both chats. Pass `false` to withdraw it.
The Hub role picker appears only when there is a choice. In-world chat reads the same list through `/agent`.
The registry stores the player's explicit choice as `PlayerChatRole` in `llm-endpoints.json` alongside the routes.
On reload, a role that is no longer offered falls back to the host's configured role with a notice.

When the endpoint a chat is routed to cannot answer, both chats identify the endpoint and the cause. A saved HTTP
endpoint can show **Model unverified** until it answers a chat request. Save usually checks the model-list route.
For a surface that calls for direct validation, such as native Messages, Save sends one short completion on that
surface and can report a verified model. **Test connection** sends a short request built from the draft's model,
API surface and request options. Save keeps the successful test's time and source when it matches the saved
draft. An explicit connect failure identifies the address that did not answer. A browser
fetch with no readable response can also indicate a browser-blocked reply.

After reload, a saved HTTP endpoint rebuilds its client without issuing a readiness or tool probe. The first
message uses the saved route and credential. Agent prefers a healthy default over an endpoint that is still
starting. Auto tries an alternate route once after explicit server advice and remembers it after a usable reply.
Two consecutive terminal route failures release a learned choice. The confirmed route and tool-channel evidence
are scoped to the saved configuration. Older, unconfirmed route hints are ignored.

**Save** keeps all routes when editing an endpoint already used by the Agent, the default, or SmartChat.
**Save and use** deliberately selects a previously unused endpoint for the Agent. Each chat shows its effective
endpoint and role. A missing saved profile displays the default by name when available, or a readable status.
Leaving the key field blank keeps the committed key on the same origin, including changes to the URL path.
Changing the host, port or scheme clears the draft key and shows why beside the field. Use **Forget key** to remove
the committed key.

#### What carries over when you reload

| State after **Save and use** | Written when and where | Restored at startup |
| --- | --- | --- |
| `EndpointId`, `DisplayName`, `BaseUrl`, `Model`, `Kind` | `llm-endpoints.json` on named Save. Automatic, New and provider-template entry all use this path. A template supplies initial values. The template picker itself is a form shortcut. | The registry loads the same ID and descriptor before starting activation. The Mode field follows `Kind`. |
| `Active`, `KeepWarm`, `InputPricePerMillion`, `OutputPricePerMillion` | Same descriptor on Save or a runtime descriptor update. Selecting an inactive entry enables it. | Registry loads these before scheduling activation and registering prices. Readiness, the client instance and its generation are rebuilt. |
| `ContextWindowTokens`, `MaxTokens`, `OverrideMaxTokens`, `Temperature`, `RequestTimeoutSeconds`, `ResponseWaitTimeoutSeconds` | Same descriptor on Save or a runtime update. Values left to host defaults inherit those settings. | Registry loads them before creating the client and route metadata. |
| `LocalModelPath`, `UnityAgentName`, `Port`, `GpuLayers`, `Remote`, `FlashAttention`, `ParallelSlots` | Same descriptor on Save or a runtime update. | Loaded with the descriptor. These fields configure LLMUnity when that kind is selected. |
| `ReasoningEffort`, `ReasoningDialect`, `ReasoningMode`, `ThinkingBudgetTokens`, `ExtraBodyJson`, `ToolChannel`, `ApiSurface`, `DeclaredApiSurface`, `AnthropicPromptCache`, `DecisionProtocol`, `SecretReference` | Same descriptor on Save or a runtime update. `SecretReference` is a host lookup name. | Available before activation. A remote HTTP endpoint with an unresolved host secret reference waits if its device key is also missing. Local HTTP endpoints can start keyless. |
| Learned API surface, reasoning/unsupported-field repairs, and decisive HTTP tool-channel probe results by surface | `RequestCompatibility` in the same descriptor, saved when learned. This state used to live in the process. A different address, model or credential starts fresh. | Available to the first probe and request. Inconclusive tool-channel probes can be rerun. |
| Key and **Remember** | Device-local `PlayerPrefs`, indexed by storage root, endpoint ID, origin and `CredentialRevision`. The descriptor stores the revision and `PlayerKeyExpected`. New saves commit the key and selection before the first probe. Edits to ready endpoints keep serving the previous generation while the replacement starts. | A different origin clears the editor key. Named credentials saved before origin binding need to be entered once. Changing Remember updates the committed key. Host secret references are read-only in the editor and their values stay with the host. |
| Profile IDs, names, endpoint targets and fallback profile IDs. Agent route, `*` default, and other role assignments | `Profiles` and `RoleProfiles` in `llm-endpoints.json`. **Save and use** or changing the Endpoint dropdown writes `Agent`, `*` and the compatibility route `SmartChat`. Default is the `*` assignment. | The registry restores routes before resolving the Agent or showing the dropdown. The Agent can use this HTTP route even when the authored host fallback starts Offline. An explicit runtime Offline switch is session-scoped. |
| `CoreAiBackend.Status` host fallback mode, URL, model and live client | The host's authored settings are the startup default. The legacy plain-HTTP **Test connection** that connects, or a legacy HTTP Thinking change, writes `remembered-backend.json`. The file includes mode, URL, model, thinking, whether a key was used, temperature/override, token cap and timeout. Those last options formerly came from fresh host defaults. The key has a separate, origin-scoped `$coreai/plain-http` device entry. The named editor's **Test connection** is read-only. | `RestoreRememberedBackend()` reads the legacy file and key in host composition. `Status` describes this fallback, so it can read Offline while the Agent and both chats use the named HTTP endpoint. |

On WebGL, Unity mounts `persistentDataPath` through IDBFS backed by IndexedDB. The CoreAI WebGL template sets
`config.autoSyncPersistentDataPath = true`. Unity queues file synchronization when the registry, remembered backend
or chat-history store completes its write. `CoreAiWebGlPersistence.Sync()` checks that automatic synchronization is
armed and returns immediately. Its result does not confirm an IndexedDB commit. `PlayerPrefs.Save()` requests a
separate browser IndexedDB write for the key and Remember flag. Use the same browser profile, origin and build URL
directory when checking a reload. The console line beginning `Restored Agent endpoint:` includes route IDs, model,
host and route modes, active/readiness state, `keyPresent`, `remember`, the declared and learned API, and
`storageArmed`. It omits the credential and URL query.

A custom registry implements `ILlmPlayerEndpointRegistry` to support player saves and dropdown selection. Its
new-entry save commits the descriptor, origin-bound device key and requested role routes before the probe. The UI
uses the published generation for chat status, and `GetPendingEndpoint` can show the replacement to host tools.

HTTP chat errors show the endpoint, key presence when known, the provider's message with secrets masked, and the next
action. A 401 or 403 directs you to paste the key and press **Save**. A turn that fails before reporting usage leaves
the previous usage visible. When there is no earlier measured turn, the Last row is hidden.

The Agent saves its chat history by default. The Hub restores the messages. The in-world chat reports **Earlier
conversation restored: N messages** or **New session: no previous conversation was restored**. Hosts can change history
persistence at runtime with `AgentMemoryPolicy.SetChatSessionPersisted`.

Scripted player chat can read `AIService:GetAssistant().SessionText` once when opening its feed. The default
in-world chat uses `assistant:FindLocalModels()` after a no-backend reply and invokes the selected suggestion's
`Use` action through the same save operation as the Model tab.

- The first line says what the Agent uses right now. The Agent uses its usable route, including any fallback in that
  profile. A usable default `*` route takes over when the Agent's route is unavailable. With neither available,
  the chat identifies the failed selection or prompts for setup. For example **Agent uses: gpt · api.openai.com · gpt-6.2-sol · Ready**, or **Agent uses: the host
  default (Offline)**. The chat panel's API button names the same endpoint (**API · gpt**, **API · host default**),
  never a bare "Auto".
- The next line says whether the form below is what the chats use: **The form below is a new endpoint. The chats keep
  using ... until you press Save and use.**, or **The chats use ..., not the endpoint below.** A filled, tested form
  that the chats do not use is never silent.
- The primary button is named for what it does: **Save and use** (saves and switches both chats to the endpoint:
  routes `*`, `SmartChat` and `Agent`), **Save** (unsaved edits to the endpoint in use), **Saved**, or **Missing: the
  base URL, a model** instead of saving an endpoint that could never answer. **Use for chat on Save** (on for every
  endpoint the form shows, in Advanced) is the explicit way to save without switching. **Delete** removes the edited
  endpoint after a second press. A file write failure reports a session-only removal and keeps the saved credential so the restored entry can still work.
- The name is optional: an endpoint saved without one is named from its host and model
  (`LlmEndpointDescriptor.DeriveDisplayName`: **api.openai.com - gpt-6.2-sol**, numbered when taken), and that name
  is shown in the dropdown, the top line, the chat button and errors (`DescribeForPlayer`: name and base URL, never
  the key).
- Inline warnings sit beside the fields: **No model chosen: press Fetch models...** under Model, and, after the last
  test of this address was refused for the key, **No key: this server refused the test without one...** under API
  key. No host name decides that a key is needed; only a refusal from that server does.
- **All endpoints and per-role routing** (folded at the bottom) keeps the endpoint list with states, the per-role
  routing and **New endpoint...**; the **Provider template** dropdown sits under the endpoint dropdown at the top.
- The endpoint dropdown labels saved entries **name — model — host**, plus **New endpoint...**. Selecting a
  saved entry activates it if inactive and immediately routes `*`, `SmartChat` and `Agent` to it. If the form has
  unsaved edits, the dropdown keeps the existing selection until you press **Discard unsaved edits and switch**.
- The form contains **Mode** (HTTP / LLMUnity / Offline with a registry), **Name**, **Base URL**, a masked key
  with **Remember** (default on) / **Forget**, free-text **Model** plus a fetched picker, **Thinking**
  (Off / Low / Medium / High / Extra high / Max), and **Vision**, a host-session global gate rather than endpoint data.
- **Thinking** is one marked track: Off, Low, Medium, High, Extra high and Max are written under their ticks
  and the selected name is highlighted. Click a tick or a name, drag the thumb, or focus the track and use
  the arrow keys, Home, or End. Unconfigured endpoints start at Medium. Off disables thinking where supported.
  The Advanced section keeps the same effort in the draft but no second track is shown.
- The action row is **Test connection / Save / Save and use** with a draft line beside it. The endpoint test probes
  the typed address, key and model. Both Test connection buttons (here and in the plain HTTP form) show the verdict in
  a badge right beside them (`coreai-settings-test-badge`): **Testing...** while it runs, **OK · Answered in 0.6 s by
  <model>** when the model itself answered the one short completion, or **× No reply:** and the reason
  (**401 wrong key**, **cannot reach the server**, **model not found**, **500 server error**) or **× Timed out after
  45 s**; the detailed sentence stays in the line under the group. The badge clears as soon as the address, key or
  model changes, and a result that arrives after such an edit is dropped. The check is the general
  `CoreAiBackend.CheckConnectionAsync` / `LlmConnectionCheck.RunAsync`: its result carries three facts,
  `ServerReachable`, `KeyAccepted` and `ModelAnswered`, with `LatencyMs` and `Problem`, and
  `LlmConnectionCheck.ShortVerdict` is the badge's text; `HubSettingsPage.ConnectionTestTimeoutSeconds` (45) is the
  time the model gets, read on every test. Save creates or updates the endpoint; the first Save of a new endpoint also
  switches it on and routes chat to it (**Use for chat on Save**, on for new drafts). **Save and use** appears for a
  saved endpoint that does not serve the chat yet (inactive, or `*` / `SmartChat` routed elsewhere): one press saves
  it, switches it on and routes `*`, `SmartChat` and `Agent` to it. **Duplicate draft...** opens an editable
  copy that can be saved separately.
- The draft line never calls an unsaved endpoint saved: **New draft, not saved.**, **Unsaved changes.**,
  **Saved.**, or, from the first edit, **Missing: a name, the base URL, a model.** for an incomplete draft (styled
  `coreai-hub-draft-state--new|changed|saved|incomplete|busy`). A provider that needs a key adds
  **Needs an API key before it can answer.** without blocking Save; a loopback or LAN server never asks for one, so a
  keyless local endpoint is complete without a key and starts after a reload without asking.
- **Fetch models** (`CoreAiBackend.ListModelsAsync`) uses Anthropic `GET /v1/models` with `x-api-key` and
  `anthropic-version`, or compatible `GET {baseUrl}/models` with Bearer auth. Endpoint/URL changes clear the
  list; there is no fallback catalog, and a late result is shown only when the address is still the one it came
  from. The picker is newest first: `LlmModelListArranger` reads each id as family, tier, version and an optional
  snapshot and lists chat models by family order, then version (newest first), then the tier table, then name, so
  OpenAI-style ids read `gpt-6.2-astra`, `gpt-6.2-sol`, `gpt-6.1-terra`, `gpt-6-luna` and Anthropic-style ids
  `claude-opus-5-5`, `claude-sonnet-5-5`, `claude-haiku-5-5`, `claude-fable-5-2`. Router ids (`openai/gpt-6-luna`)
  are grouped by vendor with the same rule inside. An older version of the same family and tier (`gpt-6.1-sol` while
  `gpt-6.2-sol` is listed) and a dated snapshot of a listed alias are hidden until **Show older models (N)** is on;
  the endpoint's selected model is always shown, and a model typed by hand keeps working. Ids it cannot read (a
  GGUF file name, `deepseek-chat`) follow alphabetically and are never hidden; a list of only such ids (a local
  server) keeps the server's order. Image, audio, realtime, embedding and moderation models come last,
  alphabetically, and are never hidden. Families, tiers (`astra`, `fable`, `opus`, `sol`, `sonnet`, `terra`,
  `luna`, `haiku`, ...) and special-purpose prefixes are data, `LlmModelRanking(familyOrder, specializedPrefixes,
  tierOrder)`; the shared `LlmModelLists.Arranger` (an `ILlmModelListArranger`, replaceable) has `Ranking` and
  `HideSuperseded` settable at runtime, and `HubSettingsPage.ModelArranger` or `ModelRanking` overrides it for one
  page; every change applies from the next fetch. A list longer than 12 models gets a **Filter models** field (every
  typed word must match) and the picker shows at most 200 matches with an "N of M" prompt.
- Without a registry, the legacy plain HTTP form remains: one **Apply** remembers it; successful **Test connection**
  uses and remembers it. Device-key storage is separate as described above.

### Endpoint list and provider templates (on Model)

Choose a **Provider template**: OpenAI, Anthropic, OpenRouter, DeepSeek, Groq, Kimi, Gemini, LM Studio (local),
llama.cpp server (local), Ollama (local) or Custom OpenAI-compatible. The template opens an unsaved draft in
**Current** with its name, base URL, reasoning dialect, a suggested model where one is known, and a hint (where to
get a key, what to start first). Cloud templates need a key; the local ones and Custom do not ask for one. Enter
the key if needed, use **Fetch models**, and press **Save** when the draft is ready. Nothing is saved before that.

Templates are data, not code: `LlmProviderTemplateCatalog` (core package) holds `LlmProviderTemplate` entries
(id, display name, base URL, kind, dialect, key need, optional default model, hint, optional default effort; never
a price or a key). `HubSettingsPage.DefaultProviderTemplates` is the catalog pages use, `page.ProviderTemplates`
replaces it for one page, and `AddOrReplace`, `Remove`, `ReplaceAll` and `ResetToBuiltIn` change it at runtime;
open pages refresh their picker on `Changed`. `RequiresApiKey(baseUrl)` answers false for loopback and private
addresses and for unknown servers.

Each row offers **Edit** (opens Current with Advanced open), **Make active** (saves and selects), **Duplicate**
(opens a copy draft), and **Remove** (one confirmation); the edited row is outlined and inactive rows are dimmed.
An unsaved new draft is listed on top as **Draft, not saved: name** with **Continue editing**. **Agent routing**
lives here; an agent assigned there keeps its endpoint when an endpoint is saved.

**Advanced** (in Current) holds endpoint ID, context window, temperature and output-cap overrides, reasoning
dialect, secret reference, Keep warm, and the LLMUnity fields (port, GPU layers, flash attention, agent name and
**Local inference slots**, which only local endpoints use). A context window of 0 sets no CoreAI budget: the
provider's own limit applies and the chat shows the used context without a percentage. Right after the reasoning
dialect come the option rows **API surface** (Auto / ChatCompletions / Responses, HTTP only; Auto uses Responses on
OpenAI's API for reasoning models with tools), **Tool calls** (Auto / Native / Text), **Total request timeout (s)** and **Response wait (s)** (empty
inherits the host default, 0 removes the limit), **Thinking budget (tokens)** and **Extra request JSON** (HTTP only,
one JSON object). An invalid row blocks Save with its own sentence. Every other descriptor field is listed read only
under **Kept by Save, not editable here** (for example a legacy `Reasoning mode` or `Decision protocol`), so Save
visibly keeps it. A row is `HubEndpointOptionRow` data: `HubEndpointOptionRow.ForEnum<T>`, `ForOptionalInt`,
`ForInt` and `ForText` bind one descriptor property, and `HubSettingsPage.AddEndpointOption(row)` /
`RemoveEndpointOption(id)` add or remove a row at runtime; a field that gets a row leaves the read-only list.
Editing an existing endpoint from Current or from **Edit** keeps its ID, its remembered key and its role routes.

### Statistics

Usage is provider-reported input/output/reasoning/cache tokens, shown for the last turn, session and persisted
endpoint/model totals, with **Reset**. USD estimates use only entered input/output prices per 1M tokens, never
guessed prices. Live edits save per selected endpoint without reactivation; new endpoint drafts need **Current > Save**.
Plain HTTP prices save immediately on this device.

### Thinking, runtime APIs and navigation

Thinking is one discrete track with the mode names under its ticks; the Advanced effort is the same value kept in
the draft and has no second track on the form. The selectable modes are Off, Low, Medium, High, Extra high and Max.
Medium is the unconfigured default.
Existing saved values restore without emitting changes or saving a draft. A saved `Minimal` value displays
at Low and stays on the wire until the player changes the effort.
Advanced effort edits stay in the endpoint draft; the quick control updates connected thinking for
the next turn. Reasoning dialect remains a separate dropdown. Unsupported provider/model modes
report errors rather than silently lowering Max or enabling thinking for Off; see the
[wire reference](../../CoreAI/Docs/LLM_ROUTING.md#request-sampling-and-reasoning).

Known provider hosts take precedence over stale local dialect settings. With the endpoint API surface on
`Auto`, OpenAI tool turns with thinking use the Responses API; on `ChatCompletions`, GPT-6 Sol and Luna tool
turns use `reasoning_effort: "none"`. A Chat Completions 400 that names `/v1/responses` switches the endpoint and
model to Responses for the session. Unsupported optional parameters named by HTTP 400 can trigger one retry, with
capability adjustments cached for the endpoint URL/model in this session. An invalid value does not permanently
disable other valid values.

- `CoreAiBackend.SetThinking(effort, out problem)` changes plain-backend thinking.
  `ILlmEndpointThinkingController.SetEndpointThinking(id, effort)` changes a named endpoint;
  `ILlmEndpointPricingController.SetEndpointPrices(id, input, output)` changes its prices;
  `ILlmEndpointApiSurfaceController.SetEndpointApiSurface(id, surface)` switches its HTTP API between `Auto`,
  `ChatCompletions` and `Responses` for the next request. GPT-6.2 tool probes honor the endpoint's API surface pin.
  `LlmClientRegistry` implements all three controllers.
- `CoreAiDeviceKeys.Set(id, key, remember)` / `Forget(id)` manage keys; `Store` accepts a replaceable
  `ICoreAiDeviceKeyStore`. Remember off removes disk storage but retains the session key; Forget clears both.
- `CoreAiApiUsage.Store` accepts a replaceable `ILlmUsageTotalsStore`. Call `SetPrices`, `GetPrices`,
  `Snapshot`, `Reset` and `Flush` on the main thread; the Hub flushes automatically.
- Runtime bools `CoreAiHubWindow.AutoOpenSettingsOnSetupFailure` and global `LlmSetupNavigation.Enabled`
  default true. The next chat setup failure queues one deduplicated opening of Current after text focus
  ends, without sending or retrying a request. `HubSettingsPage.SelectTab("Current")` also accepts
  `"Endpoints"` and `"Statistics"`.
- At the bottom of **Model**, **Hub interface > Scrolling > Mouse wheel step** changes the open Hub and its
  nested scroll views immediately. Enter
  `0` to follow the shared step again. Hosts can change `CoreAiHubWindow.MouseWheelScrollSize` at runtime. The
  shared defaults are 6 on WebGL and 27 on desktop.
- To calibrate in WebGL, enable **Show wheel measurements**, scroll over the middle of the Model page away
  from either end, and compare one mouse notch's Unity wheel delta and page movement with the canvas
  `wheel` event's `deltaY` and `deltaMode` in DevTools. Aim for about 60 panel pixels per mouse notch, then
  check that a short touchpad gesture still produces small, controlled movement.

### Chat usage and transient auto-continue

CoreAI's standalone and F2 chat panels show last-turn/session input and output tokens. A dollar estimate
appears only when the relevant endpoint prices are entered; unknown prices leave tokens only.
`CoreAiChatUsageOptions` has live `ShowUsage`, `ShowCost`, and `CurrencySymbol` setters, exposed by
`CoreAiChatPanel.UsageDisplayOptions`, `CoreAiChatService.UsageDisplayOptions` and
`HubChatPage.UsageDisplayOptions`. Defaults show tokens and priced cost with `$`; the symbol is presentation,
not currency conversion. `CoreAiChatUsageFormatter.Format(snapshot, options)` is available to other surfaces.

For a custom or Lua-backed chat, use `CoreAiChatService.UsageTracker` / `GetUsageSnapshot()`, or the default
`CoreAiApiUsage.Tracker`. `ICoreAiUsageTracker.GetSnapshot()` returns detached `LastTurn` and `Session`
amounts (`Tokens.Input`, `Output`, `Reasoning`, `CacheRead`, `CacheWrite`, plus nullable `EstimatedCost`)
and endpoint/model rows in `Endpoints`. Subscribe to `Changed`; callbacks run on the reporting thread,
so marshal before accessing Unity. Snapshot reads do not perform IO; call `CoreAiApiUsage.Flush()` on
the main thread when the host has no Hub or standard chat panel to flush it.

The existing `RetryingStreamingLlmClientDecorator` owns both completion paths and lends its frozen policy
to each provider request, so a rate-limited tool follow-up resumes without rerunning previous tools.
Resolve `LlmTransientRetrySettings` from the scope to set `Enabled`, `MaxAttempts`, and `BackoffSeconds`;
changes apply from the next request. Defaults are on, six total attempts, and 1 / 3 / 7 / 15 / 30 seconds.
Retry-After or a provider's fractional "try again in" hint wins, with 250 ms margin: 1.667 s waits 1.917 s.
429, 408, 5xx and transient transport/timeout/overload failures can resume. A 400/401/403 does not retry,
apart from the existing one-shot parameter repair. Stop cancels the wait. Total deadlines remain terminal;
already-streamed provider content is never replayed. The status is exposed as `LlmRequestProgress.Status`
and displayed separately from the transcript as, for example, `Rate limited - retrying in 3s (attempt 2/6)`.

The Lua T chat reads these same reports through `CoreAiChatServiceTurnSender`'s optional
`IChatOverlayDiagnosticsSource`: `assistant.UsageText` / `UsageChanged(text)` show the shared formatted
usage, and `assistant.Status.RequestStatus` carries the current provider backoff.
`CoreAiChatUsageFormatter.FormatMultiline` writes one measure per row and keeps four cases apart:
`Tokens: last 1.5k in / 40 out | session 3k in / 80 out` (provider counts) or `Tokens: not reported yet` (no
telemetry); `Cost: last $0.02 (estimate) | ...` or `Cost: no price set (enter prices in AI Settings, Statistics)`
(unavailable prices); `Context: 1,500 of 8,192 tokens (18.3%)` (model capacity known),
`Context: 1,500 tokens; capacity set by the provider`, or `Context: not reported by the provider`. Rows start with
`TokensRowPrefix`, `CostRowPrefix` and `ContextRowPrefix`, so a surface can hide one. Configure the shared service's
`UsageDisplayOptions` or replace its `UsageTracker` at runtime. Rendering does not record usage or retry
requests. See [Lua chat](../../../Docs/CoreAIMods/LUA_CHAT.md) for composition and lifecycle details.

---

## 3. Semantics and caveats

- **A facade switch is a session override.** `CoreAiBackend.Apply*` / `Set*` never rewrite serialized
  `CoreAISettingsAsset` fields: overrides (`HasSessionOverrides`) are dropped at Play Mode entry/exit and domain reload;
  `ClearSessionOverrides()` removes them. Player choices persist separately through endpoint/model/thinking/routing
  saves, device keys and the legacy remembered server. Legacy Apply remembers the server without requiring a test;
  restore tries it even without a key. A saved `*` HTTP selection overrides startup-asset Offline, not explicit session
  Offline; native local hosts remain suppressed under Offline.
- **Takes effect on the next request.** A switch sets the session values on the shared `CoreAISettingsAsset` and
  hot-swaps the routed primary client inside the live `LlmClientRegistry` (rebuilt via
  `LlmPipelineInstaller.BuildRoutedPrimaryClient`). **In-flight requests keep the old client** and finish on it; only
  requests started after the switch use the new backend.
- **Per-role routing manifest profiles are NOT touched.** Only the **legacy-fallback primary client** is swapped. Roles
  pinned to explicit `LlmRoutingManifest` profiles keep resolving to those profiles; if you use per-role routing,
  `CoreAiBackend` changes what the fallback path uses, not your manifest mapping.
- **Pre-bootstrap: returns `false`.** When no live `CoreAILifetimeScope` (with a built container) exists yet, `Apply*` /
  `Set*` change the session values only and return `false`; the normal bootstrap then builds the pipeline from them.
  `false` is *not* an error — check `CoreAiBackend.Status.IsLive` to distinguish "no scope yet" from a live scene.
- **LLMUnity requirements.** `ApplyLlmUnity` needs the LLMUnity package installed (**`COREAI_HAS_LLMUNITY`**, set
  automatically via `versionDefines`) and a resolvable `LLMAgent` (scene-provided or auto-created —
  see [LLMUNITY_SETUP_AND_MODELS.md](LLMUNITY_SETUP_AND_MODELS.md)). Without them the switch degrades to a stub client —
  the `Apply` call still succeeds, but `VerifyAsync` reports the stub/failure, so always probe after switching to
  LLMUnity. On a platform without local-model support (WebGL and any platform other than Windows, macOS, Linux, Android,
  iOS and visionOS) `ApplyLlmUnity` returns `false`, logs the reason once, and leaves the settings unchanged.
- **LLMUnity zero-downtime boundary.** Do not mutate the model/port of the same already-running `LLMAgent`.
  CoreAI rejects that replacement because stopping the shared llama.cpp host would interrupt requests on the
  published generation. Configure a separate named `LLMAgent` on a unique port, wait until the candidate is
  Ready, then reassign the profile. Multiple local endpoints therefore require multiple named hosts.
- **`VerifyAsync` needs a live scope.** Without a running `CoreAILifetimeScope` it returns `Ok = false` with an
  explanatory error instead of throwing. On timeout it returns `Ok = false` with `"Probe timed out after Ns."`.
- **Thread-safety:** switch/mutate calls are serialized behind an internal lock; `VerifyAsync` is safe to call from UI
  handlers.
- **Secrets:** direct `CoreAiBackend` key changes are session-only unless separately remembered through
  `CoreAiDeviceKeys`; the Hub defaults Remember on. Device keys stay outside endpoint JSON, world exports and project
  assets. A key typed into the asset itself (inspector) is serialized — do not commit real keys. A non-empty key on an
  asset under `Resources/` fails the build
  ([COREAI_SETTINGS.md § Production validation](COREAI_SETTINGS.md#production-validation)).

### Context occupancy

Chat and Hub usage display the latest provider-measured request prompt as used/window with a percent.
The default window is131072 tokens. Aggregated turn/session input is not context occupancy. The actual
routed window wins when known; windows at or above UnlimitedContextWindowTokens show tokens only,
without a fabricated percentage. Missing prompt usage and a newly started request clear occupancy
until measured usage arrives. CoreAiChatUsageOptions.ShowContextUsage and ContextWindowTokens are
runtime presentation defaults; request metadata is transient and is not added to persisted totals.
