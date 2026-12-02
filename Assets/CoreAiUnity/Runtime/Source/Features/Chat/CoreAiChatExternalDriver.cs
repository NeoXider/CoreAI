using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Chat
{
    /// <summary>
    /// SendMessage-compatible bridge for driving <see cref="CoreAiChatPanel"/> from host JavaScript
    /// in a WebGL player (or from any external harness that only has string entry points).
    /// Synthetic DOM events never reach Unity 6's Input System, so browser-side automation cannot
    /// click the chat UI; this driver is the supported way to submit a prompt from page JS:
    /// <c>unityInstance.SendMessage('CoreAiChatExternalDriver', 'SubmitPrompt', 'text')</c>.
    /// The turn result is logged to the console (and the browser console in WebGL), so headless
    /// harnesses can assert on the log stream alone.
    ///
    /// The driver spawns itself ONLY when the page URL contains <c>coreai-external-driver=1</c>
    /// (WebGL) or the environment variable <c>COREAI_EXTERNAL_DRIVER=1</c> is set (other players),
    /// so shipping builds are unaffected unless explicitly opted in.
    /// </summary>
    public sealed class CoreAiChatExternalDriver : MonoBehaviour
    {
        /// <summary>Fixed GameObject name so SendMessage targeting never guesses.</summary>
        public const string DriverObjectName = "CoreAiChatExternalDriver";

        private const string LogPrefix = "[CoreAiChatExternalDriver]";

        private string _pendingSceneRequest = string.Empty;

        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoSpawnWhenOptedIn()
        {
            if (!IsOptedIn()) return;

            CoreAiChatExternalDriver existing = FindFirstObjectByType<CoreAiChatExternalDriver>();
            if (existing != null) return;

            GameObject go = new(name: DriverObjectName);
            DontDestroyOnLoad(target: go);
            go.AddComponent<CoreAiChatExternalDriver>();
            Logging.Log.Instance.Info(message: $"{LogPrefix} spawned (opt-in flag detected). " +
                                               "Submit prompts via SendMessage('" + DriverObjectName +
                                               "', 'SubmitPrompt', text).");
        }

        private static bool IsOptedIn()
        {
            string url = Application.absoluteURL ?? string.Empty;
            if (url.IndexOf(value: "coreai-external-driver=1", comparisonType: StringComparison.OrdinalIgnoreCase) >=
                0) return true;

            try
            {
                return Environment.GetEnvironmentVariable(variable: "COREAI_EXTERNAL_DRIVER") == "1";
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
        }

        /// <summary>
        /// Loads a scene that is present in this player build. The driver exists only when the
        /// external-driver opt-in flag is present, so production players expose no navigation seam.
        /// </summary>
        public void LoadScene(string scenePathOrName)
        {
            if (string.IsNullOrWhiteSpace(value: scenePathOrName))
            {
                Logging.Log.Instance.Warn(message: $"{LogPrefix} scene-load-rejected: empty scene identifier.");
                return;
            }

            if (!Application.CanStreamedLevelBeLoaded(levelName: scenePathOrName))
            {
                Logging.Log.Instance.Warn(
                    message: $"{LogPrefix} scene-load-rejected: not present in player build: {scenePathOrName}");
                return;
            }

            _pendingSceneRequest = scenePathOrName;
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            SceneManager.sceneLoaded += HandleSceneLoaded;
            Logging.Log.Instance.Info(message: $"{LogPrefix} scene-load-requested: {scenePathOrName}");
            SceneManager.LoadScene(sceneName: scenePathOrName, mode: LoadSceneMode.Single);
        }

        private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            Logging.Log.Instance.Info(
                message: $"{LogPrefix} scene-load-complete: requested={_pendingSceneRequest} " +
                         $"name={scene.name} path={scene.path} mode={mode}");
            _pendingSceneRequest = string.Empty;
        }

        /// <summary>
        /// Logs every active Graphic/Renderer whose shader reports unsupported on this device -
        /// exactly the objects the player renders as magenta. SendMessage-compatible (arg unused).
        /// </summary>
        public void DumpUnsupportedShaders(string _ = null)
        {
            int hits = 0;
            foreach (UnityEngine.UI.Graphic g in FindObjectsByType<UnityEngine.UI.Graphic>(
                         findObjectsInactive: FindObjectsInactive.Exclude, sortMode: FindObjectsSortMode.None))
            {
                Material m = g.materialForRendering;
                if (m != null && m.shader != null && !m.shader.isSupported)
                {
                    hits++;
                    Logging.Log.Instance.Warn(
                        message:
                        $"{LogPrefix} [shader-diag] UNSUPPORTED {BuildPath(t: g.transform)} mat={m.name} shader={m.shader.name}");
                }
            }

            foreach (Renderer r in FindObjectsByType<Renderer>(findObjectsInactive: FindObjectsInactive.Exclude,
                         sortMode: FindObjectsSortMode.None))
            foreach (Material m in r.sharedMaterials)
                if (m != null && m.shader != null && !m.shader.isSupported)
                {
                    hits++;
                    Logging.Log.Instance.Warn(
                        message:
                        $"{LogPrefix} [shader-diag] UNSUPPORTED {BuildPath(t: r.transform)} mat={m.name} shader={m.shader.name}");
                }

            Logging.Log.Instance.Info(message: $"{LogPrefix} [shader-diag] done, unsupported={hits}");

            static string BuildPath(Transform t)
            {
                return t.parent == null ? t.name : BuildPath(t: t.parent) + "/" + t.name;
            }
        }

        /// <summary>
        /// Retired MoonSharp WebGL "null function" diagnostic. The MoonSharp VM has been removed in favor
        /// of the managed, AOT-safe Lua-CSharp runtime (which does not exhibit the wasm-trap failure this
        /// probe was built to isolate), so this SendMessage hook is now a logged no-op. Lua execution is
        /// driven through the CoreAIMods (Lua-CSharp) stack.
        /// </summary>
        public void RunLuaDiag(string _ = null)
        {
            Logging.Log.Instance.Info(
                message: $"{LogPrefix} RunLuaDiag retired: MoonSharp removed; Lua now runs on the Lua-CSharp runtime.");
        }

        /// <summary>
        /// Switches the LLM backend at runtime via <see cref="CoreAI.CoreAiBackend"/>.
        /// SendMessage-compatible: takes one JSON string
        /// <c>{"baseUrl":"...","apiKey":"...","model":"...","maxTokens":4096,"temperature":0.7,"timeoutSeconds":120}</c>
        /// (the last three optional; providers like Groq count <c>max_tokens</c> toward per-minute
        /// token limits, so capping it per backend matters) and calls
        /// <c>CoreAiBackend.ApplyHttpApi</c>. The outcome is logged (<c>backend-applied</c> /
        /// <c>backend-failed</c>); the API key is never echoed.
        /// </summary>
        public void ApplyBackendJson(string json)
        {
            try
            {
                Newtonsoft.Json.Linq.JObject o = Newtonsoft.Json.Linq.JObject.Parse(json: json ?? "{}");
                string baseUrl = (string)o[propertyName: "baseUrl"] ?? "";
                string apiKey = (string)o[propertyName: "apiKey"] ?? "";
                string model = (string)o[propertyName: "model"] ?? "";
                float? temperature = (float?)o[propertyName: "temperature"];
                int? timeoutSeconds = (int?)o[propertyName: "timeoutSeconds"];
                int? maxTokens = (int?)o[propertyName: "maxTokens"];
                bool hotSwapped = CoreAiBackend.ApplyHttpApi(
                    baseUrl: baseUrl, apiKey: apiKey, model: model, temperature: temperature,
                    timeoutSeconds: timeoutSeconds, maxTokens: maxTokens);
                Logging.Log.Instance.Info(message: $"{LogPrefix} backend-applied: baseUrl={baseUrl} model={model} " +
                                                   $"maxTokens={(maxTokens.HasValue ? maxTokens.Value.ToString() : "keep")} " +
                                                   $"hotSwapped={hotSwapped} keyLen={apiKey.Length}");
            }
            catch (Exception ex)
            {
                Logging.Log.Instance.Warn(message: $"{LogPrefix} backend-failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Submits <paramref name="prompt"/> to the first active <see cref="CoreAiChatPanel"/> in the
        /// scene through the same turn pipeline the UI uses (streaming, tool calls, history).
        /// SendMessage-compatible: one string parameter, void return; completion is reported via logs
        /// (<c>turn-complete</c> with the assistant text, or <c>turn-failed</c>).
        /// </summary>
        public void SubmitPrompt(string prompt)
        {
            CoreAiChatPanel panel = FindFirstObjectByType<CoreAiChatPanel>();
            if (panel == null)
            {
                Logging.Log.Instance.Warn(
                    message: $"{LogPrefix} SubmitPrompt ignored: no CoreAiChatPanel in the scene.");
                return;
            }

            Logging.Log.Instance.Info(
                message: $"{LogPrefix} submitting prompt ({prompt?.Length ?? 0} chars) to '{panel.name}'.");
            SubmitAndReportAsync(panel: panel, prompt: prompt).Forget();
        }

        /// <summary>
        /// Submits a message with attachments to the first active <see cref="CoreAiChatPanel"/> through the
        /// same turn pipeline as <see cref="SubmitPrompt"/>. SendMessage-compatible: one JSON string
        /// <c>{"text":"...","images":["data:image/png;base64,..."],"files":[{"name":"notes.txt","text":"..."}]}</c>.
        /// <c>images</c> entries are data URLs (or <c>{"name":"a.png","dataUrl":"data:..."}</c>); <c>files</c>
        /// entries are text files (<c>mediaType</c> optional). The text may be blank when at least one attachment
        /// is present. A malformed request logs <c>attachments-rejected</c>; the turn result is logged with the
        /// same <c>turn-complete</c> / <c>turn-failed</c> markers as <see cref="SubmitPrompt"/>.
        /// </summary>
        public void SubmitPromptWithAttachments(string json)
        {
            if (!TryParseAttachmentRequest(json: json, request: out ExternalAttachmentRequest request,
                    error: out string error))
            {
                Logging.Log.Instance.Warn(message: $"{LogPrefix} attachments-rejected: {error}");
                return;
            }

            CoreAiChatPanel panel = FindFirstObjectByType<CoreAiChatPanel>();
            if (panel == null)
            {
                Logging.Log.Instance.Warn(
                    message: $"{LogPrefix} SubmitPromptWithAttachments ignored: no CoreAiChatPanel in the scene.");
                return;
            }

            Logging.Log.Instance.Info(
                message: $"{LogPrefix} submitting prompt ({request.Text.Length} chars) with " +
                         $"images={request.ImageCount} files={request.FileCount} to '{panel.name}'.");
            CoreAiChatExternalSubmitOptions options = new() { Attachments = request.Attachments };
            SubmitAndReportAsync(panel: panel, prompt: request.Text, options: options).Forget();
        }

        /// <summary>Parsed <see cref="SubmitPromptWithAttachments"/> payload.</summary>
        internal sealed class ExternalAttachmentRequest
        {
            /// <summary>Message text; empty for an attachment-only message.</summary>
            public string Text { get; set; } = string.Empty;

            /// <summary>Images first (in request order), then text files (in request order).</summary>
            public IReadOnlyList<AiAttachment> Attachments { get; set; } = Array.Empty<AiAttachment>();

            /// <summary>Number of image attachments.</summary>
            public int ImageCount { get; set; }

            /// <summary>Number of text-file attachments.</summary>
            public int FileCount { get; set; }
        }

        /// <summary>
        /// Parses the <see cref="SubmitPromptWithAttachments"/> JSON. Pure (no scene access) so it is testable in
        /// EditMode. Returns false with a short reason for malformed JSON, a non-image data URL in
        /// <c>images</c>, a file without text, or a request that carries neither text nor attachments.
        /// </summary>
        internal static bool TryParseAttachmentRequest(
            string json, out ExternalAttachmentRequest request, out string error)
        {
            request = null;
            error = null;
            Newtonsoft.Json.Linq.JObject root;
            try
            {
                root = Newtonsoft.Json.Linq.JObject.Parse(json: string.IsNullOrWhiteSpace(value: json) ? "{}" : json);
            }
            catch (Exception ex)
            {
                error = $"invalid JSON ({ex.GetType().Name})";
                return false;
            }

            List<AiAttachment> attachments = new();
            int images = 0;
            if (root[propertyName: "images"] is Newtonsoft.Json.Linq.JArray imageArray)
                foreach (Newtonsoft.Json.Linq.JToken token in imageArray)
                {
                    string dataUrl;
                    string name;
                    if (token.Type == Newtonsoft.Json.Linq.JTokenType.String)
                    {
                        dataUrl = (string)token;
                        name = string.Empty;
                    }
                    else if (token is Newtonsoft.Json.Linq.JObject imageObject)
                    {
                        dataUrl = (string)imageObject[propertyName: "dataUrl"];
                        name = (string)imageObject[propertyName: "name"] ?? string.Empty;
                    }
                    else
                    {
                        error = $"images[{images}] must be a data URL string or an object with dataUrl";
                        return false;
                    }

                    if (!AiAttachment.TryFromDataUrl(dataUrl: dataUrl, attachment: out AiAttachment image,
                            fileName: name) ||
                        image.Category != AiAttachmentCategory.Image)
                    {
                        error = $"images[{images}] is not a base64 image data URL";
                        return false;
                    }

                    if (string.IsNullOrEmpty(value: name))
                        // WHY: the user bubble and history describe attachments by file name; a stable
                        // generated name keeps the transcript readable for an unnamed canvas image.
                        image = AiAttachment.FromDataUrl(
                            dataUrl: dataUrl,
                            fileName: $"image-{images + 1}{ExtensionFor(mediaType: image.ResolvedMediaType)}");

                    attachments.Add(item: image);
                    images++;
                }

            int files = 0;
            if (root[propertyName: "files"] is Newtonsoft.Json.Linq.JArray fileArray)
                foreach (Newtonsoft.Json.Linq.JToken token in fileArray)
                {
                    if (token is not Newtonsoft.Json.Linq.JObject fileObject ||
                        fileObject[propertyName: "text"]?.Type != Newtonsoft.Json.Linq.JTokenType.String)
                    {
                        error = $"files[{files}] must be an object with a string text";
                        return false;
                    }

                    string name = (string)fileObject[propertyName: "name"];
                    if (string.IsNullOrWhiteSpace(value: name)) name = $"file-{files + 1}.txt";

                    try
                    {
                        attachments.Add(item: AiAttachment.FromText(
                            fileName: name, text: (string)fileObject[propertyName: "text"],
                            mediaType: (string)fileObject[propertyName: "mediaType"] ?? string.Empty));
                    }
                    catch (ArgumentException ex)
                    {
                        error = $"files[{files}]: {ex.Message}";
                        return false;
                    }

                    files++;
                }

            string text = (string)root[propertyName: "text"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(value: text) && attachments.Count == 0)
            {
                error = "neither text nor attachments";
                return false;
            }

            request = new ExternalAttachmentRequest
            {
                Text = text,
                Attachments = attachments,
                ImageCount = images,
                FileCount = files
            };
            return true;

            static string ExtensionFor(string mediaType)
            {
                switch (mediaType)
                {
                    case "image/jpeg":
                        return ".jpg";
                    case "image/webp":
                        return ".webp";
                    case "image/gif":
                        return ".gif";
                    default:
                        return ".png";
                }
            }
        }

        private static async Task SubmitAndReportAsync(
            CoreAiChatPanel panel, string prompt, CoreAiChatExternalSubmitOptions options = null)
        {
            try
            {
                string response = await panel.SubmitMessageFromExternalAsync(messageText: prompt, options: options);
                if (response == null)
                    Logging.Log.Instance.Warn(
                        message: $"{LogPrefix} turn-failed: panel busy, canceled, or empty input.");
                else
                    Logging.Log.Instance.Info(
                        message: $"{LogPrefix} turn-complete ({response.Length} chars): {response}");
            }
            catch (Exception ex)
            {
                Logging.Log.Instance.Warn(message: $"{LogPrefix} turn-failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    internal static class CoreAiChatExternalDriverTaskExtensions
    {
        /// <summary>Fire-and-forget with observed exceptions (avoids unobserved-task noise).</summary>
        public static void Forget(this Task task)
        {
            task.ContinueWith(
                t => Logging.Log.Instance.Warn(
                    message:
                    $"[CoreAiChatExternalDriver] unobserved failure: {t.Exception?.GetBaseException().Message}"),
                continuationOptions: TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
