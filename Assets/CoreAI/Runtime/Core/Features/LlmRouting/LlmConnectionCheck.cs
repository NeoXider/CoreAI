using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>One HTTP request a connection check sends.</summary>
    public sealed class LlmConnectionHttpRequest
    {
        /// <summary>"GET" or "POST".</summary>
        public string Method { get; set; } = "GET";

        /// <summary>Absolute URL of the request.</summary>
        public string Url { get; set; } = "";

        /// <summary>Sent as a Bearer token when not empty and Headers supplies no Authorization or x-api-key.</summary>
        public string ApiKey { get; set; } = "";

        /// <summary>Portable HTTP headers, applied after transport defaults; null means no explicit headers.</summary>
        public IDictionary<string, string> Headers { get; set; } =
            new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase);

        /// <summary>JSON body of a POST; null for a GET.</summary>
        public string JsonBody { get; set; }

        /// <summary>Seconds the request may take before it counts as timed out.</summary>
        public int TimeoutSeconds { get; set; } = 10;
    }

    /// <summary>What a request brought back: an HTTP status and body, or no HTTP answer at all.</summary>
    public sealed class LlmConnectionHttpResponse
    {
        /// <summary>HTTP status; 0 when no HTTP answer could be read (network error, refused, blocked by a browser).</summary>
        public int StatusCode { get; set; }

        /// <summary>Response body as text; empty when there is none.</summary>
        public string Body { get; set; } = "";

        /// <summary>The transport's own words when there is no HTTP status; empty otherwise.</summary>
        public string TransportError { get; set; } = "";

        /// <summary>True when the request ran out of its time.</summary>
        public bool TimedOut { get; set; }
    }

    /// <summary>
    /// The HTTP a connection check sends through. The host supplies one that works on its platform: a browser
    /// player has no sockets, so Unity's adapter goes through <c>UnityWebRequest</c>. An implementation returns
    /// HTTP errors as a status, never as an exception; it may throw <see cref="OperationCanceledException"/> when
    /// the caller cancels.
    /// </summary>
    public interface ILlmConnectionHttp
    {
        /// <summary>Sends <paramref name="request"/> and reports what came back.</summary>
        Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request,
            CancellationToken cancellationToken);
    }

    /// <summary>Why a connection check failed, as a player would act on it.</summary>
    public enum LlmConnectionProblem
    {
        /// <summary>The check passed.</summary>
        None = 0,

        /// <summary>No server address was entered.</summary>
        MissingAddress = 1,

        /// <summary>The address is not an http:// or https:// web address.</summary>
        InvalidAddress = 2,

        /// <summary>An https page may not call an http:// address (the browser's mixed-content rule).</summary>
        MixedContent = 3,

        /// <summary>Nothing answered: no server there, a wrong port, or the connection was refused.</summary>
        Unreachable = 4,

        /// <summary>The host name could not be found.</summary>
        HostNotFound = 5,

        /// <summary>In a browser: no server there, or it does not allow calls from a web page (CORS).</summary>
        BrowserBlockedOrUnreachable = 6,

        /// <summary>The server did not answer in time.</summary>
        Timeout = 7,

        /// <summary>The server wants an API key and none was entered.</summary>
        KeyRequired = 8,

        /// <summary>The server refused the API key that was entered.</summary>
        KeyRefused = 9,

        /// <summary>No model name was entered and the server offers several.</summary>
        ModelMissing = 10,

        /// <summary>The server does not have the model that was entered.</summary>
        ModelNotFound = 11,

        /// <summary>Something answered, but not as an OpenAI-compatible API.</summary>
        NotOpenAiCompatible = 12,

        /// <summary>The server is busy or the key ran out of requests (HTTP 429).</summary>
        ServerBusy = 13,

        /// <summary>The server failed or refused the request for another reason.</summary>
        ServerError = 14
    }

    /// <summary>What a connection check is asked to test.</summary>
    public sealed class LlmConnectionCheckRequest
    {
        /// <summary>OpenAI-compatible base URL, usually ending in <c>/v1</c>.</summary>
        public string BaseUrl { get; set; } = "";

        /// <summary>Optional API key; a local server usually needs none.</summary>
        public string ApiKey { get; set; } = "";

        /// <summary>Model name; empty lets the check pick the server's only model.</summary>
        public string Model { get; set; } = "";

        /// <summary>True when the check runs in a web page, where CORS and mixed content apply.</summary>
        public bool InBrowser { get; set; }

        public LlmApiSurface ApiSurface { get; set; }
        public LlmApiSurface DeclaredApiSurface { get; set; }
        internal Func<string, string, LlmApiSurface, int?, string> BuildProbeBody { get; set; }

        /// <summary>Address of the page the player runs in (only read in a browser).</summary>
        public string PageUrl { get; set; } = "";

        /// <summary>Seconds the model list may take.</summary>
        public int ModelsTimeoutSeconds { get; set; } = 10;

        /// <summary>Seconds the one test completion may take (a model can take that long to load).</summary>
        public int CompletionTimeoutSeconds { get; set; } = 45;
    }

    /// <summary>The outcome of a connection check, with one sentence a player can act on.</summary>
    public sealed class LlmConnectionCheckResult
    {
        /// <summary>True when the server answered a test completion for the model.</summary>
        public bool Ok { get; set; }

        /// <summary>Why it failed; <see cref="LlmConnectionProblem.None"/> when <see cref="Ok"/>.</summary>
        public LlmConnectionProblem Problem { get; set; }

        /// <summary>What happened, in words a player understands.</summary>
        public string Message { get; set; } = "";

        /// <summary>The base URL that was tested, without a trailing slash or a pasted route.</summary>
        public string BaseUrl { get; set; } = "";

        /// <summary>The model to use: the one entered, or the server's only model when none was entered.</summary>
        public string Model { get; set; } = "";

        /// <summary>The model the server said answered; empty when it did not say.</summary>
        public string AnsweredModel { get; set; } = "";

        /// <summary>Models the server listed; empty when it lists none or has no model list.</summary>
        public IReadOnlyList<string> Models { get; set; } = Array.Empty<string>();

        /// <summary>HTTP status of the request that decided the outcome; 0 when nothing answered.</summary>
        public int StatusCode { get; set; }

        /// <summary>Milliseconds the test completion took; 0 when none ran.</summary>
        public double LatencyMs { get; set; }

        /// <summary>True when anything at the address answered over HTTP (the model list or the test completion).</summary>
        public bool ServerReachable { get; set; }

        /// <summary>True when the server answered and refused neither request for the key (401 or 403).</summary>
        public bool KeyAccepted { get; set; }

        /// <summary>True when the model itself answered the test completion; the same as <see cref="Ok"/>.</summary>
        public bool ModelAnswered => Ok;

        /// <summary>In-memory evidence of the exact request that answered.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public LlmConnectionVerification Verification { get; internal set; }

        /// <summary>The seconds the step that timed out was given; 0 unless <see cref="Problem"/> is a timeout.</summary>
        public int TimedOutAfterSeconds { get; set; }
    }

    /// <summary>Evidence from a successful Test connection. Contains no serializable credential data.</summary>
    public sealed class LlmConnectionVerification
    {
        private readonly string _address;
        private readonly string _model;
        private readonly string _credentialFingerprint;
        public LlmApiSurface Surface { get; }
        public DateTimeOffset VerifiedAtUtc { get; }

        internal LlmConnectionVerification(string address, string model, string key, LlmApiSurface surface)
        {
            _address = address;
            _model = model;
            _credentialFingerprint = CoreAI.Audit.AuditHash.Compute(input: key);
            Surface = surface;
            VerifiedAtUtc = DateTimeOffset.UtcNow;
        }

        internal bool Matches(string baseUrl, string model, string key, LlmApiSurface surface) =>
            Surface == surface && _model == (model ?? "").Trim() &&
            _credentialFingerprint == CoreAI.Audit.AuditHash.Compute(input: (key ?? "").Trim()) &&
            _address == OpenAiHttpSurface.For(surface: surface).NormalizeBaseUrl(
                baseUrl: LlmConnectionCheck.NormalizeBaseUrl(baseUrl: baseUrl));
    }

    /// <summary>Result of listing a server's models.</summary>
    public sealed class LlmModelListing
    {
        /// <summary>True when the server returned a model list with at least one model.</summary>
        public bool Ok { get; set; }

        /// <summary>The model ids in server order, without duplicates.</summary>
        public IReadOnlyList<string> Models { get; set; } = Array.Empty<string>();

        /// <summary>The advertised default, when present and listed by the server.</summary>
        public string PreferredModel { get; set; } = "";

        /// <summary>Why the list is empty or missing, in a player's words; empty when <see cref="Ok"/>.</summary>
        public string Message { get; set; } = "";

        /// <summary>Why it failed; <see cref="LlmConnectionProblem.None"/> when <see cref="Ok"/>.</summary>
        public LlmConnectionProblem Problem { get; set; }
    }

    /// <summary>
    /// Tests an OpenAI-compatible server the way a player needs it tested: is there a server at the address, does
    /// it take the key, does it have the model, and does the model answer. It lists the models
    /// (<c>GET {base}/models</c>) and sends one tiny completion (<c>POST {base}/chat/completions</c>), and turns
    /// every failure into one sentence that says what to do: unreachable, a host not found, a browser refusing the
    /// call (CORS) or an https page calling http (mixed content), a missing or refused key, a model the server does
    /// not have, a timeout, or an address that is not an OpenAI-compatible API. Engine-free: the HTTP is a port.
    /// </summary>
    /// <remarks>
    /// WHY the completion decides and not the model list: a llama.cpp server lists only its loaded file but answers
    /// for any model name, so a name missing from the list is reported only when the completion fails too.
    /// </remarks>
    public static class LlmConnectionCheck
    {
        /// <summary>How many model names a message lists before it says how many more there are.</summary>
        public const int MaxModelsNamed = 8;

        /// <summary>The prompt of the test completion.</summary>
        public const string ProbePrompt = "Reply with the single word: ok";

        private const int ProbeMaxTokens = 16;
        private const int MaxBodyExcerpt = 160;

        /// <summary>
        /// Runs the check and reports three facts besides the verdict: <see cref="LlmConnectionCheckResult.ServerReachable"/>,
        /// <see cref="LlmConnectionCheckResult.KeyAccepted"/> and <see cref="LlmConnectionCheckResult.ModelAnswered"/>
        /// (with <see cref="LlmConnectionCheckResult.LatencyMs"/>). Never throws for a server problem; throws only when
        /// the caller cancels.
        /// </summary>
        public static async Task<LlmConnectionCheckResult> RunAsync(
            LlmConnectionCheckRequest request,
            ILlmConnectionHttp http,
            CancellationToken cancellationToken = default)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            if (http == null) throw new ArgumentNullException(paramName: nameof(http));

            CheckFacts facts = new();
            LlmConnectionCheckResult result =
                await RunStepsAsync(request: request, http: http, facts: facts, cancellationToken: cancellationToken);
            result.ServerReachable = facts.Reachable;
            result.KeyAccepted = facts.Reachable && facts.KeyAccepted;
            return result;
        }

        /// <summary>What the requests of one check showed about the server and the key.</summary>
        private sealed class CheckFacts
        {
            public bool Reachable;
            public bool KeyAccepted;

            public void Saw(int status)
            {
                if (status == 0) return;

                Reachable = true;
                KeyAccepted = status != 401 && status != 403;
            }
        }

        private static async Task<LlmConnectionCheckResult> RunStepsAsync(
            LlmConnectionCheckRequest request,
            ILlmConnectionHttp http,
            CheckFacts facts,
            CancellationToken cancellationToken)
        {

            string baseUrl = NormalizeBaseUrl(baseUrl: request.BaseUrl);
            string model = (request.Model ?? "").Trim();
            string key = (request.ApiKey ?? "").Trim();
            if (!TryValidateBaseUrl(baseUrl: baseUrl, uri: out Uri target,
                    problem: out LlmConnectionProblem addressProblem,
                    message: out string addressMessage))
                return Fail(problem: addressProblem, message: addressMessage, baseUrl: baseUrl, model: model,
                    status: 0);

            if (request.InBrowser && IsMixedContent(pageUrl: request.PageUrl, target: target))
                return Fail(problem: LlmConnectionProblem.MixedContent,
                    message:
                    "This page is served over https, and the browser does not let it call the http:// address " +
                    baseUrl
                    + " (mixed content). Give the server an https address, or open the game from an http:// page "
                    + "such as http://localhost.", baseUrl: baseUrl, model: model, status: 0);

            LlmApiSurface surface = OpenAiApiSurfaceResolver.Resolve(setting: request.ApiSurface,
                apiBaseUrl: baseUrl, model: model, declaredSurface: request.DeclaredApiSurface);
            OpenAiHttpSurface protocol = OpenAiHttpSurface.For(surface: surface);
            baseUrl = protocol.NormalizeBaseUrl(baseUrl: baseUrl);
            int listedStatus = 0;
            List<string> models = new();
            bool listReadable = false;
            if (protocol.ProbeMode(requested: LlmEndpointReadinessMode.ModelsThenCompletions, model: model) !=
                LlmEndpointReadinessMode.CompletionsOnly)
            {
                LlmConnectionHttpResponse listed = await SendQuietlyAsync(http: http,
                    request: CreateModelsRequest(baseUrl: baseUrl, key: key,
                        timeoutSeconds: Math.Max(val1: 1, val2: request.ModelsTimeoutSeconds),
                        protocol: request.ApiSurface == LlmApiSurface.Auto && request.DeclaredApiSurface == LlmApiSurface.Auto
                            ? null : protocol, inBrowser: request.InBrowser),
                    cancellationToken: cancellationToken);

                listedStatus = listed.StatusCode;
                facts.Saw(status: listedStatus);
                if (listedStatus == 0)
                    return FailNoAnswer(response: listed, request: request, baseUrl: baseUrl, model: model,
                        seconds: Math.Max(val1: 1, val2: request.ModelsTimeoutSeconds), completion: false);

                if (listedStatus is >= 200 and < 300)
                    listReadable = TryParseModelIds(json: listed.Body, ids: out models);
                else if (IsStopStatus(status: listedStatus))
                    return FailStatus(response: listed, key: key, baseUrl: baseUrl, model: model, route: "models",
                        models: models);
            }

            if (model.Length == 0)
            {
                if (listReadable && models.Count == 1)
                {
                    model = models[index: 0];
                }
                else
                {
                    LlmConnectionCheckResult missing = Fail(problem: LlmConnectionProblem.ModelMissing,
                        message: models.Count > 1
                            ? "Choose a model: the server offers " + NameModels(models: models) + "."
                            : "Enter the name of the model to use.",
                        baseUrl: baseUrl, model: model, status: listedStatus);
                    missing.Models = models;
                    return missing;
                }
            }

            string route = protocol.CompletionRoute;
            Stopwatch watch = Stopwatch.StartNew();
            LlmConnectionHttpResponse answered = await SendCompletionAsync(http: http, baseUrl: baseUrl, key: key,
                model: model, protocol: protocol, inBrowser: request.InBrowser,
                surface: surface, buildProbeBody: request.BuildProbeBody,
                timeoutSeconds: Math.Max(val1: 1, val2: request.CompletionTimeoutSeconds), capTokens: true,
                cancellationToken: cancellationToken);
            if (surface == LlmApiSurface.ChatCompletions && answered.StatusCode == 400 &&
                Mentions(body: answered.Body, word: "max_tokens"))
                // WHY a second try: newer OpenAI models refuse max_tokens; the cap only keeps a local model brief.
                answered = await SendCompletionAsync(http: http, baseUrl: baseUrl, key: key, model: model,
                    protocol: protocol, inBrowser: request.InBrowser,
                    surface: surface, buildProbeBody: request.BuildProbeBody,
                    timeoutSeconds: Math.Max(val1: 1, val2: request.CompletionTimeoutSeconds), capTokens: false,
                    cancellationToken: cancellationToken);

            watch.Stop();
            facts.Saw(status: answered.StatusCode);
            if (answered.StatusCode == 0)
            {
                LlmConnectionCheckResult silent = FailNoAnswer(response: answered, request: request, baseUrl: baseUrl,
                    model: model,
                    seconds: Math.Max(val1: 1, val2: request.CompletionTimeoutSeconds), completion: true);
                silent.Models = models;
                return silent;
            }

            if (answered.StatusCode is >= 200 and < 300)
            {
                if (!TryReadCompletion(body: answered.Body, surface: surface, answeredModel: out string answeredModel))
                {
                    LlmConnectionCheckResult odd = Fail(problem: LlmConnectionProblem.NotOpenAiCompatible,
                        message: "Something answered at " + RouteUrl(baseUrl: baseUrl, route: route)
                                                          + ", but not as an OpenAI-compatible chat API." +
                                                          V1Hint(target: target),
                        baseUrl: baseUrl, model: model,
                        status: answered.StatusCode);
                    odd.Models = models;
                    return odd;
                }

                string shown = answeredModel.Length > 0 ? answeredModel : model;
                return new LlmConnectionCheckResult
                {
                    Ok = true,
                    Problem = LlmConnectionProblem.None,
                    Message = string.Format(provider: CultureInfo.InvariantCulture,
                        format: "Connected: {0} answered in {1:0} ms.",
                        arg0: Quote(value: shown), arg1: watch.Elapsed.TotalMilliseconds),
                    BaseUrl = baseUrl,
                    Model = model,
                    AnsweredModel = answeredModel,
                    Models = models,
                    StatusCode = answered.StatusCode,
                    LatencyMs = watch.Elapsed.TotalMilliseconds,
                    Verification = new LlmConnectionVerification(address: baseUrl, model: model, key: key, surface: surface)
                };
            }

            bool listedButMissing = listReadable && models.Count > 0 && !models.Contains(item: model);
            LlmConnectionCheckResult failed = FailStatus(response: answered, key: key, baseUrl: baseUrl, model: model,
                route: route, models: models);
            if (listedButMissing && failed.Problem is LlmConnectionProblem.ServerError
                    or LlmConnectionProblem.NotOpenAiCompatible)
            {
                failed.Problem = LlmConnectionProblem.ModelNotFound;
                failed.Message = "The server has no model " + Quote(value: model) + ". It offers " +
                                 NameModels(models: models) + ".";
            }

            failed.Models = models;
            return failed;
        }

        /// <summary>
        /// A few words for a badge beside the Test connection button: <c>Answered in 0.6 s by m</c> when the model
        /// answered, otherwise <c>No reply: </c> and the reason (<c>401 wrong key</c>, <c>cannot reach the server</c>,
        /// <c>model not found</c>), or <c>Timed out after 45 s</c>. <see cref="LlmConnectionCheckResult.Message"/> keeps
        /// the full explanation.
        /// </summary>
        public static string ShortVerdict(LlmConnectionCheckResult result)
        {
            if (result == null) return "";

            if (result.Ok)
            {
                double seconds = result.LatencyMs / 1000d;
                string model = string.IsNullOrWhiteSpace(value: result.AnsweredModel)
                    ? result.Model
                    : result.AnsweredModel;
                return "Answered in " + seconds.ToString(format: seconds < 10d ? "0.0" : "0",
                           provider: CultureInfo.InvariantCulture) + " s" +
                       (string.IsNullOrWhiteSpace(value: model) ? "" : " by " + model.Trim());
            }

            string status = result.StatusCode > 0
                ? result.StatusCode.ToString(provider: CultureInfo.InvariantCulture) + " "
                : "";
            switch (result.Problem)
            {
                case LlmConnectionProblem.Timeout:
                    return result.TimedOutAfterSeconds > 0
                        ? "Timed out after " +
                          result.TimedOutAfterSeconds.ToString(provider: CultureInfo.InvariantCulture) + " s"
                        : "Timed out";
                case LlmConnectionProblem.MissingAddress:
                    return "No reply: enter the server address";
                case LlmConnectionProblem.InvalidAddress:
                    return "No reply: not a web address";
                case LlmConnectionProblem.MixedContent:
                    return "No reply: an https page cannot call http";
                case LlmConnectionProblem.Unreachable:
                case LlmConnectionProblem.HostNotFound:
                    return "No reply: cannot reach the server";
                case LlmConnectionProblem.BrowserBlockedOrUnreachable:
                    return "No reply: cannot reach the server (or CORS)";
                case LlmConnectionProblem.KeyRequired:
                    return "No reply: " + status + "needs an API key";
                case LlmConnectionProblem.KeyRefused:
                    return "No reply: " + status + "wrong key";
                case LlmConnectionProblem.ModelMissing:
                    return "No reply: choose a model";
                case LlmConnectionProblem.ModelNotFound:
                    return "No reply: model not found";
                case LlmConnectionProblem.NotOpenAiCompatible:
                    return "No reply: not an OpenAI-compatible API";
                case LlmConnectionProblem.ServerBusy:
                    return "No reply: " + status + "server busy";
                default:
                    return "No reply: " + status + "server error";
            }
        }

        /// <summary>
        /// Lists only models returned by this server, without a test completion or a fallback catalog.
        /// An explicit surface controls authentication. URL-only calls can use a built-in template declaration.
        /// </summary>
        public static async Task<LlmModelListing> ListModelsAsync(
            ILlmConnectionHttp http,
            string baseUrl,
            string apiKey,
            int timeoutSeconds,
            bool inBrowser,
            string pageUrl,
            CancellationToken cancellationToken = default,
            LlmApiSurface apiSurface = LlmApiSurface.Auto)
        {
            if (http == null) throw new ArgumentNullException(paramName: nameof(http));

            string normalized = NormalizeBaseUrl(baseUrl: baseUrl);
            if (!TryValidateBaseUrl(baseUrl: normalized, uri: out Uri target, problem: out LlmConnectionProblem problem,
                    message: out string message))
                return new LlmModelListing { Problem = problem, Message = message };

            if (inBrowser && IsMixedContent(pageUrl: pageUrl, target: target))
                return new LlmModelListing
                {
                    Problem = LlmConnectionProblem.MixedContent,
                    Message = "This page is served over https, and the browser does not let it call the http:// "
                              + "address " + normalized + " (mixed content)."
                };

            int seconds = Math.Max(val1: 1, val2: timeoutSeconds);
            string key = (apiKey ?? "").Trim();
            OpenAiHttpSurface protocol = apiSurface == LlmApiSurface.Auto ? null : OpenAiHttpSurface.For(surface: apiSurface);
            if (protocol != null) normalized = protocol.NormalizeBaseUrl(baseUrl: normalized);
            LlmConnectionHttpResponse response = await SendQuietlyAsync(http: http,
                request: CreateModelsRequest(baseUrl: normalized, key: key, timeoutSeconds: seconds, protocol: protocol,
                    inBrowser: inBrowser),
                cancellationToken: cancellationToken);
            if (response.StatusCode == 0)
            {
                LlmConnectionCheckResult silent = FailNoAnswer(response: response,
                    request: new LlmConnectionCheckRequest
                    {
                        InBrowser = inBrowser,
                        PageUrl = pageUrl ?? ""
                    }, baseUrl: normalized, model: "", seconds: seconds, completion: false);
                return new LlmModelListing { Problem = silent.Problem, Message = silent.Message };
            }

            if (response.StatusCode is < 200 or >= 300)
            {
                LlmConnectionCheckResult failed = FailStatus(response: response, key: key, baseUrl: normalized,
                    model: "", route: "models",
                    models: Array.Empty<string>());
                return new LlmModelListing { Problem = failed.Problem, Message = failed.Message };
            }

            if (!TryParseModelIds(json: response.Body, ids: out List<string> models, preferredModel: out string preferred))
                return new LlmModelListing
                {
                    Problem = LlmConnectionProblem.NotOpenAiCompatible,
                    Message = "Something answered at " + RouteUrl(baseUrl: normalized, route: "models")
                                                       + ", but not with a model list." + V1Hint(target: target)
                };

            return models.Count == 0
                ? new LlmModelListing
                {
                    Problem = LlmConnectionProblem.ModelMissing,
                    Message = "The server lists no models. Load a model in it, then try again."
                }
                : new LlmModelListing { Ok = true, Models = models, PreferredModel = preferred };
        }

        /// <summary>
        /// The base URL as it is stored: trimmed, without a trailing slash, and without a pasted
        /// <c>/models</c> or <c>/chat/completions</c> route. Bare roots can use the API path in the provider template.
        /// </summary>
        public static string NormalizeBaseUrl(string baseUrl)
        {
            string value = (baseUrl ?? "").Trim().TrimEnd(trimChar: '/');
            foreach (string route in new[] { "/chat/completions", "/models", "/messages", "/responses" })
                if (value.EndsWith(value: route, comparisonType: StringComparison.OrdinalIgnoreCase))
                    value = value.Substring(startIndex: 0, length: value.Length - route.Length).TrimEnd(trimChar: '/');

            if (Uri.TryCreate(uriString: value, uriKind: UriKind.Absolute, result: out Uri target) &&
                (target.Scheme == "http" || target.Scheme == "https") &&
                target.AbsolutePath == "/" &&
                string.IsNullOrEmpty(value: target.UserInfo) && string.IsNullOrEmpty(value: target.Query) &&
                string.IsNullOrEmpty(value: target.Fragment) &&
                FindNativeTemplateAddress(baseUrl: value, surface: out _) is Uri declared)
                value += declared.AbsolutePath.TrimEnd(trimChar: '/');

            return value;
        }

        /// <summary>
        /// True when <paramref name="baseUrl"/> is an absolute http or https URL without credentials, a query or a
        /// fragment; otherwise the problem and the sentence that says so.
        /// </summary>
        public static bool TryValidateBaseUrl(string baseUrl, out Uri uri, out LlmConnectionProblem problem,
            out string message)
        {
            uri = null;
            string value = (baseUrl ?? "").Trim();
            if (value.Length == 0)
            {
                problem = LlmConnectionProblem.MissingAddress;
                message = "Enter the server's address first, for example http://127.0.0.1:1234/v1 for LM Studio.";
                return false;
            }

            if (!Uri.TryCreate(uriString: value, uriKind: UriKind.Absolute, result: out Uri parsed) ||
                (parsed.Scheme != "http" && parsed.Scheme != "https") ||
                string.IsNullOrEmpty(value: parsed.Host))
            {
                problem = LlmConnectionProblem.InvalidAddress;
                message = Quote(value: value) + " is not a web address: it must start with http:// or https://, "
                                              + "for example http://127.0.0.1:1234/v1.";
                return false;
            }

            if (!string.IsNullOrEmpty(value: parsed.UserInfo) || !string.IsNullOrEmpty(value: parsed.Query) ||
                !string.IsNullOrEmpty(value: parsed.Fragment))
            {
                problem = LlmConnectionProblem.InvalidAddress;
                message = "Enter the server's base address only, without a user name, '?' or '#', "
                          + "for example http://127.0.0.1:1234/v1. Put a key in the API key field.";
                return false;
            }

            uri = parsed;
            problem = LlmConnectionProblem.None;
            message = "";
            return true;
        }

        /// <summary>
        /// True when a page at <paramref name="pageUrl"/> may not call <paramref name="target"/>: the page is https
        /// and the target is http on a host other than this computer (browsers let a secure page call
        /// <c>http://localhost</c> and <c>http://127.0.0.1</c>).
        /// </summary>
        public static bool IsMixedContent(string pageUrl, Uri target)
        {
            if (target == null || target.Scheme != "http" ||
                !Uri.TryCreate(uriString: (pageUrl ?? "").Trim(), uriKind: UriKind.Absolute, result: out Uri page) ||
                page.Scheme != "https")
                return false;

            return !IsLoopbackHost(host: target.Host);
        }

        /// <summary><c>{baseUrl}/{route}</c> with exactly one slash between them.</summary>
        public static string RouteUrl(string baseUrl, string route)
        {
            return NormalizeBaseUrl(baseUrl: baseUrl) + "/" + (route ?? "").TrimStart(trimChar: '/');
        }

        /// <summary>Reads image-input metadata for the exact served model in an OpenRouter or LiteLLM model list.</summary>
        public static bool? ReadModelVision(string json, string model)
        {
            try
            {
                if (JToken.Parse(json: json ?? "") is not JObject root || root["data"] is not JArray entries)
                    return null;

                bool? verdict = null;
                foreach (JToken token in entries)
                {
                    if (token is not JObject row) continue;
                    JToken id = row["model_name"] ?? row["id"];
                    if (id?.Type != JTokenType.String ||
                        !string.Equals(a: (string)id, b: model, comparisonType: StringComparison.Ordinal))
                        continue;

                    JToken flag = (row["model_info"] as JObject)?["supports_vision"] ?? row["supports_vision"];
                    if (flag?.Type == JTokenType.Boolean)
                    {
                        if (!(bool)flag) return false;
                        verdict = true;
                    }
                    else if ((row["architecture"] as JObject)?["input_modalities"] is JArray modalities)
                    {
                        bool image = false;
                        foreach (JToken modality in modalities)
                            image |= modality.Type == JTokenType.String && (string)modality == "image";
                        if (!image) return false;
                        verdict = true;
                    }
                }

                return verdict;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>Published image support for first-party model families. Aliases on other origins need evidence.</summary>
        public static bool? KnownModelVision(string baseUrl, string model)
        {
            if (!Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute, result: out Uri uri) ||
                uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(value: model))
                return null;

            string id = model.Trim().ToLowerInvariant();
            string host = uri.IdnHost;
            if (host == "api.openai.com")
            {
                if (id.StartsWith(value: "gpt-3.5", comparisonType: StringComparison.Ordinal) ||
                    id.StartsWith(value: "text-embedding", comparisonType: StringComparison.Ordinal) ||
                    id.Contains(value: "transcribe") || id.Contains(value: "tts") || id.Contains(value: "audio") ||
                    id.Contains(value: "realtime"))
                    return false;
                return Family(id: id, prefix: "gpt-4o") || id.StartsWith(value: "gpt-4.1", comparisonType: StringComparison.Ordinal) ||
                       id.StartsWith(value: "gpt-5", comparisonType: StringComparison.Ordinal) ||
                       id.StartsWith(value: "gpt-6", comparisonType: StringComparison.Ordinal) ||
                       Family(id: id, prefix: "o3") || Family(id: id, prefix: "o4-mini") ? true : null;
            }

            if (host == "api.anthropic.com")
                return id.StartsWith(value: "claude-3-", comparisonType: StringComparison.Ordinal) ||
                       id.StartsWith(value: "claude-sonnet-", comparisonType: StringComparison.Ordinal) ||
                       id.StartsWith(value: "claude-opus-", comparisonType: StringComparison.Ordinal) ||
                       id.StartsWith(value: "claude-haiku-4", comparisonType: StringComparison.Ordinal) ? true : null;

            if (host == "generativelanguage.googleapis.com" || host == "aiplatform.googleapis.com" ||
                host.EndsWith(value: ".aiplatform.googleapis.com", comparisonType: StringComparison.Ordinal))
                return (id.StartsWith(value: "gemini-1.5", comparisonType: StringComparison.Ordinal) ||
                        id.StartsWith(value: "gemini-2", comparisonType: StringComparison.Ordinal) ||
                        id.StartsWith(value: "gemini-3", comparisonType: StringComparison.Ordinal)) &&
                       !id.Contains(value: "tts") && !id.Contains(value: "embedding") ? true : null;

            return null;
        }

        private static bool Family(string id, string prefix) =>
            id == prefix || id.StartsWith(value: prefix + "-", comparisonType: StringComparison.Ordinal);

        /// <summary>
        /// Reads model ids from an OpenAI-compatible <c>/models</c> body: the <c>{"data":[{"id":...}]}</c> envelope
        /// or a bare array of objects or strings, in server order, without duplicates. False when the body is not
        /// such a list (an HTML page, an error object, nothing).
        /// </summary>
        public static bool TryParseModelIds(string json, out List<string> ids) =>
            TryParseModelIds(json: json, ids: out ids, preferredModel: out _);

        private static bool TryParseModelIds(string json, out List<string> ids, out string preferredModel)
        {
            ids = new List<string>();
            preferredModel = "";
            if (string.IsNullOrWhiteSpace(value: json)) return false;

            try
            {
                JToken root = JToken.Parse(json: json);
                JToken array = root is JArray ? root : root is JObject envelope ? envelope[propertyName: "data"] : null;
                if (array is not JArray items) return false;

                HashSet<string> seen = new(comparer: StringComparer.Ordinal);
                foreach (JToken item in items)
                {
                    string id = item is JValue ? item.ToString() :
                        item is JObject entry ? (string)entry[propertyName: "id"] ?? "" : "";
                    id = id.Trim();
                    if (id.Length > 0 && seen.Add(item: id)) ids.Add(item: id);
                }

                if (root is JObject catalogue &&
                    catalogue[propertyName: "default_model"] is JValue { Type: JTokenType.String } configured &&
                    seen.Contains(item: configured.ToString()))
                    preferredModel = configured.ToString();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>"a, b, c" for up to <see cref="MaxModelsNamed"/> names, then how many more there are.</summary>
        public static string NameModels(IReadOnlyList<string> models)
        {
            if (models == null || models.Count == 0) return "no models";

            List<string> named = new();
            for (int index = 0; index < models.Count && index < MaxModelsNamed; index++)
                named.Add(item: Quote(value: models[index: index]));

            string list = string.Join(separator: ", ", values: named);
            return models.Count > MaxModelsNamed
                ? list + " and " + (models.Count - MaxModelsNamed).ToString(provider: CultureInfo.InvariantCulture) +
                  " more"
                : list;
        }

        private static LlmConnectionHttpRequest CreateModelsRequest(string baseUrl, string key, int timeoutSeconds,
            OpenAiHttpSurface protocol = null, bool inBrowser = false)
        {
            LlmConnectionHttpRequest request = new()
            {
                Method = "GET", Url = RouteUrl(baseUrl: baseUrl, route: "models"), TimeoutSeconds = timeoutSeconds
            };
            // WHY: URL-only discovery predates endpoint descriptors. Template declarations preserve its API defaults.
            if (protocol == null)
            {
                FindNativeTemplateAddress(baseUrl: baseUrl, surface: out LlmApiSurface declared);
                protocol = OpenAiHttpSurface.For(surface: declared);
            }
            protocol.ConfigureAuthentication(
                request: request, key: key, browser: inBrowser);
            return request;
        }

        private static Uri FindNativeTemplateAddress(string baseUrl, out LlmApiSurface surface)
        {
            surface = LlmApiSurface.Auto;
            if (!Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute, result: out Uri target)) return null;
            foreach (LlmProviderTemplate template in LlmProviderTemplateCatalog.BuiltIn)
            {
                if (template.DeclaredApiSurface == LlmApiSurface.Auto ||
                    !Uri.TryCreate(uriString: template.BaseUrl, uriKind: UriKind.Absolute, result: out Uri address) ||
                    !string.Equals(a: target.Host, b: address.Host, comparisonType: StringComparison.OrdinalIgnoreCase))
                    continue;
                surface = template.DeclaredApiSurface;
                return address;
            }
            return null;
        }

        private static Task<LlmConnectionHttpResponse> SendCompletionAsync(ILlmConnectionHttp http,
            string baseUrl, string key, string model, OpenAiHttpSurface protocol, bool inBrowser, int timeoutSeconds,
            bool capTokens, CancellationToken cancellationToken, LlmApiSurface surface,
            Func<string, string, LlmApiSurface, int?, string> buildProbeBody)
        {
            int? maxTokens = capTokens ? ProbeMaxTokens : (int?)null;
            LlmConnectionHttpRequest request = new()
            {
                Method = "POST",
                Url = RouteUrl(baseUrl: baseUrl, route: protocol.CompletionRoute),
                JsonBody = buildProbeBody == null ? protocol.MinimalBody(model: model, prompt: ProbePrompt, maxTokens: maxTokens) :
                    buildProbeBody(arg1: ProbePrompt, arg2: model, arg3: surface, arg4: maxTokens),
                TimeoutSeconds = timeoutSeconds
            };
            protocol.ConfigureAuthentication(request: request, key: key, browser: inBrowser);
            return SendQuietlyAsync(http: http, request: request, cancellationToken: cancellationToken);
        }

        private static async Task<LlmConnectionHttpResponse> SendQuietlyAsync(ILlmConnectionHttp http,
            LlmConnectionHttpRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = request.ApiKey;
            if (request.Headers.TryGetValue(key: "x-api-key", value: out string headerKey)) key = headerKey;
            try
            {
                LlmConnectionHttpResponse response =
                    await http.SendAsync(request: request, cancellationToken: cancellationToken);
                if (response == null) return new LlmConnectionHttpResponse { TransportError = "no response" };
                return new LlmConnectionHttpResponse
                {
                    StatusCode = response.StatusCode, TimedOut = response.TimedOut,
                    Body = LlmErrorPresentation.ScrubProviderError(text: response.Body, authorization: key),
                    TransportError = LlmErrorPresentation.ScrubProviderError(text: response.TransportError, authorization: key)
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new LlmConnectionHttpResponse { TimedOut = true, TransportError = "timed out" };
            }
            catch (Exception ex)
            {
                // WHY contained: a transport that throws instead of answering is still "nothing answered" to a player.
                return new LlmConnectionHttpResponse
                {
                    TransportError = LlmErrorPresentation.ScrubProviderError(text: ex.Message, authorization: key)
                };
            }
        }

        private static bool IsStopStatus(int status)
        {
            return status is 401 or 403 or 429 || status >= 500;
        }

        internal static LlmConnectionProblem ClassifyNoReply(string transportError, bool inBrowser, bool timedOut = false)
        {
            string error = (transportError ?? "").ToLowerInvariant();
            if (timedOut || error.Contains(value: "timeout") || error.Contains(value: "timed out"))
                return LlmConnectionProblem.Timeout;
            if (error.Contains(value: "resolve") || error.Contains(value: "no such host") ||
                error.Contains(value: "name or service"))
                return LlmConnectionProblem.HostNotFound;
            if (error.Contains(value: "refused") || error.Contains(value: "cannot connect to destination host") ||
                error.Contains(value: "failed to connect") || error.Contains(value: "network is unreachable"))
                return LlmConnectionProblem.Unreachable;
            return inBrowser ? LlmConnectionProblem.BrowserBlockedOrUnreachable : LlmConnectionProblem.Unreachable;
        }

        internal static string DescribeUnreachable(string baseUrl, string transportError)
        {
            string error = (transportError ?? "").Trim();
            return "Nothing answered at " + baseUrl +
                   ": no server runs there, the address or port is wrong, or the connection was refused" +
                   (error.Length > 0 ? " (" + error + ")" : "") + ".";
        }

        private static LlmConnectionCheckResult FailNoAnswer(LlmConnectionHttpResponse response,
            LlmConnectionCheckRequest request, string baseUrl, string model, int seconds, bool completion)
        {
            string error = (response.TransportError ?? "").Trim();
            LlmConnectionProblem cause = ClassifyNoReply(transportError: error, inBrowser: request.InBrowser,
                timedOut: response.TimedOut);
            if (cause == LlmConnectionProblem.Timeout)
            {
                LlmConnectionCheckResult late = Fail(problem: LlmConnectionProblem.Timeout, message: completion
                        ? "The server took longer than " + seconds.ToString(provider: CultureInfo.InvariantCulture)
                                                         + " seconds to answer the test. A model can take that long to load the first time: "
                                                         + "try again in a moment."
                        : "Nothing answered at " + baseUrl + " within " +
                          seconds.ToString(provider: CultureInfo.InvariantCulture)
                          + " seconds. Check that the server is running and the address is right.",
                    baseUrl: baseUrl, model: model, status: 0);
                late.TimedOutAfterSeconds = seconds;
                return late;
            }

            if (cause == LlmConnectionProblem.BrowserBlockedOrUnreachable)
                return Fail(problem: cause,
                    message: "No answer from " + baseUrl +
                             " that this page may read. Either no server runs there (or the "
                             + "address or port is wrong), or the server does not allow calls from a web page: a browser only "
                             + "lets a page call a server that sends CORS headers (LM Studio: turn on Enable CORS in its server "
                             + "settings). A proxy that adds the headers works too, for example tools/G11Proxy in the CoreAI "
                             + "repository: python tools/G11Proxy/g11_proxy.py --port 8811 --upstream " + baseUrl
                             + ", then enter http://127.0.0.1:8811/v1 here.", baseUrl: baseUrl, model: model,
                    status: 0);

            if (cause == LlmConnectionProblem.HostNotFound)
            {
                string host = Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute, result: out Uri parsed)
                    ? parsed.Host
                    : baseUrl;
                return Fail(problem: LlmConnectionProblem.HostNotFound,
                    message: "The address " + host + " could not be found. Check how it is spelled.", baseUrl: baseUrl,
                    model: model, status: 0);
            }

            return Fail(problem: cause, message: DescribeUnreachable(baseUrl: baseUrl, transportError: error),
                baseUrl: baseUrl, model: model, status: 0);
        }

        private static LlmConnectionCheckResult FailStatus(LlmConnectionHttpResponse response, string key,
            string baseUrl, string model, string route, IReadOnlyList<string> models)
        {
            int status = response.StatusCode;
            string excerpt = ErrorExcerpt(body: response.Body);
            string code = " (HTTP " + status.ToString(provider: CultureInfo.InvariantCulture) + ")";
            if (status is 401 or 403)
            {
                if (LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: baseUrl))
                    return Fail(problem: LlmConnectionProblem.ServerError,
                        message: LlmErrorPresentation.ForChatTurn(code: LlmErrorCode.AuthExpired, detail: "",
                            status: status, body: LlmErrorPresentation.ScrubProviderError(text: response.Body,
                                authorization: key), localEndpoint: true),
                        baseUrl: baseUrl, model: model, status: status);
                return key.Length == 0
                    ? Fail(problem: LlmConnectionProblem.KeyRequired,
                        message: "The server wants an API key" + code + ". Enter it in API key.", baseUrl: baseUrl,
                        model: model, status: status)
                    : Fail(problem: LlmConnectionProblem.KeyRefused,
                        message: "The server refused the API key" + code + ". Check the key.", baseUrl: baseUrl,
                        model: model, status: status);
            }

            if (status == 429)
                return Fail(problem: LlmConnectionProblem.ServerBusy,
                    message: "The server is busy, or this key has run out of requests" + code + ". Try again later.",
                    baseUrl: baseUrl,
                    model: model, status: status);

            if (status >= 500)
                return Fail(problem: LlmConnectionProblem.ServerError,
                    message: "The server failed" + code + (excerpt.Length > 0 ? ": " + excerpt : "."), baseUrl: baseUrl,
                    model: model, status: status);

            Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute, result: out Uri target);
            bool aboutModel = model.Length > 0 &&
                              (Mentions(body: response.Body, word: "model") ||
                               (model.Length >= 3 && Mentions(body: response.Body, word: model)));
            if (status == 404 && !aboutModel)
                return Fail(problem: LlmConnectionProblem.NotOpenAiCompatible,
                    message: "No OpenAI-compatible API answered at " + RouteUrl(baseUrl: baseUrl, route: route) + code +
                             "." + V1Hint(target: target),
                    baseUrl: baseUrl, model: model, status: status);

            if (status is 400 or 404 or 422 && aboutModel)
                return Fail(problem: LlmConnectionProblem.ModelNotFound,
                    message: "The server refused the model " + Quote(value: model) + code
                             + (excerpt.Length > 0 ? ": " + excerpt : ".")
                             + (models.Count > 0 ? " It offers " + NameModels(models: models) + "." : ""),
                    baseUrl: baseUrl, model: model, status: status);

            return Fail(problem: LlmConnectionProblem.ServerError,
                message: "The server refused the test request" + code + (excerpt.Length > 0 ? ": " + excerpt : "."),
                baseUrl: baseUrl,
                model: model, status: status);
        }

        internal static bool TryReadCompletion(string body, LlmApiSurface surface, out string answeredModel)
        {
            answeredModel = "";
            if (string.IsNullOrWhiteSpace(value: body)) return false;

            try
            {
                string key = OpenAiHttpSurface.For(surface: surface).OutputField;
                if (JToken.Parse(json: body) is not JObject root || root[propertyName: key] is not JArray { Count: > 0 })
                    return false;

                answeredModel = ((string)root[propertyName: "model"] ?? "").Trim();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string ErrorExcerpt(string body)
        {
            string text = (body ?? "").Trim();
            if (text.Length == 0) return "";

            try
            {
                JToken root = JToken.Parse(json: text);
                JToken error = root is JObject obj
                    ? obj[propertyName: "error"] ?? obj[propertyName: "message"] ?? obj[propertyName: "detail"]
                    : null;
                if (error is JObject nested) error = nested[propertyName: "message"] ?? nested;

                if (error is JValue value && value.Value != null) text = value.Value.ToString();
            }
            catch (JsonException)
            {
            }

            text = text.Replace(oldValue: "\r", newValue: " ").Replace(oldValue: "\n", newValue: " ").Trim();
            return text.Length <= MaxBodyExcerpt ? text : text.Substring(startIndex: 0, length: MaxBodyExcerpt) + "...";
        }

        private static string V1Hint(Uri target)
        {
            if (target == null) return "";

            string path = target.AbsolutePath.TrimEnd(trimChar: '/');
            return path.EndsWith(value: "/v1", comparisonType: StringComparison.OrdinalIgnoreCase)
                ? " Check the address and that the server is an OpenAI-compatible one."
                : " Most servers want the address to end in /v1, for example " + target.Scheme + "://"
                  + target.Authority + "/v1.";
        }

        private static bool Mentions(string body, string word)
        {
            return !string.IsNullOrEmpty(value: body) && !string.IsNullOrEmpty(value: word) &&
                   body.IndexOf(value: word, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsLoopbackHost(string host)
        {
            string value = (host ?? "").Trim('[', ']').ToLowerInvariant();
            return value == "localhost" || value == "::1" ||
                   value.EndsWith(value: ".localhost", comparisonType: StringComparison.Ordinal) ||
                   value.StartsWith(value: "127.", comparisonType: StringComparison.Ordinal);
        }

        private static string Quote(string value)
        {
            return "'" + (value ?? "") + "'";
        }

        private static LlmConnectionCheckResult Fail(LlmConnectionProblem problem, string message, string baseUrl,
            string model, int status)
        {
            return new LlmConnectionCheckResult
            {
                Ok = false,
                Problem = problem,
                Message = message,
                BaseUrl = baseUrl ?? "",
                Model = model ?? "",
                StatusCode = status
            };
        }
    }
}
