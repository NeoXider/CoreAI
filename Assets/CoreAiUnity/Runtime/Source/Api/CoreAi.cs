#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using UnityEngine;

namespace CoreAI
{
    /// <summary>
    /// One-line CoreAI entrypoint: buffered (<c>await</c>) and streaming LLM calls over
    /// <see cref="IAiOrchestrationService"/> (queue, metrics, command publish) without hand-wiring VContainer.
    /// <para><b>Quick start.</b> Add <see cref="CoreAILifetimeScope"/> to a scene, then:</para>
    /// <code>
    /// string answer = await CoreAi.AskAsync("Hello!", roleId: "SmartChat");
    /// // Streaming string chunks:
    /// await foreach (string chunk in CoreAi.StreamAsync("Tell a joke", "SmartChat"))
    ///     label.text += chunk;
    /// // Smart path (streaming if enabled in settings / agent / UI):
    /// await CoreAi.SmartAskAsync("Question", "SmartChat", onChunk: c => label.text += c);
    /// // Images (vision models) and text files (any model), one or many:
    /// string seen = await CoreAi.AskAsync("What is on screen?", Camera.main.CaptureAiAttachment());
    /// string diff = await CoreAi.AskAsync("Compare", new[] { before.ToAiAttachment(), AiAttachment.FromFile(path) });
    /// // Full orchestrator (memory, authority, metrics, publish):
    /// var task = new AiTaskRequest { RoleId = "Creator", Hint = "Emit a JSON command" };
    /// string result = await CoreAi.OrchestrateAsync(task);
    /// await foreach (var chunk in CoreAi.OrchestrateStreamAsync(task))
    ///     Debug.Log(chunk.Text);
    /// </code>
    /// <para>
    /// <b>Failures.</b> A string-returning call never hands a failure back as the reply: a provider error, a
    /// missing backend or an empty completion throws <see cref="LlmRequestFailedException"/> (an
    /// <see cref="InvalidOperationException"/> carrying <see cref="LlmErrorCode"/>; pass its
    /// <see cref="LlmRequestFailedException.Failure"/> to <see cref="LlmErrorPresentation.ToUserMessage(LlmClientException, string)"/>
    /// for a player-facing sentence), a stopped turn throws <see cref="OperationCanceledException"/> and a library
    /// timeout <see cref="LlmOperationTimeoutException"/>. The <c>*ResultAsync</c> twins return the same failure as an
    /// <see cref="LlmCompletionResult"/> with <c>Ok = false</c> instead. With a host orchestrator that exposes no typed
    /// results (not <see cref="IAiTaskResultService"/>) the buffered string calls return what that orchestrator
    /// returns, because nothing else is known about the turn.
    /// </para>
    /// <para>
    /// Services resolve lazily from the first located <see cref="CoreAILifetimeScope"/>.
    /// Cached instances retire when the resolved scope disappears or its container changes.
    /// Use <see cref="Invalidate"/> for other host composition changes that require a fresh resolution.
    /// </para>
    /// </summary>
    public static class CoreAi
    {
        private static readonly object SyncRoot = new();
        private static CoreAILifetimeScope? _scope;
        private static object? _resolvedContainer;
        private static CoreAiChatService? _chatService;
        private static IAiOrchestrationService? _orchestrator;
        private static Func<IAiOrchestrationService>? _orchestratorResolver;
        private static ICoreAISettings? _settings;
        private static CoreAiAgent? _agent;
        private static readonly object ToolCallSyncRoot = new();
        private static readonly InMemoryLlmToolCallHistory ToolCallHistory = new(capacity: 512);
        private static event Action<LlmToolCallRecord>? OnToolCallRecord;

        // Static facade: no DI scope is guaranteed here, so route through the shared fallback
        // game logger instead of UnityEngine.Debug (keeps feature filtering and sink routing).
        private static void LogFacadeWarning(string message)
        {
            GameLoggerUnscopedFallback.Instance.LogWarning(feature: GameLogFeature.Core, message: message);
        }

        /// <summary>
        /// The player's agent, the one the T overlay and the F2 chat talk to: the same role (the Agent), history and
        /// orchestrator session, from code. Three lines get an answer in a scene with a CoreAI scope:
        /// <code>
        /// string answer = await CoreAi.Agent.AskAsync("Build a red tower next to me");
        /// await foreach (string text in CoreAi.Agent.StreamAsync("Explain the last mod")) Debug.Log(text);
        /// string idea = await CoreAi.Agent.AskAsync("Name this level", new AgentAskOptions { UseSession = false });
        /// </code>
        /// Without a configured model <see cref="CoreAiAgent.AskAsync"/> throws <see cref="AgentNotConfiguredException"/>
        /// with what to set. The services are resolved on every call, so the same object follows scene changes.
        /// </summary>
        public static CoreAiAgent Agent
        {
            get
            {
                lock (SyncRoot)
                {
                    return _agent ??= new CoreAiAgent(port: new CoreAiChatServiceAgentPort(chat: RequireChatService,
                        settings: () => GetSettings()!));
                }
            }
        }

        /// <summary>True when CoreAI services resolved successfully.</summary>
        public static bool IsReady
        {
            get
            {
                lock (SyncRoot)
                {
                    return TryResolve(chatService: out _, orchestrator: out _, settings: out _);
                }
            }
        }

        /// <summary>
        /// Clears cached service references. Call after scene loads, container rebuilds, or between test fixtures; safe to repeat.
        /// </summary>
        public static void Invalidate()
        {
            lock (SyncRoot)
            {
                _scope = null;
                _resolvedContainer = null;
                _chatService = null;
                _orchestrator = null;
                _orchestratorResolver = null;
                _settings = null;
                _agent = null;
            }

            // CoreAI.Core is UnityEngine-free, so its static facade state is reset here to survive
            // Enter Play Mode without Domain Reload. The CoreAiEvents bus is NOT cleared here — a manual
            // scene-change Invalidate() must not clobber persistent (cross-scene/bootstrap) subscribers;
            // it is cleared only at play-mode entry from ResetForSubsystemRegistration().
            CoreAIAgent.Reset();
        }

        /// <summary>
        /// Overrides orchestrator resolution until <see cref="Invalidate"/> is called.
        /// Automatic scene-scope changes do not replace the explicit host resolver.
        /// </summary>
        public static void SetResolver(Func<IAiOrchestrationService> resolver)
        {
            if (resolver == null) throw new ArgumentNullException(paramName: nameof(resolver));

            lock (SyncRoot)
            {
                _scope = null;
                _resolvedContainer = null;
                _chatService = null;
                _settings = null;
                _orchestratorResolver = resolver;
                _orchestrator = null;
            }
        }

        /// <summary>
        /// Sends a chat turn and waits for the full model text (non-streaming). Persists history for
        /// <paramref name="roleId"/> when ChatHistory is enabled.
        /// </summary>
        /// <remarks>Use <c>await</c> only; blocking the Unity main thread via <c>.Result</c>/<c>.Wait()</c> risks deadlocks with MEAI marshaling.</remarks>
        /// <exception cref="LlmRequestFailedException">The turn failed (see the class summary).</exception>
        public static async Task<string?> AskAsync(
            string userMessage,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return await SendTextAsync(svc: svc, task: svc.CreateTaskRequest(userText: userMessage, roleId: roleId),
                operation: AskOperation,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// <see cref="AskAsync(string, string, CancellationToken)"/> that returns the whole outcome: the reply, or
        /// <c>Ok = false</c> with <see cref="LlmCompletionResult.ErrorCode"/>, the HTTP status and the error text,
        /// plus usage. Never throws for a failed turn; a stopped turn throws <see cref="OperationCanceledException"/>.
        /// Needs an orchestrator with typed results (every built-in composition).
        /// </summary>
        /// <exception cref="NotSupportedException">The host orchestrator exposes no typed task results.</exception>
        public static Task<LlmCompletionResult> AskResultAsync(
            string userMessage,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageResultAsync(request: svc.CreateTaskRequest(userText: userMessage, roleId: roleId),
                ct: cancellationToken);
        }

        /// <summary><see cref="AskResultAsync(string, string, CancellationToken)"/> with one attachment.</summary>
        public static Task<LlmCompletionResult> AskResultAsync(
            string userMessage,
            AiAttachment attachment,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return AskResultAsync(userMessage: userMessage, attachments: AiAttachmentList.Of(attachment: attachment),
                roleId: roleId, cancellationToken: cancellationToken);
        }

        /// <summary><see cref="AskResultAsync(string, string, CancellationToken)"/> with any number of attachments.</summary>
        public static Task<LlmCompletionResult> AskResultAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageResultAsync(
                request: svc.CreateTaskRequest(userText: userMessage, roleId: roleId, attachments: attachments),
                ct: cancellationToken);
        }

        private const string AskOperation = "CoreAi.AskAsync";

        /// <summary>
        /// The buffered string path: the typed result when the orchestrator has one (a failure throws), the legacy
        /// string otherwise.
        /// </summary>
        private static async Task<string?> SendTextAsync(
            CoreAiChatService svc,
            AiTaskRequest task,
            string operation,
            CancellationToken cancellationToken)
        {
            if (!svc.SupportsTaskResults) return await svc.SendMessageAsync(request: task, ct: cancellationToken);

            LlmCompletionResult result = await svc.SendMessageResultAsync(request: task, ct: cancellationToken);
            return LlmTurnFailure.ContentOrThrow(result: result, operation: operation);
        }

        /// <summary>
        /// <see cref="AskAsync(string, string, CancellationToken)"/> with one attachment — an image (sent to a
        /// vision-capable model) or a text-like file (inlined into the prompt for any model):
        /// <code>
        /// string answer = await CoreAi.AskAsync("What is wrong with this level?", Camera.main.CaptureAiAttachment());
        /// string review = await CoreAi.AskAsync("Review this script", AiAttachment.FromText("enemy.lua", luaSource));
        /// </code>
        /// </summary>
        public static Task<string?> AskAsync(
            string userMessage,
            AiAttachment attachment,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return AskAsync(userMessage: userMessage, attachments: AiAttachmentList.Of(attachment: attachment),
                roleId: roleId, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// <see cref="AskAsync(string, string, CancellationToken)"/> with any number of attachments (several
        /// images, images and text files, in order). An empty <paramref name="userMessage"/> sends the attachments
        /// alone; a null list (or one of only nulls) is the prompt-only turn. Images reach only vision-capable models
        /// (see <see cref="IsVisionEnabled"/>); text files reach every model.
        /// <para>
        /// Neither the list nor the image bytes are copied, and they are read again on every provider request of the
        /// turn (tool-call roundtrips, the final summary, retries): keep them unchanged until the returned
        /// <see cref="Task"/> completes. A bare <c>null</c> second argument is ambiguous between the overloads
        /// (CS0121); pass <c>roleId:</c> by name or cast the null.
        /// </para>
        /// </summary>
        public static async Task<string?> AskAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return await SendTextAsync(svc: svc,
                task: svc.CreateTaskRequest(userText: userMessage, roleId: roleId, attachments: attachments),
                operation: AskOperation,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Whether the configured model can receive images (vision / multimodal). Gates the camera send
        /// path and any vision-tool registration: when <c>false</c>, callers should fall back to
        /// <see cref="AskAsync"/> and omit images/tools. Resolved from <c>CoreAISettingsAsset.VisionSupport</c>
        /// (On / Off / Auto-by-model-name).
        /// </summary>
        public static bool IsVisionEnabled()
        {
            return RequireChatService().IsVisionEnabled();
        }

        /// <summary>
        /// Captures the named camera and sends it to a vision-capable model as a single USER message
        /// (prompt + JPEG screenshot serialized to OpenAI <c>image_url</c>). The provider-safe camera →
        /// model path. Throws when the configured model is text-only — check <see cref="IsVisionEnabled"/>
        /// first. Returns the model's text reply.
        /// <code>
        /// if (CoreAi.IsVisionEnabled())
        ///     string answer = await CoreAi.AskWithCameraAsync("What is on screen?", "main", "SmartChat");
        /// </code>
        /// </summary>
        public static Task<string> AskWithCameraAsync(
            string prompt,
            string cameraName = "main",
            string roleId = BuiltInAgentRoleIds.SmartChat,
            int width = 512,
            int height = 512,
            CancellationToken cancellationToken = default)
        {
            return RequireChatService()
                .AskWithCameraAsync(prompt: prompt, cameraName: cameraName, roleId: roleId, width: width,
                    height: height, ct: cancellationToken);
        }

        /// <summary>
        /// Camera overload taking an already-resolved <see cref="UnityEngine.Camera"/> (no name lookup).
        /// See <see cref="AskWithCameraAsync(string,string,string,int,int,CancellationToken)"/>.
        /// </summary>
        public static Task<string> AskWithCameraAsync(
            string prompt,
            Camera camera,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            int width = 512,
            int height = 512,
            CancellationToken cancellationToken = default)
        {
            return RequireChatService().AskWithCameraAsync(prompt: prompt, camera: camera, roleId: roleId, width: width,
                height: height, ct: cancellationToken);
        }

        /// <summary>
        /// Registers the agent-vision <c>camera</c> tool (<see cref="Vision.CameraLlmTool"/>: <c>camera_capture</c>,
        /// alias <c>screenshot</c>, <c>camera_look</c>, <c>camera_orbit</c>, <c>camera_list</c>) on
        /// <paramref name="roleId"/> so a vision-capable model can request a screenshot — but only when
        /// <see cref="IsVisionEnabled"/> is <c>true</c>. For text-only models this is a no-op. Returns whether the
        /// role has the tool afterwards (it may already have had it).
        /// <para>
        /// Nothing else is needed to show the model the picture: the tool returns an <see cref="LlmToolImageResult"/>
        /// and the tool loop lifts the frame into a user image message before the next request, automatically.
        /// The older scene tool <c>camera_tool</c> (<c>capture_camera</c>) this method used to register was removed
        /// after its release of aliasing; a request allowlist that still names it reaches the <c>camera</c> tool.
        /// </para>
        /// </summary>
        public static bool RegisterCameraVisionTool(string roleId = BuiltInAgentRoleIds.SmartChat)
        {
            if (string.IsNullOrWhiteSpace(value: roleId) || !IsVisionEnabled()) return false;

            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out _, orchestrator: out _, settings: out _) || _scope?.Container == null)
                {
                    LogFacadeWarning(message: "[CoreAi] RegisterCameraVisionTool: CoreAI services not resolved.");
                    return false;
                }

                try
                {
                    AgentMemoryPolicy policy =
                        (AgentMemoryPolicy)_scope.Container.Resolve(type: typeof(AgentMemoryPolicy));
                    if (policy == null) return false;

                    Vision.IAgentCameraService cameraService = ResolveCameraServiceOrDefault();
                    string role = roleId.Trim();
                    return CoreAiChatCameraTools.TryAttachCameraTool(policy: policy, cameraService: cameraService,
                               roleId: role, enabled: true) ||
                           RoleHasTool(policy: policy, roleId: role, toolName: CoreAiChatCameraTools.CameraToolName);
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(message: $"[CoreAi] RegisterCameraVisionTool failed: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// The scope's camera service, or a new <see cref="Vision.AgentCameraService"/> when the scope registers none
        /// (a host without the world installer, which the removed scene tool served from <c>Camera.main</c>).
        /// </summary>
        private static Vision.IAgentCameraService ResolveCameraServiceOrDefault()
        {
            try
            {
                if (_scope.Container.Resolve(type: typeof(Vision.IAgentCameraService)) is Vision.IAgentCameraService
                    service)
                    return service;
            }
            catch (Exception ex)
            {
                LogFacadeWarning(
                    message: $"[CoreAi] RegisterCameraVisionTool: no camera service registered ({ex.Message}); " +
                             "the camera tool uses its own.");
            }

            return new Vision.AgentCameraService();
        }

        private static bool RoleHasTool(AgentMemoryPolicy policy, string roleId, string toolName)
        {
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: roleId))
                if (tool != null && string.Equals(a: tool.Name, b: toolName,
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        /// <summary>
        /// Registers the on-demand <c>game_state</c> tool on an agent role so the model can pull the current
        /// host telemetry (wave, score, mode, player stats, ...) when it needs it — instead of relying on
        /// state baked into earlier messages, which goes stale. The tool reads the live
        /// <see cref="CoreAI.Session.ISessionTelemetryProvider"/> the game updates from gameplay. Returns
        /// whether it was registered.
        /// </summary>
        public static bool RegisterGameStateTool(string roleId = BuiltInAgentRoleIds.SmartChat)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out _, orchestrator: out _, settings: out _) || _scope?.Container == null)
                {
                    LogFacadeWarning(message: "[CoreAi] RegisterGameStateTool: CoreAI services not resolved.");
                    return false;
                }

                try
                {
                    AgentMemoryPolicy policy =
                        (AgentMemoryPolicy)_scope.Container.Resolve(type: typeof(AgentMemoryPolicy));
                    Session.ISessionTelemetryProvider telemetry =
                        (Session.ISessionTelemetryProvider)_scope.Container.Resolve(
                            type: typeof(Session.ISessionTelemetryProvider));
                    if (policy == null || telemetry == null) return false;

                    policy.AddToolForRole(roleId: roleId.Trim(), tool: new GameStateLlmTool(telemetry: telemetry));
                    return true;
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(message: $"[CoreAi] RegisterGameStateTool failed: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// Adds an on-demand skill to an agent role at runtime (the code path; the inspector path
        /// is CoreAILifetimeScope's Role Skills list). The role gets a <c>read_skill</c> catalog on
        /// first use; skills added later — even mid-session — are immediately readable. Build the
        /// <see cref="SkillSet"/> from code, <see cref="SkillSet.FromTextContent"/> (e.g. a
        /// <c>TextAsset.text</c>), <see cref="SkillSet.FromFile"/>, or
        /// <c>SkillSetAsset.BuildSkillSet()</c>. Returns whether the skill was registered.
        /// </summary>
        public static bool AddSkillForRole(string roleId, SkillSet skill)
        {
            if (string.IsNullOrWhiteSpace(value: roleId) || skill == null) return false;

            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out _, orchestrator: out _, settings: out _) || _scope?.Container == null)
                {
                    LogFacadeWarning(message: "[CoreAi] AddSkillForRole: CoreAI services not resolved.");
                    return false;
                }

                try
                {
                    AgentMemoryPolicy policy =
                        (AgentMemoryPolicy)_scope.Container.Resolve(type: typeof(AgentMemoryPolicy));
                    if (policy == null) return false;

                    policy.AddSkillForRole(roleId: roleId.Trim(), skill: skill);
                    return true;
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(message: $"[CoreAi] AddSkillForRole failed: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// Legacy path: sends a separate one-shot USER message with the image carried by a camera result JSON that
        /// still has a base64 <c>dataUri</c> (the pre-typed <c>capture_camera</c> shape, or a host tool of that
        /// shape). Returns <c>null</c> when the JSON carries no usable image or vision is disabled.
        /// <para>
        /// Today's camera tools need no follow-up: their frame reaches the model inside the same turn,
        /// automatically, and their <see cref="LlmToolCallCompleted.ResultJson"/> is only the summary (no image), so
        /// passing it here returns <c>null</c>. To ask about a frame a tool produced, take it from
        /// <see cref="OnToolExecuted"/> (<c>((LlmToolImageResult)result).Images[0]</c>) and use
        /// <see cref="AskWithImageFollowUpAsync(string, AiAttachment, string, CancellationToken)"/>.
        /// </para>
        /// </summary>
        public static Task<string> AskWithImageFollowUpAsync(
            string followUpPrompt,
            string captureCameraResultJson,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return RequireChatService()
                .AskWithImageFollowUpAsync(followUpPrompt: followUpPrompt,
                    captureCameraResultJson: captureCameraResultJson, roleId: roleId, ct: cancellationToken);
        }

        /// <summary>
        /// Sends <paramref name="image"/> with <paramref name="followUpPrompt"/> as a separate one-shot USER message
        /// (no history, no tools) to the vision model and returns its reply, e.g. an image a tool returned:
        /// <code>
        /// CoreAi.OnToolExecuted += (role, tool, args, result) =>
        /// {
        ///     if (result is LlmToolImageResult shot &amp;&amp; shot.Images.Count > 0)
        ///         _ = CoreAi.AskWithImageFollowUpAsync("Is the castle finished?", shot.Images[0]);
        /// };
        /// </code>
        /// Returns <c>null</c> when vision is disabled. The image bytes are not copied: keep them unchanged until
        /// the returned <see cref="Task"/> completes.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="image"/> is not a supported image.</exception>
        public static Task<string> AskWithImageFollowUpAsync(
            string followUpPrompt,
            AiAttachment image,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return RequireChatService().AskWithImageFollowUpAsync(followUpPrompt: followUpPrompt, image: image,
                roleId: roleId, ct: cancellationToken);
        }

        /// <summary>
        /// Streams model text as stripped string chunks (<c>&lt;think&gt;</c> filtered). Terminal empty chunks are not yielded.
        /// </summary>
        public static IAsyncEnumerable<string> StreamAsync(
            string userMessage,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return StreamTextAsync(userMessage: userMessage, attachments: null, roleId: roleId,
                cancellationToken: cancellationToken);
        }

        /// <summary><see cref="StreamAsync(string, string, CancellationToken)"/> with one attachment (image or text file).</summary>
        public static IAsyncEnumerable<string> StreamAsync(
            string userMessage,
            AiAttachment attachment,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return StreamTextAsync(userMessage: userMessage, attachments: AiAttachmentList.Of(attachment: attachment),
                roleId: roleId, cancellationToken: cancellationToken);
        }

        /// <summary><see cref="StreamAsync(string, string, CancellationToken)"/> with any number of attachments.</summary>
        public static IAsyncEnumerable<string> StreamAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return StreamTextAsync(userMessage: userMessage, attachments: attachments, roleId: roleId,
                cancellationToken: cancellationToken);
        }

        // WHY: one iterator behind the public overloads - the service is still resolved on the first MoveNextAsync,
        // exactly as before, and a token given to WithCancellation still merges through [EnumeratorCancellation].
        private static async IAsyncEnumerable<string> StreamTextAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId,
            [EnumeratorCancellation]
            CancellationToken cancellationToken)
        {
            CoreAiChatService svc = RequireChatService();
            await foreach (LlmStreamChunk chunk in attachments == null
                               ? svc.SendMessageStreamingAsync(userText: userMessage, roleId: roleId,
                                   ct: cancellationToken)
                               : svc.SendMessageStreamingAsync(userText: userMessage, attachments: attachments,
                                   roleId: roleId, ct: cancellationToken))
            {
                LlmTurnFailure.ThrowIfFailed(chunk: chunk, operation: "CoreAi.StreamAsync");

                if (chunk.IsDone && string.IsNullOrEmpty(value: chunk.Text)) yield break;

                if (!string.IsNullOrEmpty(value: chunk.Text)) yield return chunk.Text;
            }
        }

        /// <summary>
        /// Raw streaming enumeration with <see cref="LlmStreamChunk"/> metadata (completion flag, errors, usage).
        /// </summary>
        public static IAsyncEnumerable<LlmStreamChunk> StreamChunksAsync(
            string userMessage,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageStreamingAsync(userText: userMessage, roleId: roleId, ct: cancellationToken);
        }

        /// <summary><see cref="StreamChunksAsync(string, string, CancellationToken)"/> with one attachment.</summary>
        public static IAsyncEnumerable<LlmStreamChunk> StreamChunksAsync(
            string userMessage,
            AiAttachment attachment,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            return StreamChunksAsync(userMessage: userMessage, attachments: AiAttachmentList.Of(attachment: attachment),
                roleId: roleId, cancellationToken: cancellationToken);
        }

        /// <summary><see cref="StreamChunksAsync(string, string, CancellationToken)"/> with any number of attachments.</summary>
        public static IAsyncEnumerable<LlmStreamChunk> StreamChunksAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageStreamingAsync(userText: userMessage, attachments: attachments, roleId: roleId,
                ct: cancellationToken);
        }

        /// <summary>
        /// Streaming turn with a full <see cref="AiTaskRequest"/> (same path as
        /// <see cref="SendMessageStreamingAsync"/> for UI). Use this when the host must pass
        /// per-call fields such as <see cref="AiTaskRequest.AllowedToolNames"/> and
        /// <see cref="AiTaskRequest.ForcedToolMode"/> so streaming matches
        /// <see cref="OrchestrateAsync"/> semantics.
        /// </summary>
        public static IAsyncEnumerable<LlmStreamChunk> StreamChunksAsync(
            AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            IAiOrchestrationService orchestrator = RequireOrchestrator();
            return svc.SendMessageStreamingAsync(
                request: ResolveActorBeforeAdmission(orchestrator: orchestrator, task: task), ct: cancellationToken);
        }

        /// <summary>
        /// Chooses streaming vs buffered mode using <see cref="CoreAiChatService.IsStreamingEnabled(string, bool?)"/>.
        /// Optional <paramref name="onChunk"/> receives live text fragments; returns the full concatenated string.
        /// A stream that ends with an error throws like <see cref="StreamAsync(string, string, CancellationToken)"/>
        /// (the fragments already delivered stay delivered); a failed buffered turn throws the same way.
        /// </summary>
        /// <exception cref="LlmRequestFailedException">The turn failed (see the class summary).</exception>
        public static Task<string?> SmartAskAsync(
            string userMessage,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            Action<string>? onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageSmartAsync(userText: userMessage, roleId: roleId,
                onChunk: AdaptTextChunks(onChunk: onChunk), uiStreamingOverride: uiStreamingOverride,
                ct: cancellationToken)!;
        }

        /// <summary><see cref="SmartAskAsync(string, string, Action{string}, bool?, CancellationToken)"/> with one attachment.</summary>
        public static Task<string?> SmartAskAsync(
            string userMessage,
            AiAttachment attachment,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            Action<string>? onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken cancellationToken = default)
        {
            return SmartAskAsync(userMessage: userMessage, attachments: AiAttachmentList.Of(attachment: attachment),
                roleId: roleId, onChunk: onChunk, uiStreamingOverride: uiStreamingOverride,
                cancellationToken: cancellationToken);
        }

        /// <summary><see cref="SmartAskAsync(string, string, Action{string}, bool?, CancellationToken)"/> with any number of attachments.</summary>
        public static Task<string?> SmartAskAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            Action<string>? onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageSmartAsync(userText: userMessage, attachments: attachments, roleId: roleId,
                onChunk: AdaptTextChunks(onChunk: onChunk),
                uiStreamingOverride: uiStreamingOverride, ct: cancellationToken)!;
        }

        /// <summary>
        /// <see cref="SmartAskAsync(string, string, Action{string}, bool?, CancellationToken)"/> that returns the whole
        /// outcome: <c>Ok = false</c> with the error category and the text streamed so far for a failed turn, instead
        /// of an exception. A stopped turn throws <see cref="OperationCanceledException"/>.
        /// </summary>
        public static Task<LlmCompletionResult> SmartAskResultAsync(
            string userMessage,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            Action<string>? onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageSmartResultAsync(
                request: svc.CreateTaskRequest(userText: userMessage, roleId: roleId),
                onChunk: AdaptTextChunks(onChunk: onChunk),
                uiStreamingOverride: uiStreamingOverride, ct: cancellationToken);
        }

        /// <summary><see cref="SmartAskResultAsync(string, string, Action{string}, bool?, CancellationToken)"/> with one attachment.</summary>
        public static Task<LlmCompletionResult> SmartAskResultAsync(
            string userMessage,
            AiAttachment attachment,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            Action<string>? onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken cancellationToken = default)
        {
            return SmartAskResultAsync(userMessage: userMessage,
                attachments: AiAttachmentList.Of(attachment: attachment), roleId: roleId, onChunk: onChunk,
                uiStreamingOverride: uiStreamingOverride, cancellationToken: cancellationToken);
        }

        /// <summary><see cref="SmartAskResultAsync(string, string, Action{string}, bool?, CancellationToken)"/> with any number of attachments.</summary>
        public static Task<LlmCompletionResult> SmartAskResultAsync(
            string userMessage,
            IReadOnlyList<AiAttachment>? attachments,
            string roleId = BuiltInAgentRoleIds.SmartChat,
            Action<string>? onChunk = null,
            bool? uiStreamingOverride = null,
            CancellationToken cancellationToken = default)
        {
            CoreAiChatService svc = RequireChatService();
            return svc.SendMessageSmartResultAsync(
                request: svc.CreateTaskRequest(userText: userMessage, roleId: roleId, attachments: attachments),
                onChunk: AdaptTextChunks(onChunk: onChunk), uiStreamingOverride: uiStreamingOverride,
                ct: cancellationToken);
        }

        private static Action<LlmStreamChunk>? AdaptTextChunks(Action<string>? onChunk)
        {
            return onChunk == null
                ? null
                : new Action<LlmStreamChunk>(chunk =>
                {
                    if (!string.IsNullOrEmpty(value: chunk.Text) && !chunk.IsDone) onChunk(obj: chunk.Text);
                });
        }

        /// <summary>
        /// Full orchestrator pass: telemetry snapshot, prompt composition, authority, queued execution,
        /// structured-response policy, <c>ApplyAiGameCommand</c> publication, metrics. A turn that authority or
        /// validation blocks, or that the provider fails, throws <see cref="LlmRequestFailedException"/> (the code
        /// says which: <see cref="LlmErrorCode.InvalidRequest"/> for a blocked or invalid turn), never <c>null</c>
        /// and never the error text. <see cref="OrchestrateResultAsync"/> returns the outcome without throwing.
        /// </summary>
        /// <exception cref="LlmRequestFailedException">The turn failed (see the class summary).</exception>
        public static Task<string?> OrchestrateAsync(
            AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            IAiOrchestrationService svc = RequireOrchestrator();
            AiTaskRequest admitted = ResolveActorBeforeAdmission(orchestrator: svc, task: task);
            return svc is IAiTaskResultService typed && typed.SupportsTaskResults
                ? OrchestrateTypedAsync(typed: typed, admitted: admitted, cancellationToken: cancellationToken)
                : svc.RunTaskAsync(task: admitted, cancellationToken: cancellationToken)!;
        }

        private static async Task<string?> OrchestrateTypedAsync(
            IAiTaskResultService typed,
            AiTaskRequest admitted,
            CancellationToken cancellationToken)
        {
            LlmCompletionResult result =
                await typed.RunTaskResultAsync(task: admitted, cancellationToken: cancellationToken);
            return LlmTurnFailure.ContentOrThrow(result: result, operation: "CoreAi.OrchestrateAsync");
        }

        /// <summary>
        /// <see cref="OrchestrateAsync"/> that returns the whole outcome (<c>Ok = false</c> with the error category
        /// for a blocked or failed turn) instead of throwing; a stopped turn throws
        /// <see cref="OperationCanceledException"/>.
        /// </summary>
        /// <exception cref="NotSupportedException">The host orchestrator exposes no typed task results.</exception>
        public static Task<LlmCompletionResult> OrchestrateResultAsync(
            AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            IAiOrchestrationService svc = RequireOrchestrator();
            if (svc is not IAiTaskResultService typed || !typed.SupportsTaskResults)
                throw new NotSupportedException(message: "The orchestrator does not expose typed task results.");

            return typed.RunTaskResultAsync(task: ResolveActorBeforeAdmission(orchestrator: svc, task: task),
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Streaming counterpart to <see cref="OrchestrateAsync"/> emitting deltas, filtering <c>&lt;think&gt;</c>,
        /// then validating structure and publishing <c>ApplyAiGameCommand</c>. Failures surface as terminal <see cref="LlmStreamChunk.Error"/> payloads.
        /// </summary>
        public static IAsyncEnumerable<LlmStreamChunk> OrchestrateStreamAsync(
            AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            IAiOrchestrationService svc = RequireOrchestrator();
            return svc.RunStreamingAsync(task: ResolveActorBeforeAdmission(orchestrator: svc, task: task),
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Streams an orchestrator turn while accumulating the concatenated assistant text and forwarding fragments to <paramref name="onChunk"/>.
        /// </summary>
        public static async Task<string> OrchestrateStreamCollectAsync(
            AiTaskRequest task,
            Action<string>? onChunk = null,
            CancellationToken cancellationToken = default)
        {
            StringBuilder sb = new();
            await foreach (LlmStreamChunk chunk in OrchestrateStreamAsync(task: task,
                               cancellationToken: cancellationToken))
            {
                LlmTurnFailure.ThrowIfFailed(chunk: chunk, operation: "CoreAi.OrchestrateStream");

                if (chunk.IsDone) break;

                if (!string.IsNullOrEmpty(value: chunk.Text))
                {
                    sb.Append(value: chunk.Text);
                    onChunk?.Invoke(obj: chunk.Text);
                }
            }

            return sb.ToString();
        }

        /// <summary>Returns the resolved chat service or throws when the CoreAI lifetime scope is unavailable.</summary>
        public static CoreAiChatService GetChatService()
        {
            return RequireChatService();
        }

        /// <summary>
        /// Non-throwing resolver: succeeds when <see cref="CoreAILifetimeScope"/> is present with a usable <see cref="ILlmClient"/>.
        /// </summary>
        public static bool TryGetChatService(out CoreAiChatService? chatService)
        {
            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out chatService, orchestrator: out _, settings: out _) ||
                    chatService == null)
                {
                    chatService = null;
                    return false;
                }

                return true;
            }
        }

        /// <summary>Returns the resolved orchestration service or throws when the CoreAI lifetime scope is unavailable.</summary>
        public static IAiOrchestrationService GetOrchestrator()
        {
            return RequireOrchestrator();
        }

        /// <summary>
        /// Non-throwing orchestrator resolver (expects <see cref="IAiOrchestrationService"/> after <c>RegisterCorePortable()</c>).
        /// </summary>
        public static bool TryGetOrchestrator(out IAiOrchestrationService? orchestrator)
        {
            lock (SyncRoot)
            {
                TryResolve(chatService: out _, orchestrator: out orchestrator, settings: out _);
                if (orchestrator == null) return false;

                return true;
            }
        }

        /// <summary>Reads host <see cref="ICoreAISettings"/> from DI when available.</summary>
        public static ICoreAISettings? GetSettings()
        {
            lock (SyncRoot)
            {
                TryResolve(chatService: out _, orchestrator: out _, settings: out ICoreAISettings? settings);
                return settings;
            }
        }

        /// <summary>Delegate for global tool lifecycle notifications.</summary>
        /// <param name="roleId">Agent role id.</param>
        /// <param name="toolName">Tool name.</param>
        /// <param name="arguments">Model-provided arguments (optional).</param>
        /// <param name="result">
        /// The tool's own return value (optional). For a tool that shows the model images — the camera tools
        /// <c>camera_capture</c> and <c>screenshot</c>, and any tool returning
        /// <see cref="LlmToolImageResult"/> — this is that <see cref="LlmToolImageResult"/>, not a JSON string: cast
        /// it and read <see cref="LlmToolImageResult.Images"/>; its <c>ToString()</c> is only the summary text
        /// (no <c>dataUrl</c>). The data-URL helpers (<c>CameraLlmTool.TryExtractImageContentFromResult</c>) apply to
        /// legacy JSON strings only.
        /// </param>
        public delegate void ToolExecutedHandler(string roleId, string toolName,
            IDictionary<string, object?>? arguments, object? result);

        /// <summary>
        /// Raised after the MEAI stack executes a tool (VFX, audio, analytics, etc.).
        /// <code>
        /// CoreAi.OnToolExecuted += (role, tool, args, result) => Debug.Log($"{role} used {tool}");
        /// // Images a tool showed the model (camera frames, renders): the result is the typed object.
        /// CoreAi.OnToolExecuted += (role, tool, args, result) =>
        /// {
        ///     if (result is LlmToolImageResult shot) preview.Show(shot.Images);
        /// };
        /// </code>
        /// <para>
        /// For camera tools <c>result</c> is an <see cref="LlmToolImageResult"/>, not the JSON string with a
        /// <c>dataUrl</c> it was before; see <see cref="ToolExecutedHandler"/>.
        /// </para>
        /// </summary>
        public static event ToolExecutedHandler? OnToolExecuted;

        /// <summary>Raised immediately before a model-requested tool call is executed.</summary>
        public static event Action<LlmToolCallStarted>? OnToolCallStarted;

        /// <summary>Raised after a model-requested tool call completes successfully.</summary>
        public static event Action<LlmToolCallCompleted>? OnToolCallCompleted;

        /// <summary>Raised after a model-requested tool call fails or returns an unsuccessful result.</summary>
        public static event Action<LlmToolCallFailed>? OnToolCallFailed;

        /// <summary>
        /// Subscribes to all tool-call lifecycle records through a disposable handle.
        /// Use this for gameplay observers, analytics, QA probes, and tests that need real tool execution data.
        /// </summary>
        /// <param name="handler">Called for started/completed/failed records.</param>
        /// <param name="replayExisting">When true, immediately replays the current bounded history snapshot.</param>
        /// <returns>Disposable subscription handle.</returns>
        public static IDisposable SubscribeToolCalls(Action<LlmToolCallRecord> handler, bool replayExisting = false)
        {
            if (handler == null) throw new ArgumentNullException(paramName: nameof(handler));

            lock (ToolCallSyncRoot)
            {
                OnToolCallRecord += handler;
            }

            if (replayExisting)
                foreach (LlmToolCallRecord record in GetToolCallHistorySnapshot())
                    InvokeToolCallRecordHandler(handler: handler, record: record);

            return new DisposableAction(() =>
            {
                lock (ToolCallSyncRoot)
                {
                    OnToolCallRecord -= handler;
                }
            });
        }

        /// <summary>Returns a bounded snapshot of recent tool-call lifecycle records.</summary>
        public static IReadOnlyList<LlmToolCallRecord> GetToolCallHistorySnapshot()
        {
            return ToolCallHistory.Snapshot();
        }

        /// <summary>Clears the public tool-call history snapshot. Active subscribers remain registered.</summary>
        public static void ClearToolCallHistory()
        {
            ToolCallHistory.Clear();
        }

        /// <summary>Internal hook for <c>SmartToolCallingChatClient</c> to surface tool calls to <see cref="OnToolExecuted"/>.</summary>
        internal static void NotifyToolExecuted(string roleId, string toolName, IDictionary<string, object?>? arguments,
            object? result)
        {
            ToolExecutedHandler? handlers = OnToolExecuted;
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((ToolExecutedHandler)handler).Invoke(roleId: roleId, toolName: toolName, arguments: arguments,
                        result: result);
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(message: $"[CoreAi] OnToolExecuted handler error: {ex.Message}");
                }
        }

        /// <summary>Internal hook for tool-call lifecycle publishers.</summary>
        internal static void NotifyToolCallStarted(LlmToolCallStarted evt)
        {
            ToolCallHistory.RecordStarted(evt: evt);
            PublishToolCallRecord(record: new LlmToolCallRecord { Info = evt.Info, Status = "started" });
            PublishToolCallEvent(handlers: OnToolCallStarted, evt: evt, eventName: "OnToolCallStarted");
        }

        /// <summary>Internal hook for tool-call lifecycle publishers.</summary>
        internal static void NotifyToolCallCompleted(LlmToolCallCompleted evt)
        {
            ToolCallHistory.RecordCompleted(evt: evt);
            PublishToolCallRecord(record: new LlmToolCallRecord
            {
                Info = evt.Info,
                Status = "completed",
                ResultJson = evt.ResultJson,
                DurationMs = evt.DurationMs
            });
            PublishToolCallEvent(handlers: OnToolCallCompleted, evt: evt, eventName: "OnToolCallCompleted");
        }

        /// <summary>Internal hook for tool-call lifecycle publishers.</summary>
        internal static void NotifyToolCallFailed(LlmToolCallFailed evt)
        {
            ToolCallHistory.RecordFailed(evt: evt);
            PublishToolCallRecord(record: new LlmToolCallRecord
            {
                Info = evt.Info,
                Status = "failed",
                Error = evt.Error,
                DurationMs = evt.DurationMs
            });
            PublishToolCallEvent(handlers: OnToolCallFailed, evt: evt, eventName: "OnToolCallFailed");
        }

        /// <summary>
        /// Requests cancellation of the current actor/session's work for one role.
        /// Global administrative cancellation remains on the orchestration service's cancellation seams.
        /// </summary>
        public static void StopAgent(string roleId)
        {
            StopAgent(roleId: roleId, actorContext: null);
        }

        public static void StopAgent(string roleId, ActorContext? actorContext)
        {
            if (TryGetOrchestrator(orchestrator: out IAiOrchestrationService? orchestrator) && orchestrator != null)
            {
                if (orchestrator is IActorAiTaskCancellation actorCancellation)
                {
                    ActorContext? actor = actorContext;
                    if (actor == null && orchestrator is IAiActorContextResolver resolver)
                        actor = resolver.ResolveActorContext(task: new AiTaskRequest { RoleId = roleId });

                    if (actor != null) actorCancellation.CancelActorTasks(actorContext: actor.Value, roleId: roleId);
                }
                else
                {
                    LogFacadeWarning(
                        message: "[CoreAi] Actor-specific cancellation is unsupported by this orchestrator.");
                }
            }
        }

        /// <summary>
        /// Compacts <paramref name="roleId"/>'s conversation now, like <c>/compact</c> in the chat: one summarizing
        /// request turns the history since the last summary into a frozen summary the conversation continues from.
        /// <paramref name="instruction"/> says what the summary should keep in particular; it may be empty. Works while
        /// automatic compaction is off; without a scope the result is <see cref="ConversationCompactionOutcome.NotSupported"/>.
        /// </summary>
        public static Task<ConversationCompactionResult> CompactConversationAsync(string roleId,
            string instruction = "", ActorContext? actorContext = null, CancellationToken cancellationToken = default)
        {
            if (!TryGetOrchestrator(orchestrator: out IAiOrchestrationService? orchestrator) || orchestrator == null)
                return Task.FromResult(result: ConversationCompactionResult.NotSupported());

            return orchestrator.CompactConversationAsync(request: new ConversationCompactionRequest
            {
                RoleId = roleId ?? "",
                Instruction = instruction ?? "",
                ActorContext = actorContext
            }, cancellationToken: cancellationToken);
        }

        /// <summary>Clears chat history and/or long-term memory state for <paramref name="roleId"/>.</summary>
        /// <param name="roleId">Role id.</param>
        /// <param name="clearChatHistory">Drop persisted chat turns.</param>
        /// <param name="clearLongTermMemory">Drop MemoryTool state / saved agent memory.</param>
        public static void ClearContext(string roleId, bool clearChatHistory = true, bool clearLongTermMemory = true)
        {
            ClearContext(roleId: roleId, clearChatHistory: clearChatHistory, clearLongTermMemory: clearLongTermMemory,
                actorContext: null);
        }

        public static void ClearContext(string roleId, bool clearChatHistory, bool clearLongTermMemory,
            ActorContext? actorContext)
        {
            ClearContextForActor(roleId: roleId, actorContext: actorContext, clearChatHistory: clearChatHistory,
                clearLongTermMemory: clearLongTermMemory);
        }

        public static void ClearContextForActor(string roleId, ActorContext? actorContext = null,
            bool clearChatHistory = true, bool clearLongTermMemory = true)
        {
            lock (SyncRoot)
            {
                if (TryResolve(chatService: out _, orchestrator: out _, settings: out _) && _scope?.Container != null)
                    try
                    {
                        IAgentMemoryStore? memStore =
                            (IAgentMemoryStore)_scope.Container.Resolve(type: typeof(IAgentMemoryStore));
                        IConversationSummaryStore? summaryStore = clearChatHistory
                            ? (IConversationSummaryStore)_scope.Container.Resolve(
                                type: typeof(IConversationSummaryStore))
                            : null;
                        IAgentMemoryScopeProvider provider =
                            (IAgentMemoryScopeProvider)_scope.Container.Resolve(
                                type: typeof(IAgentMemoryScopeProvider));
                        ActorContext actor = actorContext ??
                                             ((IActorIdentityProvider)_scope.Container.Resolve(
                                                 type: typeof(IActorIdentityProvider)))
                                             .GetActorContext(roleId: roleId);
                        using (AgentMemoryActorScope.Enter(actorContext: actor, scopeProvider: provider,
                                   roleId: roleId))
                        {
                            ClearContextStores(memoryStore: memStore, summaryStore: summaryStore, roleId: roleId,
                                clearChatHistory: clearChatHistory, clearLongTermMemory: clearLongTermMemory);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogFacadeWarning(message: $"[CoreAi] ClearContext memory resolve: {ex.Message}");
                    }
            }
        }

        internal static void ClearContextStores(
            IAgentMemoryStore memoryStore,
            IConversationSummaryStore? summaryStore,
            string roleId,
            bool clearChatHistory,
            bool clearLongTermMemory)
        {
            if (clearLongTermMemory) memoryStore?.Clear(roleId: roleId);

            if (clearChatHistory)
            {
                // WHY: The scope's resolved IAgentMemoryStore (ScopedAgentMemoryStoreDecorator) already drops
                // the derived summary with the history; the explicit clear stays for a bare backing store
                // handed in directly, and is idempotent when both apply.
                memoryStore?.ClearChatHistory(roleId: roleId);
                summaryStore?.ClearSummary(roleId: roleId);
            }
        }

        /// <summary>
        /// Force-injects a <paramref name="skill"/> into <paramref name="roleId"/>'s conversation history
        /// — as if the agent had already called <c>read_skill</c> — without running a model turn. The agent
        /// does not start writing a response; the skill's instructions and tools are just pushed into its
        /// history and read on its next turn. Stored with the internal "tool" role, so the model sees it but
        /// the visible chat stays clean. Returns false when CoreAI is not resolved or the skill is null.
        /// </summary>
        /// <param name="roleId">Target agent role.</param>
        /// <param name="skill">Skill to preload (the host already holds the instance).</param>
        /// <param name="persistToDisk">Persist the appended history immediately (default true).</param>
        public static bool InjectSkillIntoHistory(string roleId, SkillSet skill, bool persistToDisk = true)
        {
            if (skill == null) return false;

            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out _, orchestrator: out _, settings: out _) || _scope?.Container == null)
                {
                    LogFacadeWarning(message: "[CoreAi] InjectSkillIntoHistory: CoreAI services not resolved.");
                    return false;
                }

                try
                {
                    IAgentMemoryStore memStore =
                        (IAgentMemoryStore)_scope.Container.Resolve(type: typeof(IAgentMemoryStore));
                    IAgentMemoryScopeProvider provider =
                        (IAgentMemoryScopeProvider)_scope.Container.Resolve(type: typeof(IAgentMemoryScopeProvider));
                    ActorContext actor =
                        ((IActorIdentityProvider)_scope.Container.Resolve(type: typeof(IActorIdentityProvider)))
                        .GetActorContext(roleId: roleId);
                    using (AgentMemoryActorScope.Enter(actorContext: actor, scopeProvider: provider, roleId: roleId))
                    {
                        return AgentSkillInjection.InjectSkillIntoHistory(store: memStore, roleId: roleId, skill: skill,
                            persistToDisk: persistToDisk);
                    }
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(message: $"[CoreAi] InjectSkillIntoHistory failed: {ex.Message}");
                    return false;
                }
            }
        }

        private static CoreAiChatService RequireChatService()
        {
            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out CoreAiChatService? chatService, orchestrator: out _,
                        settings: out _) || chatService == null)
                    throw new InvalidOperationException(
                        message: "CoreAi: CoreAILifetimeScope was not found or ILlmClient is not registered. " +
                                 "Add CoreAILifetimeScope to the scene or call CoreAi.Invalidate() after changing scenes.");

                return chatService;
            }
        }

        private static AiTaskRequest ResolveActorBeforeAdmission(
            IAiOrchestrationService orchestrator,
            AiTaskRequest task)
        {
            if (task == null) throw new ArgumentNullException(paramName: nameof(task));

            IAiActorContextResolver actorContextResolver = orchestrator as IAiActorContextResolver;
            if (actorContextResolver == null)
                throw new InvalidOperationException(
                    message: "CoreAi: the orchestration service does not support actor-aware admission.");

            actorContextResolver.ResolveActorContext(task: task);
            return task;
        }

        private static IAiOrchestrationService RequireOrchestrator()
        {
            lock (SyncRoot)
            {
                if (!TryResolve(chatService: out _, orchestrator: out IAiOrchestrationService? orchestrator,
                        settings: out _) || orchestrator == null)
                    throw new InvalidOperationException(
                        message: "CoreAi: IAiOrchestrationService is not registered on CoreAILifetimeScope. " +
                                 "Ensure builder.RegisterCorePortable() runs inside Configure().");

                return orchestrator;
            }
        }

        private static bool TryResolve(
            out CoreAiChatService? chatService,
            out IAiOrchestrationService? orchestrator,
            out ICoreAISettings? settings)
        {
            chatService = null;
            orchestrator = null;
            settings = null;

            if (_orchestratorResolver != null)
            {
                try
                {
                    orchestrator = _orchestratorResolver.Invoke();
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(
                        message: $"[CoreAi] Resolve orchestrator from custom resolver failed: {ex.Message}");
                }

                chatService = _chatService;
                settings = _settings;
                _orchestrator = orchestrator;
                return chatService != null || orchestrator != null;
            }

            if (_scope == null || _scope.Container == null)
            {
                _chatService = null;
                _orchestrator = null;
                _settings = null;
                _resolvedContainer = null;
                _scope = UnityEngine.Object.FindAnyObjectByType<CoreAILifetimeScope>(
                    findObjectsInactive: FindObjectsInactive.Include);
            }

            if (_scope == null || _scope.Container == null) return false;

            if (!ReferenceEquals(objA: _resolvedContainer, objB: _scope.Container))
            {
                _chatService = null;
                _orchestrator = null;
                _settings = null;
                _resolvedContainer = _scope.Container;
            }

            try
            {
                orchestrator = (IAiOrchestrationService)_scope.Container.Resolve(type: typeof(IAiOrchestrationService));
            }
            catch (Exception ex)
            {
                LogFacadeWarning(message: $"[CoreAi] Resolve IAiOrchestrationService: {ex.Message}");
            }

            try
            {
                settings = (ICoreAISettings)_scope.Container.Resolve(type: typeof(ICoreAISettings));
            }
            catch (Exception ex)
            {
                LogFacadeWarning(message: $"[CoreAi] Resolve ICoreAISettings: {ex.Message}");
            }

            if (_chatService == null) _chatService = CoreAiChatService.TryCreateFromScope(scope: _scope);

            chatService = _chatService;
            if (orchestrator != null) _orchestrator = orchestrator;

            _settings = settings;
            return chatService != null || orchestrator != null;
        }

        private static void PublishToolCallRecord(LlmToolCallRecord record)
        {
            Action<LlmToolCallRecord>? handlers;
            lock (ToolCallSyncRoot)
            {
                handlers = OnToolCallRecord;
            }

            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                InvokeToolCallRecordHandler(handler: (Action<LlmToolCallRecord>)handler, record: record);
        }

        private static void InvokeToolCallRecordHandler(Action<LlmToolCallRecord> handler, LlmToolCallRecord record)
        {
            try
            {
                handler(obj: record);
            }
            catch (Exception ex)
            {
                LogFacadeWarning(message: $"[CoreAi] Tool-call subscriber error: {ex.Message}");
            }
        }

        private static void PublishToolCallEvent<T>(Action<T>? handlers, T evt, string eventName)
        {
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action<T>)handler).Invoke(obj: evt);
                }
                catch (Exception ex)
                {
                    LogFacadeWarning(message: $"[CoreAi] {eventName} handler error: {ex.Message}");
                }
        }

        private sealed class DisposableAction : IDisposable
        {
            private Action? _dispose;

            public DisposableAction(Action dispose)
            {
                _dispose = dispose;
            }

            public void Dispose()
            {
                Interlocked.Exchange(location1: ref _dispose, value: null)?.Invoke();
            }
        }

        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForSubsystemRegistration()
        {
            CoreAI.Threading.UnityWorkScheduler.BeginSession();
            Invalidate();

            // Invalidate() resets the CoreAIAgent facade; clear the entry-point guard it depends on
            // AND the CoreAiEvents subscriber bus from the same hook so a stale _isInitialized cannot
            // block re-init, and process-lifetime subscribers do not survive across play sessions with
            // Domain Reload disabled. Both are kept out of Invalidate() so a manual scene-change
            // Invalidate() does not clobber a live entry-point owner or persistent subscribers.
            CoreAIGameEntryPoint.ResetStaticState();
            CoreAiEvents.ClearAll();
            lock (ToolCallSyncRoot)
            {
                OnToolCallRecord = null;
                OnToolExecuted = null;
                OnToolCallStarted = null;
                OnToolCallCompleted = null;
                OnToolCallFailed = null;
                ToolCallHistory.Clear();
            }

            CoreAiBackend.ResetStaticState();
            CoreAiRoutingUi.Controller = null;
            TruncationMarker.ResetLogOnce();
        }
    }
}
