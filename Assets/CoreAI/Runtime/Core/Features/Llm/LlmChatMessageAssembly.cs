#if COREAI_LLM
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Diagnostics;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// The provider message list of one <see cref="LlmCompletionRequest"/>, and the cache-relevant parts of a request
    /// body as it went on the wire. The order is the wire order and the prompt-cache contract: the stable system
    /// prompt first, then the conversation history (system-role history as a user "System context update"), then the
    /// per-turn tail the orchestrator put at the end of the history, then the user payload. See
    /// <c>dev-docs/PROMPT_CACHING.md</c>.
    /// </summary>
    public static class LlmChatMessageAssembly
    {
        /// <summary>Text that starts a system-role history message once it is sent as a user message.</summary>
        public const string SystemContextUpdatePrefix = "System context update:\n";

        private static MEAI.ChatMessage MarkVolatile(MEAI.ChatMessage message)
        {
            message.AdditionalProperties ??= new MEAI.AdditionalPropertiesDictionary();
            message.AdditionalProperties[key: LlmCompletionRequest.VolatilePromptKey] = true;
            return message;
        }

        /// <summary>The messages a client sends for <paramref name="request"/>, before any tool roundtrip.</summary>
        public static List<MEAI.ChatMessage> Build(LlmCompletionRequest request)
        {
            List<MEAI.ChatMessage> chatMessages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.System, content: LineFeedsOnly(text: request.SystemPrompt))
            };

            if (request.ChatHistory != null && request.ChatHistory.Count > 0)
            {
                foreach (MEAI.ChatMessage message in request.ChatHistory)
                    chatMessages.Add(item: WithLineFeedsOnly(message: NormalizeHistoryMessage(message: message)));

                // WHY: an image-only turn has a blank payload, so skipping it would silently drop the images, while a list of only nulls must not add an empty user message.
                if (!string.IsNullOrWhiteSpace(value: request.UserPayload) ||
                    AiUserMessageBuilder.HasAttachments(attachments: request.Attachments))
                    chatMessages.Add(item: MarkVolatile(message: AiUserMessageBuilder.BuildUserMessage(
                        prompt: request.UserPayload, attachments: request.Attachments)));
            }
            else
            {
                chatMessages.Add(item: MarkVolatile(message: AiUserMessageBuilder.BuildUserMessage(
                    prompt: request.UserPayload ?? "", attachments: request.Attachments)));
            }

            return chatMessages;
        }

        /// <summary>
        /// A system-role history message as a user message carrying <see cref="SystemContextUpdatePrefix"/>; other
        /// roles unchanged. Providers accept one system prompt at the start only, and the history's system lines
        /// are context, not instructions.
        /// </summary>
        public static MEAI.ChatMessage NormalizeHistoryMessage(MEAI.ChatMessage message)
        {
            if (message.Role != MEAI.ChatRole.System) return message;

            // ChatMessage.Text is MEAI's own join of the message's TextContent parts and never returns
            // null, so no null guard is needed on it. Only a system message carrying no text at all
            // (attachments, tool traces) falls through to stringifying its parts.
            string text = message.Text;
            if (text.Length == 0)
                text = string.Join(
                    separator: "\n",
                    values: message.Contents
                        .Select(content => content?.ToString())
                        .Where(content => !string.IsNullOrWhiteSpace(value: content)));

            return new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: SystemContextUpdatePrefix + text)
            {
                AdditionalProperties = message.AdditionalProperties
            };
        }

        /// <summary>
        /// <paramref name="text"/> with every CR LF and lone CR as LF. WHY: prompt builders use
        /// <c>StringBuilder.AppendLine</c>, which writes CR LF on Windows and LF elsewhere, so the same system prompt
        /// had different bytes in a Windows build and a WebGL build and their requests could not share the
        /// provider's prompt cache.
        /// </summary>
        public static string LineFeedsOnly(string text)
        {
            if (string.IsNullOrEmpty(value: text) || text.IndexOf(value: '\r') < 0) return text ?? "";

            return text.Replace(oldValue: "\r\n", newValue: "\n").Replace(oldValue: "\r", newValue: "\n");
        }

        private static MEAI.ChatMessage WithLineFeedsOnly(MEAI.ChatMessage message)
        {
            bool carriageReturn = false;
            foreach (MEAI.AIContent content in message.Contents)
                if (content is MEAI.TextContent text && (text.Text ?? "").IndexOf(value: '\r') >= 0)
                    carriageReturn = true;
            if (!carriageReturn) return message;

            List<MEAI.AIContent> contents = new(capacity: message.Contents.Count);
            foreach (MEAI.AIContent content in message.Contents)
                contents.Add(item: content is MEAI.TextContent text
                    ? new MEAI.TextContent(text: LineFeedsOnly(text: text.Text))
                    : content);
            return new MEAI.ChatMessage(role: message.Role, contents: contents)
            {
                AuthorName = message.AuthorName, AdditionalProperties = message.AdditionalProperties
            };
        }

        /// <summary>
        /// The prompt parts of an OpenAI-shaped request body (Chat Completions <c>messages</c> or Responses
        /// <c>instructions</c> and <c>input</c>), in the order the provider renders them: the tool definitions, then
        /// every message or input item as compact JSON. Sampling and reasoning options are not parts: they do not
        /// move the prompt's bytes (a provider may still re-render its hidden header for another effort).
        /// </summary>
        public static List<PromptPrefixPart> PartsOfWireBody(string bodyJson)
        {
            List<PromptPrefixPart> parts = new();
            JObject body;
            try
            {
                body = JObject.Parse(json: bodyJson ?? "{}");
            }
            catch (JsonException)
            {
                parts.Add(item: new PromptPrefixPart(label: "body", text: bodyJson ?? ""));
                return parts;
            }

            // WHY: Breakpoint metadata does not change the prompt bytes the provider hashes.
            foreach (string section in new[] { "tools", "system", "messages" })
                if (body[propertyName: section] is JArray entries)
                    foreach (JObject item in entries.OfType<JObject>())
                    {
                        item.Remove(propertyName: "cache_control");
                        if (item[propertyName: "content"] is JArray blocks)
                            foreach (JObject block in blocks.OfType<JObject>())
                                block.Remove(propertyName: "cache_control");
                    }

            if (body[propertyName: "tools"] is JArray tools && tools.Count > 0)
                parts.Add(item: new PromptPrefixPart(label: "tools", text: tools.ToString(formatting: Formatting.None)));

            if (body[propertyName: "instructions"] is JValue instructions && instructions.Type == JTokenType.String)
                parts.Add(item: new PromptPrefixPart(label: "instructions", text: (string)instructions));

            if (body[propertyName: "system"] is JArray systemBlocks)
                foreach (JObject block in systemBlocks.OfType<JObject>())
                    parts.Add(item: new PromptPrefixPart(label: "instructions",
                        text: block[propertyName: "text"]?.Value<string>() ?? ""));

            JArray items = body[propertyName: "messages"] as JArray ?? body[propertyName: "input"] as JArray;
            if (items == null) return parts;

            string kind = body[propertyName: "messages"] is JArray ? "message" : "input";
            for (int index = 0; index < items.Count; index++)
            {
                JToken item = items[index: index];
                string role = item[key: "role"]?.ToString() ?? item[key: "type"]?.ToString() ?? "item";
                parts.Add(item: new PromptPrefixPart(label: kind + " " + index + " (" + role + ")",
                    text: item.ToString(formatting: Formatting.None)));
            }

            return parts;
        }
    }
}
#endif
