using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class WaitLlmToolEditModeTests
    {
        // Tiny cap keeps these tests fast: the longest real delay is 0.05s.
        private const double TinyCapSeconds = 0.05;

        private static WaitLlmTool.WaitResult Deserialize(string json)
        {
            return JsonConvert.DeserializeObject<WaitLlmTool.WaitResult>(value: json);
        }

        private sealed class RecordingMarshaler : ILlmAsyncMarshaler
        {
            public int LastDelayMs = -1;
            public int DelayCalls;

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                LastDelayMs = milliseconds;
                DelayCalls++;
                return Task.CompletedTask;
            }
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_ClampsToMaxSeconds()
        {
            WaitLlmTool tool = new(maxSeconds: TinyCapSeconds);

            string json = await tool.ExecuteAsync(seconds: 10);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: TinyCapSeconds, actual: result.WaitedSeconds, delta: 1e-6);
            Assert.AreEqual(expected: 10d, actual: result.RequestedSeconds, delta: 1e-6);
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_WaitsRequestedAmountBelowCap()
        {
            WaitLlmTool tool = new(maxSeconds: TinyCapSeconds);

            string json = await tool.ExecuteAsync(seconds: 0.02);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: 0.02, actual: result.WaitedSeconds, delta: 1e-6);
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_ZeroSeconds_FailsWithError()
        {
            WaitLlmTool tool = new(maxSeconds: TinyCapSeconds);

            string json = await tool.ExecuteAsync(seconds: 0);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsFalse(condition: result.Success);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: result.Error));
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_NaNSeconds_FailsWithError()
        {
            WaitLlmTool tool = new(maxSeconds: TinyCapSeconds);

            string json = await tool.ExecuteAsync(seconds: double.NaN);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsFalse(condition: result.Success);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: result.Error));
        }

        [Test]
        public void WaitLlmTool_Metadata_AllowsDuplicatesAndIsNamedWait()
        {
            WaitLlmTool tool = new(maxSeconds: TinyCapSeconds);

            Assert.IsTrue(condition: tool.AllowDuplicates);
            Assert.AreEqual(expected: "wait", actual: tool.Name);
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_RoutesDelayThroughInjectedMarshaler()
        {
            RecordingMarshaler marshaler = new();
            WaitLlmTool tool = new(maxSeconds: 60d, asyncMarshaler: marshaler);

            string json = await tool.ExecuteAsync(seconds: 2.5);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: 1, actual: marshaler.DelayCalls);
            Assert.AreEqual(expected: 2500, actual: marshaler.LastDelayMs);
            Assert.AreEqual(expected: 2.5, actual: result.WaitedSeconds, delta: 1e-6);
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_ClampsMarshalerDelayToCap()
        {
            RecordingMarshaler marshaler = new();
            WaitLlmTool tool = new(maxSeconds: TinyCapSeconds, asyncMarshaler: marshaler);

            string json = await tool.ExecuteAsync(seconds: 10);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: 1, actual: marshaler.DelayCalls);
            Assert.AreEqual(expected: 50, actual: marshaler.LastDelayMs);
            Assert.AreEqual(expected: TinyCapSeconds, actual: result.WaitedSeconds, delta: 1e-6);
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_InvalidInput_DoesNotTouchMarshaler()
        {
            RecordingMarshaler marshaler = new();
            WaitLlmTool tool = new(maxSeconds: 60d, asyncMarshaler: marshaler);

            string json = await tool.ExecuteAsync(seconds: 0);
            WaitLlmTool.WaitResult result = Deserialize(json: json);

            Assert.IsFalse(condition: result.Success);
            Assert.AreEqual(expected: 0, actual: marshaler.DelayCalls);
            Assert.AreEqual(expected: -1, actual: marshaler.LastDelayMs);
        }
    }
}
