using System.Collections.Generic;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The model picker's order and its hiding of superseded models, over the id shapes real servers return: newest
    /// version first, then the tier table, then the name; an older version of the same tier and a snapshot of a listed
    /// alias hidden until "Show older models"; the selected model always shown; unread ids after the read ones and a
    /// local server's names left as they came; all of it data and runtime settings, not provider branches.
    /// </summary>
    public sealed class LlmModelListArrangerEditModeTests
    {
        private static readonly string[] OpenAiStyle =
        {
            "gpt-6-luna", "whisper-1", "gpt-6.1-terra", "gpt-6.1-sol", "text-embedding-4-large", "gpt-6.2-sol",
            "gpt-image-2", "gpt-6.2-astra", "gpt-6.2-sol-2026-04-01", "tts-2", "gpt-6.1-terra-2026-01-15"
        };

        private static readonly string[] AnthropicStyle =
        {
            "claude-haiku-5-5", "claude-3-5-sonnet-20241022", "claude-sonnet-5-5", "claude-fable-5-2",
            "claude-opus-5-5", "claude-sonnet-4-5", "claude-opus-5-5-20261001"
        };

        private static readonly string[] RouterStyle =
        {
            "openai/gpt-6-luna", "anthropic/claude-haiku-5-5", "openai/gpt-6.2-sol", "anthropic/claude-haiku-4-5",
            "openai/gpt-6.1-sol", "meta-llama/llama-3.3-70b-instruct:free"
        };

        [Test]
        public void OpenAiStyle_NewestFirstByTier_SupersededAndSnapshotsHidden_NonChatModelsLastAndShown()
        {
            LlmModelList list = new LlmModelListArranger().Arrange(models: OpenAiStyle);

            CollectionAssert.AreEqual(expected: new[]
            {
                "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna",
                "gpt-image-2", "text-embedding-4-large", "tts-2", "whisper-1"
            }, actual: list.Visible);
            CollectionAssert.AreEqual(expected: new[]
            {
                "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.2-sol-2026-04-01", "gpt-6.1-sol", "gpt-6.1-terra",
                "gpt-6.1-terra-2026-01-15", "gpt-6-luna",
                "gpt-image-2", "text-embedding-4-large", "tts-2", "whisper-1"
            }, actual: list.All);
            Assert.AreEqual(expected: 3, actual: list.HiddenCount);
        }

        [Test]
        public void AnthropicStyle_BothNameShapes_NewestVersionThenTier_OlderTiersAndSnapshotsHidden()
        {
            LlmModelList list = new LlmModelListArranger().Arrange(models: AnthropicStyle);

            CollectionAssert.AreEqual(expected: new[]
                { "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2" }, actual: list.Visible);
            CollectionAssert.AreEqual(expected: new[]
            {
                "claude-opus-5-5", "claude-opus-5-5-20261001", "claude-sonnet-5-5", "claude-haiku-5-5",
                "claude-fable-5-2", "claude-sonnet-4-5", "claude-3-5-sonnet-20241022"
            }, actual: list.All);
        }

        [Test]
        public void RouterStyle_GroupsByVendor_AndAppliesTheSameRuleInside()
        {
            LlmModelList list = new LlmModelListArranger().Arrange(models: RouterStyle);

            CollectionAssert.AreEqual(expected: new[]
            {
                "openai/gpt-6.2-sol", "openai/gpt-6-luna", "anthropic/claude-haiku-5-5",
                "meta-llama/llama-3.3-70b-instruct:free"
            }, actual: list.Visible);
            CollectionAssert.AreEqual(expected: new[]
            {
                "openai/gpt-6.2-sol", "openai/gpt-6.1-sol", "openai/gpt-6-luna", "anthropic/claude-haiku-5-5",
                "anthropic/claude-haiku-4-5", "meta-llama/llama-3.3-70b-instruct:free"
            }, actual: list.All);
        }

        [Test]
        public void LocalServerNames_KeepTheirOrder_AndNothingIsHidden()
        {
            string[] local = { "Qwen3-8B-Q4_K_M.gguf", "my-finetune" };
            LlmModelList list = new LlmModelListArranger().Arrange(models: local);

            CollectionAssert.AreEqual(expected: local, actual: list.Visible);
            Assert.AreEqual(expected: 0, actual: list.HiddenCount);
        }

        [Test]
        public void UnreadIds_FollowTheReadOnesAlphabetically_AndAreNeverDropped()
        {
            LlmModelList list = new LlmModelListArranger().Arrange(models: new[]
                { "zephyr-7b", "gpt-6-luna", "deepseek-chat", "", "  ", "gpt-6-luna" });

            CollectionAssert.AreEqual(expected: new[] { "gpt-6-luna", "deepseek-chat", "zephyr-7b" }, actual: list.All);
            CollectionAssert.AreEqual(expected: list.All, actual: list.Visible);
        }

        [Test]
        public void TheSelectedModel_StaysVisible_WhereTheOrderPutsIt()
        {
            LlmModelList list = new LlmModelListArranger().Arrange(models: OpenAiStyle, selectedModel: " GPT-6.1-SOL ");

            CollectionAssert.AreEqual(expected: new[]
            {
                "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.1-sol", "gpt-6.1-terra", "gpt-6-luna",
                "gpt-image-2", "text-embedding-4-large", "tts-2", "whisper-1"
            }, actual: list.Visible);
            Assert.AreEqual(expected: 2, actual: list.HiddenCount);
        }

        [Test]
        public void Settings_HideSupersededOffOnOff_AndTheTierTable_ApplyFromTheNextList()
        {
            LlmModelListArranger arranger = new();
            Assert.AreEqual(expected: 3, actual: arranger.Arrange(models: OpenAiStyle).HiddenCount);

            arranger.HideSuperseded = false;
            LlmModelList shown = arranger.Arrange(models: OpenAiStyle);
            CollectionAssert.AreEqual(expected: shown.All, actual: shown.Visible);

            arranger.HideSuperseded = true;
            Assert.AreEqual(expected: 3, actual: arranger.Arrange(models: OpenAiStyle).HiddenCount);

            arranger.Ranking = LlmModelRanking.Default.WithTierOrder(tierOrder: new[] { "sol", "astra" });
            Assert.AreEqual(expected: "gpt-6.2-sol", actual: arranger.Arrange(models: OpenAiStyle).Visible[index: 0],
                message: "the tier table is data a game replaces");
            arranger.Ranking = null;
            Assert.AreEqual(expected: "gpt-6.2-astra", actual: arranger.Arrange(models: OpenAiStyle).Visible[index: 0]);
        }

        [Test]
        public void TheSharedArranger_IsReplaceable_AndNullRestoresTheDefault()
        {
            ILlmModelListArranger saved = LlmModelLists.Arranger;
            try
            {
                Reversed custom = new();
                LlmModelLists.Arranger = custom;
                Assert.AreSame(expected: custom, actual: LlmModelLists.Arranger);
                CollectionAssert.AreEqual(expected: new[] { "b", "a" },
                    actual: LlmModelLists.Arranger.Arrange(models: new[] { "a", "b" }).Visible);

                LlmModelLists.Arranger = null;
                Assert.IsInstanceOf<LlmModelListArranger>(actual: LlmModelLists.Arranger);
            }
            finally
            {
                LlmModelLists.Arranger = saved;
            }
        }

        [TestCase("gpt-6.2-astra", "gpt", "astra", 6, 2, "")]
        [TestCase("gpt-6-luna", "gpt", "luna", 6, -1, "")]
        [TestCase("gpt-6.1-terra-2026-01-15", "gpt", "terra", 6, 1, "20260115")]
        [TestCase("gpt-4o-mini", "gpt", "o-mini", 4, -1, "")]
        [TestCase("o4-mini", "o", "mini", 4, -1, "")]
        [TestCase("claude-opus-5-5", "claude", "opus", 5, 5, "")]
        [TestCase("claude-3-5-sonnet-20241022", "claude", "sonnet", 3, 5, "20241022")]
        [TestCase("claude-3-7-sonnet-latest", "claude", "sonnet", 3, 7, "")]
        [TestCase("gemini-2.0-flash-001", "gemini", "flash", 2, 0, "001")]
        [TestCase("qwen3.5-4b", "qwen", "4b", 3, 5, "")]
        [TestCase("meta-llama/llama-3.3-70b-instruct:free", "llama", "70b-instruct:free", 3, 3, "")]
        public void Parse_ReadsFamilyTierVersionAndSnapshot(string id, string family, string tier, int major, int minor,
            string snapshot)
        {
            LlmModelIdParts parts = new LlmModelListArranger().Parse(id: id);

            Assert.IsTrue(condition: parts.Parsed, message: id);
            Assert.AreEqual(expected: family, actual: parts.Family, message: id);
            Assert.AreEqual(expected: tier, actual: parts.Tier, message: id);
            Assert.AreEqual(expected: major, actual: parts.Major, message: id);
            Assert.AreEqual(expected: minor, actual: parts.Minor, message: id);
            Assert.AreEqual(expected: snapshot, actual: parts.Snapshot, message: id);
        }

        [TestCase("Qwen3-8B-Q4_K_M.gguf")]
        [TestCase("my-finetune")]
        [TestCase("deepseek-chat")]
        [TestCase("mistral-large-2411")]
        [TestCase("claude-sonnet")]
        public void Parse_LeavesUnfamiliarShapesUnread(string id)
        {
            LlmModelIdParts parts = new LlmModelListArranger().Parse(id: id);

            Assert.IsFalse(condition: parts.Parsed, message: id);
            Assert.IsFalse(condition: parts.Specialized, message: id);
        }

        [Test]
        public void Parse_MarksNonChatModels()
        {
            Assert.IsTrue(condition: new LlmModelListArranger().Parse(id: "openai/text-embedding-4-large").Specialized);
            Assert.IsFalse(condition: new LlmModelListArranger().Parse(id: "gpt-6-luna").Specialized);
        }

        private sealed class Reversed : ILlmModelListArranger
        {
            public LlmModelList Arrange(IEnumerable<string> models, string selectedModel = "")
            {
                List<string> list = new(collection: models);
                list.Reverse();
                return new LlmModelList(all: list, visible: list);
            }
        }
    }
}
