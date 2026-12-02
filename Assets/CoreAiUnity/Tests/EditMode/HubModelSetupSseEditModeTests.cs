#if COREAI_LLM
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubModelSetupSseEditModeTests
    {
        [TestCase(arg1: LlmApiSurface.ChatCompletions, arg2: "/v1/chat/completions")]
        [TestCase(arg1: LlmApiSurface.Responses, arg2: "/v1/responses")]
        [TestCase(arg1: LlmApiSurface.AnthropicMessages, arg2: "/v1/messages")]
        public async Task ScriptedHubServerReply_CompletesTheRealStreamingClient(LlmApiSurface surface, string path)
        {
            ScriptedSse transport = new(wire: StreamingReply(responses: surface == LlmApiSurface.Responses,
                messages: surface == LlmApiSurface.AnthropicMessages));
            OpenAiHttpOptions options = new()
            {
                ApiBaseUrl = "https://model.example.test/v1",
                Model = "scripted-model",
                ApiSurface = surface
            };
            using MeaiOpenAiChatClient client = new(settings: options, transport: transport);
            StringBuilder answer = new();
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(
                chatMessages: new[] { new ChatMessage(role: ChatRole.User, content: "Hello") }))
                answer.Append(value: update.Text);

            Assert.AreEqual(expected: "Scripted answer", actual: answer.ToString());
            Assert.AreEqual(expected: path, actual: new Uri(uriString: transport.Request.Url).AbsolutePath);
            Assert.IsTrue(condition: JObject.Parse(json: transport.Request.JsonBody)["stream"].Value<bool>());
        }

        private sealed class ScriptedSse : IOpenAiHttpTransport
        {
            private readonly string _wire;
            public OpenAiHttpPostRequest Request { get; private set; }
            public string DebugLabel => "Hub setup SSE fixture";
            public bool SupportsSseStreaming => true;

            public ScriptedSse(string wire) => _wire = wire;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException(message: "The streaming fixture must complete without a buffered fallback.");

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Request = request;
                return Task.FromResult(result: new OpenAiHttpSseOpenResult { StatusCode = 200 }.WithRawStream(
                    stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: _wire))));
            }
        }

        internal static string StreamingReply(bool responses, bool messages)
        {
            if (messages)
                return "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_fixture\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"scripted-model\",\"content\":[]}}\n\n" +
                       "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                       "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Scripted answer\"}}\n\n" +
                       "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                       "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n" +
                       "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
            if (responses)
                return "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"m1\",\"output_index\":0,\"content_index\":0,\"delta\":\"Scripted answer\"}\n\n" +
                       "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_dummy\",\"status\":\"completed\",\"output\":[{\"id\":\"m1\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Scripted answer\"}]}]}}\n\n";
            return "data: {\"id\":\"chat_fixture\",\"model\":\"scripted-model\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Scripted answer\"},\"finish_reason\":null}]}\n\n" +
                   "data: {\"id\":\"chat_fixture\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                   "data: [DONE]\n\n";
        }

    }
}
#endif
