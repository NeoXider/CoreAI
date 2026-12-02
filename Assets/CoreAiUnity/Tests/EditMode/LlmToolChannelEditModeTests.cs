using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEngine.Networking;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
#if COREAI_LLM
    /// <summary>Endpoint capability selection, cancellation and diagnostics through public behavior.</summary>
    public sealed class LlmToolChannelEditModeTests
    {
        private const string JinjaRejectionBody =
            "{\"error\":{\"code\":500,\"message\":\"tools param requires --jinja flag\",\"type\":\"server_error\"}}";

        private const string AcceptedBody =
            "{\"choices\":[{\"finish_reason\":\"length\",\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"I\"}}]," +
            "\"object\":\"chat.completion\"}";

        private sealed class ScriptedToolChannelProbe : ILlmToolChannelProbe
        {
            public LlmToolChannelProbeResult Result { get; set; }
            public Exception Throws { get; set; }
            public Action OnProbe { get; set; }
            public int Calls { get; private set; }
            public LlmToolChannelProbeRequest LastRequest { get; private set; }

            public Task<LlmToolChannelProbeResult> ProbeAsync(
                LlmToolChannelProbeRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                OnProbe?.Invoke();
                LastRequest = request;
                if (Throws != null) throw Throws;

                return Task.FromResult(result: Result);
            }
        }

        private sealed class ReadyReadinessProbe : ILlmEndpointReadinessProbe
        {
            public Task<LlmEndpointReadinessResult> Response { get; set; }
            public Action OnProbe { get; set; }

            public Task<LlmEndpointReadinessResult> ProbeAsync(
                LlmEndpointReadinessRequest request,
                CancellationToken cancellationToken = default)
            {
                OnProbe?.Invoke();
                return Response ?? Task.FromResult(result: new LlmEndpointReadinessResult
                    { IsReady = true, StatusCode = 200 });
            }
        }

        private static LlmToolChannelProbeResult Outcome(LlmToolChannelProbeOutcome outcome, string detail = "d")
        {
            return new LlmToolChannelProbeResult { Outcome = outcome, Detail = detail };
        }

        // ---------------------------------------------------------------- probe: reading the server reply

        [TestCase(arg: 500)]
        [TestCase(arg: 400)]
        public void Classify_JinjaRejection_IsRejectedByMessageNotByStatus(int status)
        {
            // A live llama.cpp without --jinja answers HTTP 500 (server_error); other builds answer 400.
            LlmToolChannelProbeResult result =
                LlmToolChannelProbePolicy.Classify(statusCode: status, body: JinjaRejectionBody, transportError: "");

            Assert.AreEqual(expected: LlmToolChannelProbeOutcome.Rejected, actual: result.Outcome);
            Assert.AreEqual(expected: status, actual: result.StatusCode);
            StringAssert.Contains(expected: "requires --jinja", actual: result.Detail);
        }

        [Test]
        public void Classify_ServerAcceptsTools_IsAccepted()
        {
            LlmToolChannelProbeResult result =
                LlmToolChannelProbePolicy.Classify(statusCode: 200, body: AcceptedBody, transportError: "");

            Assert.AreEqual(expected: LlmToolChannelProbeOutcome.Accepted, actual: result.Outcome);
            Assert.AreEqual(expected: 200, actual: result.StatusCode);
        }

        [Test]
        public void Classify_TransportFailure_IsInconclusive()
        {
            LlmToolChannelProbeResult result =
                LlmToolChannelProbePolicy.Classify(statusCode: 0, body: "",
                    transportError: "Cannot connect to destination host");

            Assert.AreEqual(expected: LlmToolChannelProbeOutcome.Inconclusive, actual: result.Outcome);
            StringAssert.Contains(expected: "Cannot connect", actual: result.Detail);
        }

        [Test]
        public void Classify_UnrelatedServerError_IsInconclusive()
        {
            LlmToolChannelProbeResult json = LlmToolChannelProbePolicy.Classify(
                statusCode: 503, body: "{\"error\":{\"message\":\"Loading model\"}}", transportError: "");
            LlmToolChannelProbeResult html = LlmToolChannelProbePolicy.Classify(
                statusCode: 502, body: "<html><body>Bad gateway</body></html>", transportError: "");

            Assert.AreEqual(expected: LlmToolChannelProbeOutcome.Inconclusive, actual: json.Outcome);
            StringAssert.Contains(expected: "Loading model", actual: json.Detail);
            Assert.AreEqual(expected: LlmToolChannelProbeOutcome.Inconclusive, actual: html.Outcome);
            StringAssert.Contains(expected: "Bad gateway", actual: html.Detail);
        }

        [Test]
        public void BuildRequestBody_DeclaresOneToolAndAsksForOneToken()
        {
            JObject body = JObject.Parse(json: LlmToolChannelProbePolicy.BuildRequestBody(model: "qwen"));

            Assert.AreEqual(expected: "qwen", actual: body[propertyName: "model"].Value<string>());
            Assert.AreEqual(expected: 1, actual: body[propertyName: "max_tokens"].Value<int>());
            Assert.IsFalse(condition: body[propertyName: "stream"].Value<bool>());
            Assert.AreEqual(expected: 1, actual: ((JArray)body[propertyName: "messages"]).Count);
            Assert.AreEqual(expected: 1, actual: ((JArray)body[propertyName: "tools"]).Count);
            Assert.AreEqual(
                expected: LlmToolChannelProbePolicy.ProbeToolName,
                actual: body[propertyName: "tools"][key: 0][key: "function"][key: "name"].Value<string>());
        }

        [Test]
        public async Task ResponsesToolChannel_RestoresDecisiveEvidenceForItsOwnSurface()
        {
            JObject body = JObject.Parse(json: LlmToolChannelProbePolicy.BuildRequestBody(model: "test-model",
                apiSurface: LlmApiSurface.Responses));
            Assert.AreEqual(expected: "ping", actual: body["input"].Value<string>());
            Assert.AreEqual(expected: LlmToolChannelProbePolicy.ProbeToolName,
                actual: body["tools"][0]["name"].Value<string>());
            Assert.IsNull(anObject: body["messages"]);

            OpenAiRequestCompatibility compatibility = new();
            ScriptedToolChannelProbe probe = new() { Result = Outcome(outcome: LlmToolChannelProbeOutcome.Accepted) };
            LlmToolChannelProbeRequest request = new() { ApiSurface = LlmApiSurface.Responses };
            LlmToolChannelDecision first = await LlmEndpointClientFactory.DecideToolChannelAsync(setting: LlmToolChannel.Auto,
                probe: probe, request: request, cancellationToken: default, compatibility: compatibility);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Probe, actual: first.Source);
            Assert.IsTrue(condition: first.Native);

            string saved = Newtonsoft.Json.JsonConvert.SerializeObject(value: compatibility);
            OpenAiRequestCompatibility restored = Newtonsoft.Json.JsonConvert.DeserializeObject<OpenAiRequestCompatibility>(value: saved);
            LlmToolChannelDecision second = await LlmEndpointClientFactory.DecideToolChannelAsync(setting: LlmToolChannel.Auto,
                probe: probe, request: request, cancellationToken: default, compatibility: restored);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Known, actual: second.Source);
            Assert.IsTrue(condition: second.Native);
            Assert.AreEqual(expected: 1, actual: probe.Calls);

            request.ApiSurface = LlmApiSurface.ChatCompletions;
            await LlmEndpointClientFactory.DecideToolChannelAsync(setting: LlmToolChannel.Auto,
                probe: probe, request: request, cancellationToken: default, compatibility: restored);
            Assert.AreEqual(expected: 2, actual: probe.Calls);
        }

        // ---------------------------------------------------------------- decision: setting beats probe

        [Test]
        public void Resolve_ExplicitSettingWinsOverProbe()
        {
            LlmToolChannelDecision native = LlmToolChannelResolution.Resolve(
                setting: LlmToolChannel.Native, probe: Outcome(outcome: LlmToolChannelProbeOutcome.Rejected));
            LlmToolChannelDecision text = LlmToolChannelResolution.Resolve(
                setting: LlmToolChannel.Text, probe: Outcome(outcome: LlmToolChannelProbeOutcome.Accepted));

            Assert.IsTrue(condition: native.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Declared, actual: native.Source);
            Assert.IsFalse(condition: text.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Declared, actual: text.Source);
        }

        [Test]
        public void Resolve_Auto_FollowsProbeAndFallsBackToTextConservatively()
        {
            LlmToolChannelDecision accepted = LlmToolChannelResolution.Resolve(
                setting: LlmToolChannel.Auto,
                probe: Outcome(outcome: LlmToolChannelProbeOutcome.Accepted, detail: "HTTP 200"));
            LlmToolChannelDecision rejected = LlmToolChannelResolution.Resolve(
                setting: LlmToolChannel.Auto,
                probe: Outcome(outcome: LlmToolChannelProbeOutcome.Rejected,
                    detail: "HTTP 500: tools param requires --jinja flag"));
            LlmToolChannelDecision inconclusive = LlmToolChannelResolution.Resolve(
                setting: LlmToolChannel.Auto,
                probe: Outcome(outcome: LlmToolChannelProbeOutcome.Inconclusive, detail: "transport: timeout"));
            LlmToolChannelDecision missing =
                LlmToolChannelResolution.Resolve(setting: LlmToolChannel.Auto, probe: null);

            Assert.IsTrue(condition: accepted.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Probe, actual: accepted.Source);
            Assert.IsFalse(condition: rejected.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Probe, actual: rejected.Source);
            StringAssert.Contains(expected: "--jinja", actual: rejected.Reason);
            Assert.IsFalse(condition: inconclusive.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.ProbeInconclusive, actual: inconclusive.Source);
            StringAssert.Contains(expected: "timeout", actual: inconclusive.Reason);
            Assert.IsFalse(condition: missing.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.ProbeInconclusive, actual: missing.Source);
        }

        [Test]
        public void ResolveWithoutProbe_AutoIsNativeWithTheGivenReason()
        {
            LlmToolChannelDecision auto = LlmToolChannelResolution.ResolveWithoutProbe(
                setting: LlmToolChannel.Auto, autoReason: LlmToolChannelResolution.BundledLlamaLibReason);
            LlmToolChannelDecision text = LlmToolChannelResolution.ResolveWithoutProbe(
                setting: LlmToolChannel.Text, autoReason: LlmToolChannelResolution.BundledLlamaLibReason);

            Assert.IsTrue(condition: auto.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Known, actual: auto.Source);
            Assert.AreEqual(expected: LlmToolChannelResolution.BundledLlamaLibReason, actual: auto.Reason);
            Assert.IsFalse(condition: text.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Declared, actual: text.Source);
            Assert.IsTrue(condition: LlmToolChannelResolution.RequiresProbe(setting: LlmToolChannel.Auto));
            Assert.IsFalse(condition: LlmToolChannelResolution.RequiresProbe(setting: LlmToolChannel.Native));
            Assert.IsFalse(condition: LlmToolChannelResolution.RequiresProbe(setting: LlmToolChannel.Text));
        }

        // ---------------------------------------------------------------- factory: local endpoint

        [Test]
        public async Task LocalEndpoint_ServerWithNativeChannel_DoesNotFallToProseParsing()
        {
            // Defect: a local llama.cpp with jinja got `false` and prose parsing. The probe says "accepted", so the
            // channel is native, and the request went out to the address and the model the endpoint carries.
            ScriptedToolChannelProbe probe = new()
                { Result = Outcome(outcome: LlmToolChannelProbeOutcome.Accepted, detail: "HTTP 200") };

            LlmToolChannelDecision decision = await LlmEndpointClientFactory.DecideToolChannelAsync(
                setting: LlmToolChannel.Auto,
                probe: probe,
                request: new LlmToolChannelProbeRequest { BaseUrl = "http://localhost:13333/v1", Model = "qwen.gguf" },
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: decision.Native);
            Assert.AreEqual(expected: 1, actual: probe.Calls);
            Assert.AreEqual(expected: "http://localhost:13333/v1", actual: probe.LastRequest.BaseUrl);
            Assert.AreEqual(expected: "qwen.gguf", actual: probe.LastRequest.Model);
        }

        [Test]
        public async Task LocalEndpoint_ServerWithoutJinja_UsesTextChannelAndSaysWhy()
        {
            ScriptedToolChannelProbe probe = new()
            {
                Result = LlmToolChannelProbePolicy.Classify(statusCode: 500, body: JinjaRejectionBody,
                    transportError: "")
            };

            LlmToolChannelDecision decision = await LlmEndpointClientFactory.DecideToolChannelAsync(
                setting: LlmToolChannel.Auto, probe: probe, request: new LlmToolChannelProbeRequest(),
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: decision.Native);
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.Probe, actual: decision.Source);
            StringAssert.Contains(expected: "requires --jinja", actual: decision.Reason);
        }

        [Test]
        public async Task LocalEndpoint_ProbeFailure_DoesNotBreakActivation()
        {
            ScriptedToolChannelProbe probe = new() { Throws = new InvalidOperationException(message: "socket closed") };

            LlmToolChannelDecision decision = await LlmEndpointClientFactory.DecideToolChannelAsync(
                setting: LlmToolChannel.Auto, probe: probe, request: new LlmToolChannelProbeRequest(),
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: decision.Native,
                message: "A failed probe must fall back to the channel that works on any server.");
            Assert.AreEqual(expected: LlmToolChannelDecisionSource.ProbeInconclusive, actual: decision.Source);
            StringAssert.Contains(expected: "socket closed", actual: decision.Reason);
        }

        [TestCase(arg: LlmToolChannel.Auto)]
        [TestCase(arg: LlmToolChannel.Native)]
        [TestCase(arg: LlmToolChannel.Text)]
        public async Task Endpoint_PreCancelled_DoesNotProbeOrReturnAnActivation(LlmToolChannel setting)
        {
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            ScriptedToolChannelProbe probe = new() { Result = Outcome(outcome: LlmToolChannelProbeOutcome.Accepted) };
            OperationCanceledException caught = null;
            try
            {
                await LlmEndpointClientFactory.DecideToolChannelAsync(
                    setting: setting, probe: probe, request: new LlmToolChannelProbeRequest(),
                    cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException exception)
            {
                caught = exception;
            }

            Assert.IsNotNull(anObject: caught);
            Assert.AreEqual(expected: cancellation.Token, actual: caught.CancellationToken);
            Assert.AreEqual(expected: 0, actual: probe.Calls);
        }

        [Test]
        public async Task LocalEndpoint_ExplicitSetting_SkipsTheProbeRoundtrip()
        {
            ScriptedToolChannelProbe probe = new() { Result = Outcome(outcome: LlmToolChannelProbeOutcome.Rejected) };

            LlmToolChannelDecision native = await LlmEndpointClientFactory.DecideToolChannelAsync(
                setting: LlmToolChannel.Native, probe: probe, request: new LlmToolChannelProbeRequest(),
                cancellationToken: CancellationToken.None);
            LlmToolChannelDecision text = await LlmEndpointClientFactory.DecideToolChannelAsync(
                setting: LlmToolChannel.Text, probe: probe, request: new LlmToolChannelProbeRequest(),
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 0, actual: probe.Calls, message: "An explicit setting must not cost a request.");
            Assert.IsTrue(condition: native.Native);
            Assert.IsFalse(condition: text.Native);
        }

        // ---------------------------------------------------------------- factory: HTTP endpoint

        [TestCase(arg1: LlmToolChannelProbeOutcome.Accepted, arg2: true)]
        [TestCase(arg1: LlmToolChannelProbeOutcome.Rejected, arg2: false)]
        [TestCase(arg1: LlmToolChannelProbeOutcome.Inconclusive, arg2: false)]
        public async Task HttpEndpoint_AutoProbesOnceAfterReadiness(
            LlmToolChannelProbeOutcome outcome, bool expectedNative)
        {
            TaskCompletionSource<LlmEndpointReadinessResult> ready =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            ScriptedToolChannelProbe probe = new()
                { Result = Outcome(outcome: outcome, detail: "server capability response") };
            RecordingLogger logger = new();
            LlmEndpointClientFactory factory = new(settings: new CoreAISettingsOptions(), logger: logger,
                memoryStore: null,
                readinessProbe: new ReadyReadinessProbe { Response = ready.Task }, toolChannelProbe: probe);
            LlmEndpointDescriptor descriptor = HttpDescriptor(channel: LlmToolChannel.Auto);
            // WHY: an unresolved image-input capability makes the factory run the vision self-probe, which
            // sends a real request and logs an unrelated warning into this logger. That warning is not the
            // tool-channel diagnostic this test asserts on, so declare the text-only capability up front.
            descriptor.SupportsVision = false;
            Task<LlmEndpointClientActivation> pending = factory.ActivateAsync(
                descriptor: descriptor, sessionApiKey: "session-key",
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: pending.IsCompleted);
            Assert.AreEqual(expected: 0, actual: probe.Calls,
                message: "An unready endpoint must not consume its capability probe.");
            ready.SetResult(result: new LlmEndpointReadinessResult { IsReady = true, StatusCode = 200 });
            LlmEndpointClientActivation activation = await pending;
            Assert.AreEqual(expected: expectedNative, actual: activation.Client.SupportsNativeToolCalling);
            Assert.AreEqual(expected: 1, actual: probe.Calls);
            Assert.AreEqual(expected: "https://example.test/v1", actual: probe.LastRequest.BaseUrl);
            Assert.AreEqual(expected: "test", actual: probe.LastRequest.Model);
            Assert.AreEqual(expected: "session-key", actual: probe.LastRequest.ApiKey);
            bool toolChannelWarned = logger.Warnings.Exists(
                match: message => message.IndexOf(value: "tool channel", comparisonType: StringComparison.Ordinal) >= 0);
            Assert.AreEqual(expected: outcome == LlmToolChannelProbeOutcome.Inconclusive,
                actual: toolChannelWarned,
                message: "Only an inconclusive probe may be reported as a warning; a decisive probe is information.");
            Assert.That(actual: logger.Messages, expression: Has.Some.Contains(expected: "server capability response"));
        }

        [TestCase(arg1: LlmApiSurface.Auto, arg2: LlmApiSurface.Responses)]
        [TestCase(arg1: LlmApiSurface.ChatCompletions, arg2: LlmApiSurface.ChatCompletions)]
        public async Task HttpEndpoint_Gpt62ToolProbeHonorsApiSurface(LlmApiSurface setting, LlmApiSurface expected)
        {
            ScriptedToolChannelProbe probe = new() { Result = Outcome(outcome: LlmToolChannelProbeOutcome.Accepted) };
            LlmEndpointClientFactory factory = new(settings: new CoreAISettingsOptions(), logger: new RecordingLogger(),
                memoryStore: null, readinessProbe: new ReadyReadinessProbe(), toolChannelProbe: probe);
            LlmEndpointDescriptor descriptor = HttpDescriptor(channel: LlmToolChannel.Auto);
            descriptor.Model = "gpt-6.2-sol";
            descriptor.ApiSurface = setting;
            descriptor.RequestCompatibility = new OpenAiRequestCompatibility();
            LlmEndpointClientActivation activation = await factory.ActivateAsync(descriptor: descriptor, sessionApiKey: "",
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1, actual: probe.Calls);
            Assert.AreEqual(expected: expected, actual: probe.LastRequest.ApiSurface);
            Assert.IsTrue(condition: activation.Client.SupportsNativeToolCalling);
        }

        [TestCase(arg1: LlmToolChannel.Native, arg2: true)]
        [TestCase(arg1: LlmToolChannel.Text, arg2: false)]
        public async Task HttpEndpoint_ExplicitChannel_DoesNotProbe(LlmToolChannel channel, bool native)
        {
            ScriptedToolChannelProbe probe = new()
                { Throws = new InvalidOperationException(message: "must not be called") };
            LlmEndpointClientFactory factory = new(settings: new CoreAISettingsOptions(), logger: new RecordingLogger(),
                memoryStore: null,
                readinessProbe: new ReadyReadinessProbe(), toolChannelProbe: probe);
            LlmEndpointClientActivation activation = await factory.ActivateAsync(
                descriptor: HttpDescriptor(channel: channel), sessionApiKey: "",
                cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: native, actual: activation.Client.SupportsNativeToolCalling);
            Assert.AreEqual(expected: 0, actual: probe.Calls);
        }

        [Test]
        public async Task HttpEndpoint_ProbeThrows_ActivationSurvivesWithTextAndDiagnostic()
        {
            RecordingLogger logger = new();
            ScriptedToolChannelProbe probe = new() { Throws = new InvalidOperationException(message: "socket closed") };
            LlmEndpointClientFactory factory = new(settings: new CoreAISettingsOptions(), logger: logger,
                memoryStore: null,
                readinessProbe: new ReadyReadinessProbe(), toolChannelProbe: probe);
            LlmEndpointClientActivation activation = await factory.ActivateAsync(
                descriptor: HttpDescriptor(channel: LlmToolChannel.Auto), sessionApiKey: "",
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: activation.Client.SupportsNativeToolCalling);
            Assert.AreEqual(expected: 1, actual: probe.Calls);
            Assert.That(actual: logger.Warnings, expression: Has.Some.Contains(expected: "socket closed"));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task HttpEndpoint_ProbeIgnoresCancellation_CallerStillReceivesCancellation(bool duringToolProbe)
        {
            using CancellationTokenSource cancellation = new();
            ScriptedToolChannelProbe probe = new()
            {
                Result = Outcome(outcome: LlmToolChannelProbeOutcome.Accepted),
                OnProbe = duringToolProbe ? cancellation.Cancel : null
            };
            ReadyReadinessProbe readiness = new() { OnProbe = duringToolProbe ? null : cancellation.Cancel };
            LlmEndpointClientFactory factory = new(settings: new CoreAISettingsOptions(), logger: new RecordingLogger(),
                memoryStore: null, readinessProbe: readiness,
                toolChannelProbe: probe);
            OperationCanceledException caught = null;
            try
            {
                await factory.ActivateAsync(descriptor: HttpDescriptor(channel: LlmToolChannel.Auto), sessionApiKey: "",
                    cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException exception)
            {
                caught = exception;
            }

            Assert.IsNotNull(anObject: caught);
            Assert.AreEqual(expected: cancellation.Token, actual: caught.CancellationToken);
            Assert.AreEqual(expected: duringToolProbe ? 1 : 0, actual: probe.Calls);
        }

        [TestCase(arg: "tool")]
        [TestCase(arg: "readiness")]
        [TestCase(arg: "transport")]
        public async Task UnityHttpAdapters_PreCancelled_DoNotStartRequest(string adapter)
        {
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            OperationCanceledException caught = null;
            try
            {
                if (adapter == "tool")
                    await new UnityWebRequestToolChannelProbe().ProbeAsync(
                        request: new LlmToolChannelProbeRequest { BaseUrl = "invalid" },
                        cancellationToken: cancellation.Token);
                else if (adapter == "readiness")
                    await new UnityWebRequestOpenAiReadinessProbe().ProbeAsync(
                        request: new LlmEndpointReadinessRequest { BaseUrl = "invalid" },
                        cancellationToken: cancellation.Token);
                else
                    await new UnityWebRequestOpenAiTransport().PostNonStreamingAsync(
                        request: new OpenAiHttpPostRequest { Url = "invalid" }, cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException exception)
            {
                caught = exception;
            }

            Assert.IsNotNull(anObject: caught,
                message: "Cancellation must win before URL validation or native request creation.");
            Assert.AreEqual(expected: cancellation.Token, actual: caught.CancellationToken);
        }

        [TestCase(arg: "tool")]
        [TestCase(arg: "readiness")]
        [TestCase(arg: "transport")]
        public async Task UnityHttpAdapters_RealLoopbackResponse_CompletesWithoutPolling(string adapter)
        {
            using HttpListener listener = StartLoopback(baseUrl: out string baseUrl);
            Task reply = ReplyOnceAsync(listener: listener, status: adapter == "tool" ? 500 : 200,
                body: adapter == "tool" ? JinjaRejectionBody : "{}");
            Task request = StartAdapterRequest(adapter: adapter, baseUrl: baseUrl,
                cancellationToken: CancellationToken.None);
            await CompleteWithinAsync(operation: request);
            await CompleteWithinAsync(operation: reply);
            if (adapter == "tool")
                Assert.AreEqual(expected: LlmToolChannelProbeOutcome.Rejected,
                    actual: (await (Task<LlmToolChannelProbeResult>)request).Outcome);
            else if (adapter == "readiness")
                Assert.IsTrue(condition: (await (Task<LlmEndpointReadinessResult>)request).IsReady);
            else
                Assert.AreEqual(expected: 200, actual: (await (Task<OpenAiHttpPostResult>)request).StatusCode);
        }

        [TestCase(arg: "tool")]
        [TestCase(arg: "readiness")]
        [TestCase(arg: "transport")]
        public async Task UnityHttpAdapters_CancelFromWorker_AbortAndResumeOnUnityContext(string adapter)
        {
            using HttpListener listener = StartLoopback(baseUrl: out string baseUrl);
            using CancellationTokenSource cancellation = new();
            Task<HttpListenerContext> admission = listener.GetContextAsync();
            int unityThread = Thread.CurrentThread.ManagedThreadId;
            Task request =
                StartAdapterRequest(adapter: adapter, baseUrl: baseUrl, cancellationToken: cancellation.Token);
            await CompleteWithinAsync(operation: admission);
            HttpListenerContext context = await admission;
            try
            {
                // WHY: only cancel the token on the worker; UnityWebRequest.Abort must remain on Unity.
                await Task.Run(() => cancellation.Cancel());
                OperationCanceledException caught = null;
                try
                {
                    await CompleteWithinAsync(operation: request);
                }
                catch (OperationCanceledException exception)
                {
                    caught = exception;
                }

                Assert.IsNotNull(anObject: caught);
                Assert.AreEqual(expected: cancellation.Token, actual: caught.CancellationToken);
                Assert.AreEqual(expected: unityThread, actual: Thread.CurrentThread.ManagedThreadId);
            }
            finally
            {
                context.Response.Abort();
            }
        }

        [Test]
        public async Task UnityHttpAwait_AlreadyCompletedRequest_DoesNotWaitForAnotherEvent()
        {
            using HttpListener listener = StartLoopback(baseUrl: out string baseUrl);
            Task reply = ReplyOnceAsync(listener: listener, status: 200, body: "{}");
            using UnityWebRequest request = UnityWebRequest.Get(uri: baseUrl);
            UnityWebRequestAsyncOperation operation = request.SendWebRequest();
            await CompleteWithinAsync(
                operation: UnityWebRequestOpenAiTransport.AwaitCompletionAsync(op: operation, uwr: request,
                    cancellationToken: CancellationToken.None));
            await CompleteWithinAsync(operation: reply);
            await CompleteWithinAsync(
                operation: UnityWebRequestOpenAiTransport.AwaitCompletionAsync(op: operation, uwr: request,
                    cancellationToken: CancellationToken.None));
            Assert.AreEqual(expected: 200, actual: request.responseCode);
        }

        private static Task StartAdapterRequest(string adapter, string baseUrl, CancellationToken cancellationToken)
        {
            if (adapter == "tool")
                return new UnityWebRequestToolChannelProbe().ProbeAsync(
                    request: new LlmToolChannelProbeRequest { BaseUrl = baseUrl, Model = "test" },
                    cancellationToken: cancellationToken);
            if (adapter == "readiness")
                return new UnityWebRequestOpenAiReadinessProbe().ProbeAsync(
                    request: new LlmEndpointReadinessRequest { BaseUrl = baseUrl },
                    cancellationToken: cancellationToken);
            return new UnityWebRequestOpenAiTransport().PostNonStreamingAsync(
                request: new OpenAiHttpPostRequest { Url = baseUrl, JsonBody = "{}" },
                cancellationToken: cancellationToken);
        }

        private static HttpListener StartLoopback(out string baseUrl)
        {
            TcpListener reservation = new(localaddr: IPAddress.Loopback, port: 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            baseUrl = "http://127.0.0.1:" + port + "/";
            HttpListener listener = new();
            listener.Prefixes.Add(uriPrefix: baseUrl);
            listener.Start();
            return listener;
        }

        private static async Task ReplyOnceAsync(HttpListener listener, int status, string body)
        {
            HttpListenerContext context = await listener.GetContextAsync();
            using (context.Response)
            {
                await context.Request.InputStream.CopyToAsync(destination: Stream.Null);
                byte[] bytes = Encoding.UTF8.GetBytes(s: body);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(buffer: bytes, offset: 0, count: bytes.Length);
            }
        }

        private static async Task CompleteWithinAsync(Task operation)
        {
            Task completed = await Task.WhenAny(operation, Task.Delay(delay: TimeSpan.FromSeconds(value: 5)));
            Assert.AreSame(expected: operation, actual: completed,
                message: "The asynchronous request must complete without holding the Unity frame.");
            await operation;
        }

        private sealed class RecordingLogger : IGameLogger
        {
            public List<string> Messages { get; } = new();
            public List<string> Warnings { get; } = new();

            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Messages.Add(item: message);
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Warnings.Add(item: message);
                Messages.Add(item: message);
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Messages.Add(item: message);
            }
        }

        private static LlmEndpointDescriptor HttpDescriptor(LlmToolChannel channel)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "external",
                DisplayName = "External",
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "https://example.test/v1",
                Model = "test",
                ToolChannel = channel
            };
        }

        // ---------------------------------------------------------------- log: the choice is not silent

        [Test]
        public void ActivationLog_ToolChannelPhase_NamesChannelAndReason()
        {
            LlmUnityActivationLogContext context = new(
                endpointId: "local-main", displayName: "Local Main", model: @"D:\Models\qwen3.5-0.8b.gguf",
                agentName: "Qwen Agent", port: 13333);
            LlmToolChannelDecision decision = new(
                native: false, source: LlmToolChannelDecisionSource.Probe,
                reason: "server rejected \"tools\"\nHTTP 500");

            string line = LlmUnityActivationLog.ToolChannel(context: context, decision: decision);

            StringAssert.Contains(expected: "local-main", actual: line);
            StringAssert.Contains(expected: "text", actual: line);
            StringAssert.Contains(expected: "server rejected", actual: line);
            StringAssert.Contains(expected: "HTTP 500", actual: line);
            StringAssert.DoesNotContain(expected: "\n", actual: line);
            StringAssert.DoesNotContain(expected: "\r", actual: line);
        }

        [Test]
        public void ToolChannelLog_ReadsAsOnePlainSentence()
        {
            LlmToolChannelDecision decision = LlmToolChannelResolution.ResolveWithoutProbe(
                setting: LlmToolChannel.Auto, autoReason: LlmToolChannelResolution.OpenAiHttpReason);

            string line = LlmToolChannelLog.Format(endpointId: "cloud", displayName: "Cloud", decision: decision);

            StringAssert.Contains(expected: "Cloud", actual: line);
            StringAssert.Contains(expected: "cloud", actual: line);
            StringAssert.Contains(expected: decision.ChannelName, actual: line);
            StringAssert.Contains(expected: decision.Reason, actual: line);
        }

        // ---------------------------------------------------------------- setting: stored and read back

        [Test]
        public void Persistence_KeepsToolChannelAcrossSaveAndLoad()
        {
            string path = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-toolchannel-" + Guid.NewGuid().ToString(format: "N") + ".json");
            try
            {
                FileLlmEndpointRegistryStore store = new(path: path);
                store.Save(state: new LlmEndpointRegistryState
                {
                    Endpoints = new[]
                    {
                        new LlmEndpointDescriptor
                        {
                            EndpointId = "local",
                            Kind = LlmEndpointKind.LlmUnity,
                            ToolChannel = LlmToolChannel.Text
                        }
                    }
                });

                LlmEndpointRegistryState loaded = store.Load();

                Assert.AreEqual(expected: 1, actual: loaded.Endpoints.Count);
                Assert.AreEqual(expected: LlmToolChannel.Text, actual: loaded.Endpoints[index: 0].ToolChannel);
                Assert.AreEqual(
                    expected: LlmToolChannel.Text,
                    actual: FileLlmEndpointRegistryStore.CloneDescriptor(source: loaded.Endpoints[index: 0])
                        .ToolChannel);
            }
            finally
            {
                if (File.Exists(path: path)) File.Delete(path: path);
            }
        }

        [TestCase(arg1: LlmToolChannel.Auto, arg2: true)]
        [TestCase(arg1: LlmToolChannel.Native, arg2: true)]
        [TestCase(arg1: LlmToolChannel.Text, arg2: false)]
        public void BundledLlmUnity_ExplicitOverrideWinsOverKnownCapability(LlmToolChannel setting, bool native)
        {
            LlmToolChannelDecision decision = LlmToolChannelResolution.ResolveWithoutProbe(
                setting: setting, autoReason: LlmToolChannelResolution.BundledLlamaLibReason);
            Assert.AreEqual(expected: native, actual: decision.Native);
            Assert.AreEqual(
                expected: setting == LlmToolChannel.Auto
                    ? LlmToolChannelDecisionSource.Known
                    : LlmToolChannelDecisionSource.Declared, actual: decision.Source);
        }
    }
#endif
}
