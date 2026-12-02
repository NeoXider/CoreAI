using System;
using System.Collections.Generic;
using System.Net;
using CoreAI.Infrastructure.Llm;

namespace CoreAI.Ai
{
    /// <summary>
    /// A starting point for a new endpoint draft: where a provider's server lives, how it speaks, whether it needs a
    /// key and a short hint for the player. A template is data; it holds no credentials and no prices.
    /// </summary>
    public sealed class LlmProviderTemplate
    {
        /// <summary>Creates a template. <paramref name="id"/> and <paramref name="displayName"/> are required.</summary>
        public LlmProviderTemplate(string id, string displayName, string baseUrl,
            LlmEndpointKind kind = LlmEndpointKind.HttpOpenAi,
            LlmReasoningDialect dialect = LlmReasoningDialect.Auto,
            bool requiresApiKey = true,
            string defaultModel = "",
            string hint = "",
            LlmReasoningEffort defaultEffort = LlmReasoningEffort.Default,
            LlmApiSurface declaredApiSurface = LlmApiSurface.Auto)
        {
            if (string.IsNullOrWhiteSpace(value: id))
                throw new ArgumentException(message: "A provider template needs an id.", paramName: nameof(id));
            if (string.IsNullOrWhiteSpace(value: displayName))
                throw new ArgumentException(message: "A provider template needs a display name.",
                    paramName: nameof(displayName));

            Id = id.Trim();
            DisplayName = displayName.Trim();
            BaseUrl = (baseUrl ?? "").Trim();
            Kind = kind;
            Dialect = dialect;
            RequiresApiKey = requiresApiKey;
            DefaultModel = (defaultModel ?? "").Trim();
            Hint = hint ?? "";
            DefaultEffort = defaultEffort;
            DeclaredApiSurface = declaredApiSurface;
        }

        /// <summary>Stable id a host uses to replace or remove this template.</summary>
        public string Id { get; }

        /// <summary>Name shown in the template picker and used as the draft endpoint's name.</summary>
        public string DisplayName { get; }

        /// <summary>Base URL of the provider's OpenAI-compatible API; empty for a custom server.</summary>
        public string BaseUrl { get; }

        public LlmEndpointKind Kind { get; }

        /// <summary>Reasoning wire format; <see cref="LlmReasoningDialect.Auto"/> lets the host infer it.</summary>
        public LlmReasoningDialect Dialect { get; }

        /// <summary>Whether the provider rejects requests without an API key.</summary>
        public bool RequiresApiKey { get; }

        /// <summary>Optional model id put in the draft; empty leaves the choice to model discovery.</summary>
        public string DefaultModel { get; }

        /// <summary>One or two sentences for the player: where to get a key, what to start first.</summary>
        public string Hint { get; }

        public LlmReasoningEffort DefaultEffort { get; }
        public LlmApiSurface DeclaredApiSurface { get; }

        /// <summary>A fresh, unsaved endpoint descriptor filled from this template; the id is left for the caller.</summary>
        public LlmEndpointDescriptor CreateDraft()
        {
            return new LlmEndpointDescriptor
            {
                DisplayName = DisplayName,
                Kind = Kind,
                BaseUrl = BaseUrl,
                Model = DefaultModel,
                ReasoningDialect = Dialect,
                ReasoningEffort = DefaultEffort,
                DeclaredApiSurface = DeclaredApiSurface,
                Active = true
            };
        }
    }

    /// <summary>
    /// The provider templates a UI offers for new endpoints. A host adds, replaces or removes entries at runtime and
    /// listeners refresh on <see cref="Changed"/>; the built-in list is one preset, not a requirement.
    /// </summary>
    public sealed class LlmProviderTemplateCatalog
    {
        private readonly object _gate = new();
        private readonly List<LlmProviderTemplate> _templates = new();

        /// <summary>Creates a catalog holding <see cref="BuiltIn"/>, or the given templates when supplied.</summary>
        public LlmProviderTemplateCatalog(IEnumerable<LlmProviderTemplate> templates = null)
        {
            foreach (LlmProviderTemplate template in templates ?? BuiltIn) AddOrReplaceUnlocked(template: template);
        }

        /// <summary>Raised after any change, outside the catalog lock.</summary>
        public event Action Changed;

        /// <summary>A snapshot of the templates in display order.</summary>
        public IReadOnlyList<LlmProviderTemplate> Templates
        {
            get
            {
                lock (_gate)
                {
                    return _templates.ToArray();
                }
            }
        }

        /// <summary>Adds a template, or replaces the one with the same id in place.</summary>
        public void AddOrReplace(LlmProviderTemplate template)
        {
            if (template == null) throw new ArgumentNullException(paramName: nameof(template));

            lock (_gate)
            {
                AddOrReplaceUnlocked(template: template);
            }

            Changed?.Invoke();
        }

        /// <summary>Removes the template with this id; false when there is none.</summary>
        public bool Remove(string id)
        {
            bool removed;
            lock (_gate)
            {
                removed = _templates.RemoveAll(match: t =>
                    string.Equals(a: t.Id, b: id?.Trim(), comparisonType: StringComparison.Ordinal)) > 0;
            }

            if (removed) Changed?.Invoke();
            return removed;
        }

        /// <summary>Replaces the whole list; null or empty leaves the catalog empty.</summary>
        public void ReplaceAll(IEnumerable<LlmProviderTemplate> templates)
        {
            lock (_gate)
            {
                _templates.Clear();
                foreach (LlmProviderTemplate template in templates ?? Array.Empty<LlmProviderTemplate>())
                    if (template != null)
                        AddOrReplaceUnlocked(template: template);
            }

            Changed?.Invoke();
        }

        /// <summary>Restores <see cref="BuiltIn"/>.</summary>
        public void ResetToBuiltIn()
        {
            ReplaceAll(templates: BuiltIn);
        }

        /// <summary>Finds a template by id, then by display name (both ordinal, ignoring case).</summary>
        public bool TryGet(string idOrName, out LlmProviderTemplate template)
        {
            template = null;
            if (string.IsNullOrWhiteSpace(value: idOrName)) return false;

            string key = idOrName.Trim();
            lock (_gate)
            {
                template = _templates.Find(match: t =>
                               string.Equals(a: t.Id, b: key, comparisonType: StringComparison.OrdinalIgnoreCase)) ??
                           _templates.Find(match: t => string.Equals(a: t.DisplayName, b: key,
                               comparisonType: StringComparison.OrdinalIgnoreCase));
            }

            return template != null;
        }

        /// <summary>
        /// The template whose base URL has the same host and port as <paramref name="baseUrl"/>, or null. A UI uses
        /// it to tell whether a saved endpoint's provider needs a key.
        /// </summary>
        public LlmProviderTemplate FindForBaseUrl(string baseUrl)
        {
            if (!TryAuthority(baseUrl: baseUrl, authority: out string authority)) return null;

            lock (_gate)
            {
                foreach (LlmProviderTemplate template in _templates)
                    if (TryAuthority(baseUrl: template.BaseUrl, authority: out string candidate) &&
                        string.Equals(a: candidate, b: authority, comparisonType: StringComparison.OrdinalIgnoreCase))
                        return template;
            }

            return null;
        }

        /// <summary>
        /// Whether a server at <paramref name="baseUrl"/> needs an API key: false for a loopback or private-network
        /// address, the matching template's answer otherwise, and false when nothing is known.
        /// </summary>
        public bool RequiresApiKey(string baseUrl)
        {
            if (IsLocalAddress(baseUrl: baseUrl)) return false;

            return FindForBaseUrl(baseUrl: baseUrl)?.RequiresApiKey ?? false;
        }

        /// <summary>True for loopback, link-local and private-network hosts (a server on this machine or the LAN).</summary>
        public static bool IsLocalAddress(string baseUrl)
        {
            if (!Uri.TryCreate(uriString: (baseUrl ?? "").Trim(), uriKind: UriKind.Absolute, result: out Uri uri))
                return false;

            string host = uri.Host.Trim(trimChars: new[] { '[', ']' });
            if (uri.IsLoopback || string.Equals(a: host, b: "localhost", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(value: ".local", comparisonType: StringComparison.OrdinalIgnoreCase))
                return true;

            if (!IPAddress.TryParse(ipString: host, address: out IPAddress address)) return false;

            if (IPAddress.IsLoopback(address: address)) return true;

            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length == 4)
                return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                       (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254);

            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (bytes.Length == 16 && (bytes[0] & 0xFE) == 0xFC);
        }

        /// <summary>The preset CoreAI ships. Model ids are suggestions only; discovery lists what the server offers.</summary>
        public static IReadOnlyList<LlmProviderTemplate> BuiltIn { get; } = Array.AsReadOnly(array: new[]
        {
            new LlmProviderTemplate(id: "openai", displayName: "OpenAI", baseUrl: OpenAiHttpConstants.DefaultApiBaseUrl,
                declaredApiSurface: LlmApiSurface.Responses, dialect: LlmReasoningDialect.OpenAi, defaultModel: "gpt-6-luna",
                hint: "Create an API key in your OpenAI account and paste it below. Fetch models lists what the key may use.",
                defaultEffort: LlmReasoningEffort.Medium),
            new LlmProviderTemplate(id: "anthropic", displayName: "Anthropic", baseUrl: "https://api.anthropic.com/v1",
                declaredApiSurface: LlmApiSurface.AnthropicMessages, dialect: LlmReasoningDialect.AnthropicCompat, defaultModel: "claude-sonnet-5-5",
                hint: "Create an API key in the Anthropic console and paste it below.",
                defaultEffort: LlmReasoningEffort.Medium),
            new LlmProviderTemplate(id: "openrouter", displayName: "OpenRouter", baseUrl: "https://openrouter.ai/api/v1",
                dialect: LlmReasoningDialect.OpenRouter,
                hint: "One OpenRouter key reaches many providers' models. Fetch models, then type in the filter to find one."),
            new LlmProviderTemplate(id: "deepseek", displayName: "DeepSeek", baseUrl: "https://api.deepseek.com",
                dialect: LlmReasoningDialect.PassthroughEffort, defaultModel: "deepseek-flash",
                hint: "Create an API key on the DeepSeek platform and paste it below.",
                defaultEffort: LlmReasoningEffort.Medium),
            new LlmProviderTemplate(id: "groq", displayName: "Groq", baseUrl: "https://api.groq.com/openai/v1",
                dialect: LlmReasoningDialect.PassthroughEffort,
                hint: "Create an API key in the Groq console, paste it below and fetch the models it serves."),
            new LlmProviderTemplate(id: "kimi", displayName: "Kimi", baseUrl: "https://api.moonshot.ai/v1",
                dialect: LlmReasoningDialect.PassthroughEffort, defaultModel: "kimi-k3.1-pro",
                hint: "Create an API key on the Moonshot platform and paste it below.",
                defaultEffort: LlmReasoningEffort.Low),
            new LlmProviderTemplate(id: "gemini", displayName: "Gemini",
                baseUrl: "https://generativelanguage.googleapis.com/v1beta/openai",
                dialect: LlmReasoningDialect.GeminiCompat, defaultModel: "gemini-4-hydrogen",
                hint: "Create an API key in Google AI Studio and paste it below.",
                defaultEffort: LlmReasoningEffort.Medium),
            new LlmProviderTemplate(id: "lmstudio", displayName: "LM Studio (local)", baseUrl: "http://127.0.0.1:1234/v1",
                requiresApiKey: false,
                hint: "Start the local server in LM Studio and load a model. No key is needed. A browser build reaches it only when the server allows CORS."),
            new LlmProviderTemplate(id: "llamacpp", displayName: "llama.cpp server (local)",
                baseUrl: "http://127.0.0.1:8080/v1", dialect: LlmReasoningDialect.LlamaCpp, requiresApiKey: false,
                hint: "Start llama-server with a model (add --jinja for tool calls). No key is needed unless the server was started with --api-key."),
            new LlmProviderTemplate(id: "ollama", displayName: "Ollama (local)", baseUrl: "http://127.0.0.1:11434/v1",
                requiresApiKey: false,
                hint: "Start Ollama and pull a model. No key is needed. A browser build needs OLLAMA_ORIGINS to allow this page."),
            new LlmProviderTemplate(id: "custom", displayName: "Custom OpenAI-compatible", baseUrl: "",
                requiresApiKey: false,
                hint: "Any server that speaks the OpenAI chat completions API. Enter its base URL (usually ending in /v1) and a key if it asks for one.")
        });

        private void AddOrReplaceUnlocked(LlmProviderTemplate template)
        {
            if (template == null) return;

            int index = _templates.FindIndex(match: t =>
                string.Equals(a: t.Id, b: template.Id, comparisonType: StringComparison.Ordinal));
            if (index >= 0) _templates[index: index] = template;
            else _templates.Add(item: template);
        }

        private static bool TryAuthority(string baseUrl, out string authority)
        {
            authority = "";
            if (!Uri.TryCreate(uriString: (baseUrl ?? "").Trim(), uriKind: UriKind.Absolute, result: out Uri uri))
                return false;

            authority = uri.Authority;
            return authority.Length > 0;
        }
    }
}
