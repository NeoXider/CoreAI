using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    public sealed class LlmRuntimeRegistryPlayModeTests
    {
        private const float AsyncTimeoutSeconds = 10f;
        private readonly List<LlmClientRegistry> _registries = new();
        private readonly List<CoreAISettingsAsset> _settingsAssets = new();

        private sealed class NamedClient : ILlmClient
        {
            private readonly string _name;
            private readonly Task _gate;

            public NamedClient(string name, Task gate = null)
            {
                _name = name;
                _gate = gate;
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                if (_gate != null)
                    await _gate;
                else
                    await Task.Yield();

                return new LlmCompletionResult { Ok = true, Content = _name };
            }
        }

        private sealed class LocalHttpServer : System.IDisposable
        {
            private readonly TcpListener _listener;
            private readonly int _statusCode;
            private readonly string _expectedAuthorization;

            public LocalHttpServer(int statusCode, string expectedAuthorization = "")
            {
                _statusCode = statusCode;
                _expectedAuthorization = expectedAuthorization;
                _listener = new TcpListener(localaddr: IPAddress.Loopback, port: 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = ServeOnceAsync();
            }

            public int Port { get; }

            private async Task ServeOnceAsync()
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync();
                using NetworkStream stream = client.GetStream();
                byte[] requestBytes = new byte[8192];
                int read = await stream.ReadAsync(buffer: requestBytes, offset: 0, count: requestBytes.Length);
                string request = Encoding.ASCII.GetString(bytes: requestBytes, index: 0, count: read);
                bool validPath = request.StartsWith(value: "GET /v1/models ",
                    comparisonType: System.StringComparison.Ordinal);
                bool validAuthorization = string.IsNullOrEmpty(value: _expectedAuthorization) ||
                                          request.IndexOf(value: "Authorization: " + _expectedAuthorization,
                                              comparisonType: System.StringComparison.OrdinalIgnoreCase) >= 0;
                int code = validPath && validAuthorization ? _statusCode : 400;
                string reason = code == 200 ? "OK" : "Error";
                byte[] body = Encoding.UTF8.GetBytes(s: code == 200 ? "{\"data\":[]}" : "{}");
                byte[] response = Encoding.ASCII.GetBytes(
                    s: $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(buffer: response, offset: 0, count: response.Length);
                await stream.WriteAsync(buffer: body, offset: 0, count: body.Length);
            }

            public void Dispose()
            {
                _listener.Stop();
            }
        }

        private sealed class FallbackHttpServer : System.IDisposable
        {
            private readonly TcpListener _listener;
            private readonly int _modelsStatus;
            private readonly int _completionsStatus;
            private readonly string _expectedAuthorization;

            public FallbackHttpServer(
                int modelsStatus,
                int completionsStatus,
                string expectedAuthorization = "")
            {
                _modelsStatus = modelsStatus;
                _completionsStatus = completionsStatus;
                _expectedAuthorization = expectedAuthorization;
                _listener = new TcpListener(localaddr: IPAddress.Loopback, port: 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = ServeAsync();
            }

            public int Port { get; }

            private async Task ServeAsync()
            {
                try
                {
                    await ServeRequestAsync(expectedPath: "GET /v1/models ", configuredStatus: _modelsStatus);
                    if (_modelsStatus is 404 or 405)
                        for (int attempt = 0; attempt < 4; attempt++)
                            await ServeRequestAsync(expectedPath: "POST /v1/chat/completions ",
                                configuredStatus: _completionsStatus);
                }
                catch (System.ObjectDisposedException)
                {
                }
                catch (SocketException)
                {
                }
            }

            private async Task ServeRequestAsync(string expectedPath, int configuredStatus)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync();
                using NetworkStream stream = client.GetStream();
                byte[] requestBytes = new byte[8192];
                int read = await stream.ReadAsync(buffer: requestBytes, offset: 0, count: requestBytes.Length);
                string request = Encoding.ASCII.GetString(bytes: requestBytes, index: 0, count: read);
                bool validPath =
                    request.StartsWith(value: expectedPath, comparisonType: System.StringComparison.Ordinal);
                bool validAuthorization = string.IsNullOrEmpty(value: _expectedAuthorization) ||
                                          request.IndexOf(value: "Authorization: " + _expectedAuthorization,
                                              comparisonType: System.StringComparison.OrdinalIgnoreCase) >= 0;
                int code = !validPath ? 404 : validAuthorization ? configuredStatus : 401;
                string reason = code is >= 200 and < 300 ? "OK" : "Error";
                byte[] body = Encoding.UTF8.GetBytes(s: "{}");
                byte[] response = Encoding.ASCII.GetBytes(
                    s: $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(buffer: response, offset: 0, count: response.Length);
                await stream.WriteAsync(buffer: body, offset: 0, count: body.Length);
            }

            public void Dispose()
            {
                _listener.Stop();
            }
        }

        private sealed class CompletionHttpServer : System.IDisposable
        {
            private readonly TcpListener _listener;
            private readonly int _statusCode;
            private readonly bool _respond;

            public CompletionHttpServer(int statusCode, bool respond = true)
            {
                _statusCode = statusCode;
                _respond = respond;
                _listener = new TcpListener(localaddr: IPAddress.Loopback, port: 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = ServeAsync();
            }

            public int Port { get; }
            public TaskCompletionSource<bool> Disconnected { get; } = new();

            private async Task ServeAsync()
            {
                try
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync();
                    using NetworkStream stream = client.GetStream();
                    byte[] requestBytes = new byte[8192];
                    int read = await stream.ReadAsync(buffer: requestBytes, offset: 0, count: requestBytes.Length);
                    if (!_respond)
                    {
                        try
                        {
                            byte[] closeProbe = new byte[1];
                            int closeRead = await stream.ReadAsync(buffer: closeProbe, offset: 0,
                                count: closeProbe.Length);
                            Disconnected.TrySetResult(result: closeRead == 0);
                        }
                        catch (IOException)
                        {
                            Disconnected.TrySetResult(result: true);
                        }
                        catch (SocketException)
                        {
                            Disconnected.TrySetResult(result: true);
                        }

                        return;
                    }

                    string request = Encoding.ASCII.GetString(bytes: requestBytes, index: 0, count: read);
                    bool validPath = request.StartsWith(
                        value: "POST /v1/chat/completions ",
                        comparisonType: System.StringComparison.Ordinal);
                    int code = validPath ? _statusCode : 404;
                    byte[] body = Encoding.UTF8.GetBytes(s: "{}");
                    byte[] response = Encoding.ASCII.GetBytes(
                        s: $"HTTP/1.1 {code} Result\r\nContent-Type: application/json\r\n" +
                           $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(buffer: response, offset: 0, count: response.Length);
                    await stream.WriteAsync(buffer: body, offset: 0, count: body.Length);
                }
                catch (System.ObjectDisposedException)
                {
                }
                catch (SocketException)
                {
                }
            }

            public void Dispose()
            {
                _listener.Stop();
            }
        }

#if COREAI_LLM
        /// <summary>
        /// Double for the tool channel probe: the factory decision runs without the network, while readiness
        /// still goes out as a real request to the fake server.
        /// </summary>
        private sealed class ScriptedToolChannelProbe : ILlmToolChannelProbe
        {
            public int Calls { get; private set; }
            public LlmToolChannelProbeRequest LastRequest { get; private set; }

            public Task<LlmToolChannelProbeResult> ProbeAsync(
                LlmToolChannelProbeRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                LastRequest = request;
                return Task.FromResult(result: new LlmToolChannelProbeResult
                {
                    Outcome = LlmToolChannelProbeOutcome.Accepted,
                    StatusCode = 200,
                    Detail = "HTTP 200"
                });
            }
        }
#endif

        private sealed class NamedFactory : ILlmEndpointClientFactory
        {
            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = new NamedClient(name: string.IsNullOrWhiteSpace(value: descriptor.Model)
                        ? descriptor.EndpointId
                        : descriptor.Model),
                    Mode = LlmExecutionMode.Offline
                });
            }
        }

        private sealed class ConcurrentFactory : ILlmEndpointClientFactory
        {
            private int _entered;

            public TaskCompletionSource<bool> BothEntered { get; } = new();
            public TaskCompletionSource<bool> Release { get; } = new();

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = new ConcurrentClient(owner: this, name: descriptor.Model),
                    Mode = LlmExecutionMode.Offline
                });
            }

            private sealed class ConcurrentClient : ILlmClient
            {
                private readonly ConcurrentFactory _owner;
                private readonly string _name;

                public ConcurrentClient(ConcurrentFactory owner, string name)
                {
                    _owner = owner;
                    _name = name;
                }

                public async Task<LlmCompletionResult> CompleteAsync(
                    LlmCompletionRequest request,
                    CancellationToken cancellationToken = default)
                {
                    if (Interlocked.Increment(location: ref _owner._entered) == 2)
                        _owner.BothEntered.TrySetResult(result: true);

                    await _owner.Release.Task;
                    return new LlmCompletionResult { Ok = true, Content = _name };
                }
            }
        }

        private sealed class HotSwapFactory : ILlmEndpointClientFactory
        {
            public TaskCompletionSource<bool> OldGate { get; } = new();
            public TaskCompletionSource<bool> NewEntered { get; } = new();
            public TaskCompletionSource<bool> NewReady { get; } = new();

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                if (descriptor.Model == "bad")
                    return Task.FromException<LlmEndpointClientActivation>(
                        exception: new System.InvalidOperationException(message: "candidate failed"));

                return BuildAsync(descriptor: descriptor);
            }

            private async Task<LlmEndpointClientActivation> BuildAsync(LlmEndpointDescriptor descriptor)
            {
                if (descriptor.Model == "new")
                {
                    NewEntered.TrySetResult(result: true);
                    await NewReady.Task;
                }

                return new LlmEndpointClientActivation
                {
                    Client = new NamedClient(name: descriptor.Model,
                        gate: descriptor.Model == "old" ? OldGate.Task : null),
                    Mode = LlmExecutionMode.Offline
                };
            }
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _registries.Count - 1; i >= 0; i--) _registries[index: i]?.Dispose();

            _registries.Clear();
            for (int i = _settingsAssets.Count - 1; i >= 0; i--)
                if (_settingsAssets[index: i] != null)
                    Object.DestroyImmediate(obj: _settingsAssets[index: i]);

            _settingsAssets.Clear();
        }

        [UnityTest]
        public IEnumerator TwoAgents_RunConcurrentlyOnDifferentActiveEndpoints()
        {
            CoreAISettingsAsset settings = CreateSettings();
            ConcurrentFactory factory = new();
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: factory);
            RoutingLlmClient routing = new(registry: registry);
            Task setup = SetupAsync(registry: registry);
            yield return PlayModeTestAwait.WaitTask(task: setup, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "registry setup");

            Assert.IsFalse(condition: setup.IsFaulted, message: setup.Exception?.ToString());
            Task<LlmCompletionResult> api = routing.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "CloudAgent"
            });
            Task<LlmCompletionResult> local = routing.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "LocalAgent"
            });
            yield return PlayModeTestAwait.WaitTask(
                task: factory.BothEntered.Task, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "both endpoint requests to start");

            Assert.IsFalse(condition: api.IsCompleted);
            Assert.IsFalse(condition: local.IsCompleted);
            factory.Release.SetResult(result: true);
            Task all = Task.WhenAll(api, local);
            yield return PlayModeTestAwait.WaitTask(task: all, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "both endpoint requests");

            Assert.AreEqual(expected: "api", actual: api.Result.Content);
            Assert.AreEqual(expected: "local", actual: local.Result.Content);
        }

        [UnityTest]
        public IEnumerator RouteSwitch_AffectsNextRequestWithoutRecreatingRegistry()
        {
            CoreAISettingsAsset settings = CreateSettings();
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: new NamedFactory());
            RoutingLlmClient routing = new(registry: registry);
            Task setup = SetupAsync(registry: registry);
            yield return PlayModeTestAwait.WaitTask(task: setup, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "registry setup");

            registry.AssignRoleProfile(rolePattern: "CloudAgent", profileId: "local");
            Task<LlmCompletionResult> switched = routing.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "CloudAgent"
            });
            yield return PlayModeTestAwait.WaitTask(task: switched, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "switched route request");

            Assert.AreEqual(expected: "local", actual: switched.Result.Content);
            Assert.AreEqual(expected: "local", actual: registry.GetRoleProfile(roleId: "CloudAgent"));
        }

        [UnityTest]
        public IEnumerator ZeroEndpoints_AutomaticRouteUsesLegacyFallback()
        {
            CoreAISettingsAsset settings = CreateSettings();
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: new NamedFactory());
            registry.SetLegacyFallback(legacy: new NamedClient(name: "legacy"));

            Task<LlmCompletionResult> completion = registry.ResolveClientForRole(roleId: "Chat")
                .CompleteAsync(request: new LlmCompletionRequest());
            yield return PlayModeTestAwait.WaitTask(
                task: completion, timeoutSeconds: AsyncTimeoutSeconds, operationName: "legacy fallback request");

            Assert.AreEqual(expected: "legacy", actual: completion.Result.Content);
        }

        [UnityTest]
        public IEnumerator HttpFactory_ModelsProbeRequiresSuccessAndForwardsCredential()
        {
            CoreAISettingsAsset settings = CreateSettings();
#if COREAI_LLM
            // WHY: readiness goes out as a real request to the fake, while the channel decision is a double:
            // the real UnityWebRequestToolChannelProbe would POST /chat/completions, which the one-shot
            // LocalHttpServer does not serve, and activation would hang until the probe timeout (15s).
            ScriptedToolChannelProbe toolProbe = new();
            LlmEndpointClientFactory factory = new(
                settings: settings, logger: GameLoggerUnscopedFallback.Instance, memoryStore: null,
                readinessProbe: null, toolChannelProbe: toolProbe);
#else
            LlmEndpointClientFactory factory = new(
                settings, GameLoggerUnscopedFallback.Instance);
#endif
            using (LocalHttpServer server = new(statusCode: 200, expectedAuthorization: "Bearer session-key"))
            {
                Task<LlmEndpointClientActivation> success = factory.ActivateAsync(
                    descriptor: HttpDescriptor(port: server.Port), sessionApiKey: "session-key",
                    cancellationToken: CancellationToken.None);
                yield return PlayModeTestAwait.WaitTask(
                    task: success, timeoutSeconds: AsyncTimeoutSeconds,
                    operationName: "successful HTTP endpoint activation");

                Assert.IsFalse(condition: success.IsFaulted, message: success.Exception?.ToString());
                Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: success.Result.Mode);
#if COREAI_LLM
                Assert.AreEqual(expected: 1, actual: toolProbe.Calls);
                Assert.AreEqual(expected: $"http://127.0.0.1:{server.Port}/v1", actual: toolProbe.LastRequest.BaseUrl);
                Assert.AreEqual(expected: "test", actual: toolProbe.LastRequest.Model);
                Assert.AreEqual(expected: "session-key", actual: toolProbe.LastRequest.ApiKey);
#endif
            }

            foreach (int status in new[] { 401, 403, 500 })
            {
                using LocalHttpServer server = new(statusCode: status);
                Task<LlmEndpointClientActivation> failed = factory.ActivateAsync(
                    descriptor: HttpDescriptor(port: server.Port), sessionApiKey: "",
                    cancellationToken: CancellationToken.None);
                yield return PlayModeTestAwait.WaitUntil(
                    () => failed.IsCompleted,
                    timeoutSeconds: AsyncTimeoutSeconds,
                    operationName: $"failed HTTP {status} endpoint activation");

                Assert.IsTrue(condition: failed.IsFaulted, message: $"HTTP {status} must fail readiness.");
            }
#if COREAI_LLM
            Assert.AreEqual(expected: 1, actual: toolProbe.Calls,
                message: "Failed readiness must not consume the capability probe.");
#endif
        }

        [UnityTest]
        public IEnumerator HttpFactory_FallsBackToCompletionsWhenModelsRouteIsUnavailable()
        {
            CoreAISettingsAsset settings = CreateSettings();
#if COREAI_LLM
            // WHY: the same double as above: FallbackHttpServer serves only the readiness routes
            // (GET /models, POST /completions), and the channel probe would be a third request into nowhere.
            ScriptedToolChannelProbe toolProbe = new();
            LlmEndpointClientFactory factory = new(
                settings: settings, logger: GameLoggerUnscopedFallback.Instance, memoryStore: null,
                readinessProbe: null, toolChannelProbe: toolProbe);
#else
            LlmEndpointClientFactory factory = new(
                settings, GameLoggerUnscopedFallback.Instance);
#endif
#if COREAI_LLM
            int expectedProbeCalls = 0;
#endif

            foreach (int modelsStatus in new[] { 404, 405 })
            {
                using FallbackHttpServer server = new(
                    modelsStatus: modelsStatus, completionsStatus: 400, expectedAuthorization: "Bearer session-key");
                Task<LlmEndpointClientActivation> success = factory.ActivateAsync(
                    descriptor: HttpDescriptor(port: server.Port), sessionApiKey: "session-key",
                    cancellationToken: CancellationToken.None);
                yield return PlayModeTestAwait.WaitTask(
                    task: success,
                    timeoutSeconds: AsyncTimeoutSeconds,
                    operationName: $"HTTP {modelsStatus} completions fallback activation");

                Assert.IsFalse(condition: success.IsFaulted, message: success.Exception?.ToString());
                Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: success.Result.Mode);
#if COREAI_LLM
                expectedProbeCalls++;
                Assert.AreEqual(expected: expectedProbeCalls, actual: toolProbe.Calls);
                Assert.AreEqual(expected: $"http://127.0.0.1:{server.Port}/v1", actual: toolProbe.LastRequest.BaseUrl);
                Assert.AreEqual(expected: "test", actual: toolProbe.LastRequest.Model);
                Assert.AreEqual(expected: "session-key", actual: toolProbe.LastRequest.ApiKey);
#endif
            }
        }

#if COREAI_LLM
        [UnityTest]
        public IEnumerator ReadinessProbe_CompletionsFallbackRejectsAuthAndServerFailures()
        {
            // WHY the probe and not the factory: endpoint activation checks only the model list and accepts a
            // missing one without spending a completion, so a completions refusal surfaces on the first turn. The
            // fallback that does call completions must still reject auth and server failures.
            UnityWebRequestOpenAiReadinessProbe probe = new();
            foreach (int status in new[] { 401, 403, 404, 500 })
            {
                using FallbackHttpServer server = new(modelsStatus: 404, completionsStatus: status);
                Task<LlmEndpointReadinessResult> task = probe.ProbeAsync(
                    request: new LlmEndpointReadinessRequest
                    {
                        BaseUrl = $"http://127.0.0.1:{server.Port}/v1",
                        Mode = LlmEndpointReadinessMode.ModelsThenCompletions,
                        Model = "test"
                    });
                yield return PlayModeTestAwait.WaitTask(
                    task: task,
                    timeoutSeconds: AsyncTimeoutSeconds,
                    operationName: $"fallback HTTP {status} readiness probe");

                Assert.IsFalse(condition: task.IsFaulted, message: task.Exception?.ToString());
                Assert.IsFalse(condition: task.Result.IsReady, message: $"Fallback HTTP {status} must fail readiness.");
                Assert.AreEqual(expected: status, actual: task.Result.StatusCode,
                    message: $"The failure must name the completions status, HTTP {status}.");
            }
        }
#endif

        [UnityTest]
        public IEnumerator HttpFactory_ModelsProbeRejectsConnectionFailure()
        {
            TcpListener reservation = new(localaddr: IPAddress.Loopback, port: 0);
            reservation.Start();
            int closedPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            CoreAISettingsAsset settings = CreateSettings();
            LlmEndpointClientFactory factory = new(
                settings: settings, logger: GameLoggerUnscopedFallback.Instance);

            Task<LlmEndpointClientActivation> failed = factory.ActivateAsync(
                descriptor: HttpDescriptor(port: closedPort), sessionApiKey: "",
                cancellationToken: CancellationToken.None);
            yield return PlayModeTestAwait.WaitUntil(
                () => failed.IsCompleted,
                timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "connection-failed HTTP endpoint activation");

            Assert.IsTrue(condition: failed.IsFaulted);
        }

#if COREAI_LLM
        [UnityTest]
        public IEnumerator UnityReadinessProbe_CompletionsOnlyUsesSharedStatusPolicy()
        {
            UnityWebRequestOpenAiReadinessProbe probe = new();
            foreach (int status in new[] { 200, 204, 400, 405, 422, 429, 302, 401, 403, 404, 500 })
            {
                using CompletionHttpServer server = new(statusCode: status);
                Task<LlmEndpointReadinessResult> task = probe.ProbeAsync(
                    request: new LlmEndpointReadinessRequest
                    {
                        BaseUrl = $"http://127.0.0.1:{server.Port}/v1",
                        Mode = LlmEndpointReadinessMode.CompletionsOnly
                    });
                yield return PlayModeTestAwait.WaitTask(
                    task: task,
                    timeoutSeconds: AsyncTimeoutSeconds,
                    operationName: $"HTTP {status} readiness probe");

                Assert.IsFalse(condition: task.IsFaulted, message: task.Exception?.ToString());
                Assert.AreEqual(
                    expected: LlmEndpointReadinessPolicy.IsHandlerReached(status: status),
                    actual: task.Result.IsReady,
                    message: $"HTTP {status}");
            }
        }

        [UnityTest]
        public IEnumerator UnityReadinessProbe_CancellationAbortsInFlightRequest()
        {
            UnityWebRequestOpenAiReadinessProbe probe = new();
            using CompletionHttpServer server = new(statusCode: 0, respond: false);
            using CancellationTokenSource cancellation = new();
            Task<LlmEndpointReadinessResult> task = probe.ProbeAsync(
                request: new LlmEndpointReadinessRequest
                {
                    BaseUrl = $"http://127.0.0.1:{server.Port}/v1",
                    Mode = LlmEndpointReadinessMode.CompletionsOnly,
                    TimeoutSeconds = 10
                },
                cancellationToken: cancellation.Token);
            cancellation.CancelAfter(millisecondsDelay: 50);
            yield return PlayModeTestAwait.WaitUntil(
                () => task.IsCompleted,
                timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "canceled readiness probe");

            Assert.IsTrue(condition: task.IsCanceled, message: task.Exception?.ToString());
            yield return PlayModeTestAwait.WaitTask(
                task: server.Disconnected.Task,
                timeoutSeconds: 2f,
                operationName: "readiness probe connection abort");

            Assert.IsTrue(condition: server.Disconnected.Task.IsCompleted,
                message: "Abort must close the native HTTP connection.");
            Assert.IsTrue(condition: server.Disconnected.Task.Result);
        }
#endif

        [UnityTest]
        public IEnumerator DisabledEndpointWithoutAssignment_DoesNotBreakLegacyFallback()
        {
            CoreAISettingsAsset settings = CreateSettings();
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: new NamedFactory());
            registry.SetLegacyFallback(legacy: new NamedClient(name: "legacy"));
            LlmEndpointDescriptor disabled = Descriptor(id: "disabled");
            disabled.Active = false;
            Task<LlmEndpointSnapshot> add = registry.AddOrUpdateEndpointAsync(descriptor: disabled);
            yield return PlayModeTestAwait.WaitTask(task: add, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "disabled endpoint add");

            Task<LlmCompletionResult> completion = registry.ResolveClientForRole(roleId: "Chat")
                .CompleteAsync(request: new LlmCompletionRequest());
            yield return PlayModeTestAwait.WaitTask(
                task: completion, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "disabled-endpoint legacy fallback request");

            Assert.AreEqual(expected: "legacy", actual: completion.Result.Content);
        }

        [UnityTest]
        public IEnumerator ExplicitRequestProfile_WinsRoleAssignment()
        {
            CoreAISettingsAsset settings = CreateSettings();
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: new NamedFactory());
            RoutingLlmClient routing = new(registry: registry);
            Task setup = SetupAsync(registry: registry);
            yield return PlayModeTestAwait.WaitTask(task: setup, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "registry setup");

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "CloudAgent",
                RoutingProfileId = "local"
            };
            Task<LlmCompletionResult> completion = routing.CompleteAsync(request: request);
            yield return PlayModeTestAwait.WaitTask(
                task: completion, timeoutSeconds: AsyncTimeoutSeconds, operationName: "explicit profile request");

            Assert.AreEqual(expected: "local", actual: completion.Result.Content);
            Assert.AreEqual(expected: "local", actual: request.RoutingProfileId);
        }

        [UnityTest]
        public IEnumerator HotReplacement_KeepsResolvedInFlightClientAndRoutesNewCallsToNewGeneration()
        {
            CoreAISettingsAsset settings = CreateSettings();
            HotSwapFactory factory = new();
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: factory);
            LlmEndpointDescriptor oldDescriptor = Descriptor(id: "shared");
            oldDescriptor.Model = "old";
            Task<LlmEndpointSnapshot> initial = registry.AddOrUpdateEndpointAsync(descriptor: oldDescriptor);
            yield return PlayModeTestAwait.WaitTask(
                task: initial, timeoutSeconds: AsyncTimeoutSeconds, operationName: "initial endpoint activation");

            ILlmClient oldClient = registry.ResolveClientForRole(roleId: "Agent", explicitProfileId: "shared");
            Task<LlmCompletionResult> oldCall = oldClient.CompleteAsync(request: new LlmCompletionRequest());
            LlmEndpointDescriptor replacement = Descriptor(id: "shared");
            replacement.Model = "new";
            Task<LlmEndpointSnapshot> update = registry.AddOrUpdateEndpointAsync(descriptor: replacement);
            yield return PlayModeTestAwait.WaitTask(
                task: factory.NewEntered.Task, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "replacement endpoint activation to start");

            Task<LlmCompletionResult> duringWarmup = registry
                .ResolveClientForRole(roleId: "Agent", explicitProfileId: "shared")
                .CompleteAsync(request: new LlmCompletionRequest());
            Assert.IsFalse(condition: update.IsCompleted);
            Assert.IsFalse(condition: duringWarmup.IsCompleted);
            factory.NewReady.SetResult(result: true);
            yield return PlayModeTestAwait.WaitTask(
                task: update, timeoutSeconds: AsyncTimeoutSeconds, operationName: "replacement endpoint activation");

            Task<LlmCompletionResult> newCall = registry
                .ResolveClientForRole(roleId: "Agent", explicitProfileId: "shared")
                .CompleteAsync(request: new LlmCompletionRequest());
            yield return PlayModeTestAwait.WaitTask(
                task: newCall, timeoutSeconds: AsyncTimeoutSeconds, operationName: "new-generation request");

            Assert.AreEqual(expected: "new", actual: newCall.Result.Content);
            Assert.IsFalse(condition: oldCall.IsCompleted);
            factory.OldGate.SetResult(result: true);
            yield return PlayModeTestAwait.WaitTask(
                task: oldCall, timeoutSeconds: AsyncTimeoutSeconds, operationName: "old-generation in-flight request");

            Assert.AreEqual(expected: "old", actual: oldCall.Result.Content);
            Assert.Greater(arg1: update.Result.Generation, arg2: initial.Result.Generation);
        }

        [UnityTest]
        public IEnumerator FailedHotReplacement_LeavesOldReadyGenerationRoutable()
        {
            CoreAISettingsAsset settings = CreateSettings();
            HotSwapFactory factory = new();
            factory.OldGate.SetResult(result: true);
            LlmClientRegistry registry = CreateRegistry(settings: settings, factory: factory);
            LlmEndpointDescriptor oldDescriptor = Descriptor(id: "shared");
            oldDescriptor.Model = "old";
            Task<LlmEndpointSnapshot> initial = registry.AddOrUpdateEndpointAsync(descriptor: oldDescriptor);
            yield return PlayModeTestAwait.WaitTask(
                task: initial, timeoutSeconds: AsyncTimeoutSeconds, operationName: "initial endpoint activation");

            LlmEndpointDescriptor failed = Descriptor(id: "shared");
            failed.Model = "bad";
            Task<LlmEndpointSnapshot> update = registry.AddOrUpdateEndpointAsync(descriptor: failed);
            yield return PlayModeTestAwait.WaitTask(
                task: update, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "failed replacement endpoint activation");

            Assert.AreEqual(expected: LlmEndpointLifecycleState.Failed, actual: update.Result.State);
            Task<LlmCompletionResult> afterFailure = registry
                .ResolveClientForRole(roleId: "Agent", explicitProfileId: "shared")
                .CompleteAsync(request: new LlmCompletionRequest());
            yield return PlayModeTestAwait.WaitTask(
                task: afterFailure, timeoutSeconds: AsyncTimeoutSeconds,
                operationName: "request after failed replacement");

            Assert.AreEqual(expected: "old", actual: afterFailure.Result.Content);
            Assert.AreEqual(expected: initial.Result.Generation, actual: registry.GetEndpoints()[index: 0].Generation);
        }

        private static async Task SetupAsync(LlmClientRegistry registry)
        {
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "api"));
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "local"));
            registry.AssignRoleProfile(rolePattern: "CloudAgent", profileId: "api");
            registry.AssignRoleProfile(rolePattern: "LocalAgent", profileId: "local");
        }

        private CoreAISettingsAsset CreateSettings()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settingsAssets.Add(item: settings);
            return settings;
        }

        private LlmClientRegistry CreateRegistry(
            CoreAISettingsAsset settings,
            ILlmEndpointClientFactory factory)
        {
            LlmClientRegistry registry = new(
                logger: GameLoggerUnscopedFallback.Instance, settings: settings, memoryStore: null,
                persistenceStore: null, endpointClientFactory: factory);
            _registries.Add(item: registry);
            return registry;
        }

        private static LlmEndpointDescriptor Descriptor(string id)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = id,
                DisplayName = id,
                Kind = LlmEndpointKind.Offline,
                Model = id,
                ContextWindowTokens = 4096,
                Active = true
            };
        }

        private static LlmEndpointDescriptor HttpDescriptor(int port)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "http-test",
                DisplayName = "HTTP test",
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = $"http://127.0.0.1:{port}/v1",
                Model = "test",
                ContextWindowTokens = 4096,
                Active = true,
                // WHY: activation now runs vision discovery whenever ResolveVision() is unresolved, and the fake
                // servers in these tests answer only their readiness routes; an explicit false short-circuits it.
                VisionOverride = false
            };
        }
    }
}
