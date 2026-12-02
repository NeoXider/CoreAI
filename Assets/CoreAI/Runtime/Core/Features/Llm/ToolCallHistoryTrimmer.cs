#if COREAI_LLM
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Identifies feedback messages for compaction and exposes explicit history trimming for hosts.
    /// </summary>
    public static class ToolCallHistoryTrimmer
    {
        // WHY: one table, one marker object per kind, so a message is tagged without a wrapper type and the tag dies with the message.
        private static readonly ConditionalWeakTable<MEAI.ChatMessage, object> ImageFeedbackMessages = new();
        private static readonly object CameraFeedbackMarker = new();
        private static readonly object ToolImageFeedbackMarker = new();

        internal const string CameraFeedbackPrompt =
            "Camera frame from your latest capture. Inspect the image and " +
            "continue the requested scene work using what you see.";

        /// <summary>The non-camera prompt when the producing call is no longer in the history.</summary>
        internal const string UnnamedToolImageFeedbackPrompt =
            "Image returned by a tool. Inspect it and continue with the task.";

        /// <summary>
        /// The text of the user message that carries a non-camera tool's images, e.g.
        /// <c>Image returned by tool 'render_after'. Inspect it and continue with the task.</c>
        /// </summary>
        internal static string ToolImageFeedbackPrompt(string toolName, int imageCount)
        {
            if (string.IsNullOrWhiteSpace(value: toolName) && imageCount <= 1) return UnnamedToolImageFeedbackPrompt;

            string source = string.IsNullOrWhiteSpace(value: toolName) ? "a tool" : "tool '" + toolName + "'";
            return imageCount > 1
                ? imageCount + " images returned by " + source + ". Inspect them and continue with the task."
                : "Image returned by " + source + ". Inspect it and continue with the task.";
        }

        internal static void MarkCameraFeedback(MEAI.ChatMessage message)
        {
            ImageFeedbackMessages.Add(key: message, value: CameraFeedbackMarker);
        }

        internal static void MarkToolImageFeedback(MEAI.ChatMessage message)
        {
            ImageFeedbackMessages.Add(key: message, value: ToolImageFeedbackMarker);
        }

        internal static bool IsCameraFeedback(MEAI.ChatMessage message)
        {
            return ImageFeedbackMessages.TryGetValue(key: message, value: out object marker) &&
                   ReferenceEquals(objA: marker, objB: CameraFeedbackMarker);
        }

        internal static bool IsToolImageFeedback(MEAI.ChatMessage message)
        {
            return ImageFeedbackMessages.TryGetValue(key: message, value: out object marker) &&
                   ReferenceEquals(objA: marker, objB: ToolImageFeedbackMarker);
        }

        internal static void RemovePriorCameraFeedback(List<MEAI.ChatMessage> messages)
        {
            // WHY: camera bytes need their own bound whatever the loop's compaction does, so the newest frame supersedes older rendered frames.
            for (int i = messages.Count - 1; i >= 0; i--)
                if (IsCameraFeedback(message: messages[index: i]))
                    messages.RemoveAt(index: i);
        }

        /// <summary>
        /// Removes obsolete error-feedback messages (tracked failed Assistant tool-call turns and
        /// their paired Tool result turns) from <paramref name="messages"/> after a successful retry.
        /// Removal is by reference and always covers the full Assistant+Tool pair, so the remaining
        /// history keeps every tool-call message paired with its tool-result message (OpenAI-valid).
        /// Entries a compaction already removed are skipped silently.
        /// Clears <paramref name="feedbackMessages"/> and returns how many messages were removed.
        /// </summary>
        public static int RemoveResolvedErrorFeedback(
            List<MEAI.ChatMessage> messages,
            List<MEAI.ChatMessage> feedbackMessages)
        {
            int removed = 0;
            foreach (MEAI.ChatMessage feedback in feedbackMessages)
                if (messages.Remove(item: feedback))
                    removed++;

            feedbackMessages.Clear();
            return removed;
        }

        /// <summary>Whether the message carries at least one <see cref="MEAI.FunctionCallContent"/>.</summary>
        public static bool HasFunctionCallContent(MEAI.ChatMessage message)
        {
            if (message?.Contents == null) return false;

            foreach (object item in message.Contents)
                if (item is MEAI.FunctionCallContent)
                    return true;

            return false;
        }
    }
}
#endif
