using System;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="LlmProviderTemplateCatalog"/> is replaceable data with no credentials or prices, and
    /// <see cref="LlmDiscoveredModelOrder"/> ranks families by data, newest first with nothing hidden, and keeps a long
    /// list searchable. Engine-free.
    /// </summary>
    public sealed class LlmProviderTemplatesEditModeTests
    {
        [TestCase("openai", "https://api.openai.com/v1", true)]
        [TestCase("anthropic", "https://api.anthropic.com/v1", true)]
        [TestCase("openrouter", "https://openrouter.ai/api/v1", true)]
        [TestCase("deepseek", "https://api.deepseek.com", true)]
        [TestCase("groq", "https://api.groq.com/openai/v1", true)]
        [TestCase("lmstudio", "http://127.0.0.1:1234/v1", false)]
        [TestCase("llamacpp", "http://127.0.0.1:8080/v1", false)]
        [TestCase("ollama", "http://127.0.0.1:11434/v1", false)]
        [TestCase("custom", "", false)]
        public void BuiltInTemplates_FillAddressKeyNeedAndHint(string id, string baseUrl, bool requiresKey)
        {
            LlmProviderTemplateCatalog catalog = new();
            Assert.IsTrue(condition: catalog.TryGet(idOrName: id, template: out LlmProviderTemplate template));
            Assert.AreEqual(expected: baseUrl, actual: template.BaseUrl);
            Assert.AreEqual(expected: requiresKey, actual: template.RequiresApiKey);
            Assert.AreEqual(expected: LlmEndpointKind.HttpOpenAi, actual: template.Kind);
            Assert.IsNotEmpty(aString: template.Hint);
            LlmEndpointDescriptor draft = template.CreateDraft();
            Assert.AreEqual(expected: template.DisplayName, actual: draft.DisplayName);
            Assert.AreEqual(expected: baseUrl, actual: draft.BaseUrl);
            Assert.AreEqual(expected: template.Dialect, actual: draft.ReasoningDialect);
            Assert.IsNull(anObject: draft.InputPricePerMillion, message: "A template never guesses a price.");
            Assert.IsNull(anObject: draft.OutputPricePerMillion);
            Assert.IsEmpty(aString: draft.SecretReference);
            Assert.IsEmpty(aString: draft.EndpointId, message: "The caller derives the id from the edited name.");
        }

        [Test]
        public void Catalog_HostAddsReplacesRemovesAndResetsAtRuntime()
        {
            LlmProviderTemplateCatalog catalog = new();
            int changes = 0;
            catalog.Changed += () => changes++;
            int builtIn = catalog.Templates.Count;
            Assert.AreEqual(expected: LlmProviderTemplateCatalog.BuiltIn.Count, actual: builtIn);

            catalog.AddOrReplace(template: new LlmProviderTemplate(id: "studio-proxy", displayName: "Studio proxy",
                baseUrl: "https://proxy.example.test/v1", requiresApiKey: false, hint: "Our proxy."));
            Assert.AreEqual(expected: builtIn + 1, actual: catalog.Templates.Count);
            Assert.AreEqual(expected: "studio-proxy", actual: catalog.Templates.Last().Id);

            int openAiIndex = catalog.Templates.ToList().FindIndex(match: t => t.Id == "openai");
            catalog.AddOrReplace(template: new LlmProviderTemplate(id: "openai", displayName: "OpenAI (company)",
                baseUrl: "https://gateway.example.test/v1"));
            Assert.AreEqual(expected: builtIn + 1, actual: catalog.Templates.Count);
            Assert.AreEqual(expected: "OpenAI (company)", actual: catalog.Templates[index: openAiIndex].DisplayName,
                message: "Replacing keeps the template's place in the list.");
            Assert.IsTrue(condition: catalog.TryGet(idOrName: "openai (COMPANY)", template: out _),
                message: "A picker label finds its template.");

            Assert.IsTrue(condition: catalog.Remove(id: "groq"));
            Assert.IsFalse(condition: catalog.Remove(id: "groq"));
            Assert.IsFalse(condition: catalog.TryGet(idOrName: "groq", template: out _));
            catalog.ReplaceAll(templates: null);
            Assert.IsEmpty(collection: catalog.Templates);
            catalog.ResetToBuiltIn();
            Assert.AreEqual(expected: builtIn, actual: catalog.Templates.Count);
            Assert.AreEqual(expected: 5, actual: changes, message: "Every change notifies; a failed remove does not.");
            Assert.Throws<ArgumentException>(() => new LlmProviderTemplate(id: " ", displayName: "x", baseUrl: ""));
        }

        [TestCase("https://api.openai.com/v1", true)]
        [TestCase("https://openrouter.ai/api/v1/", true)]
        [TestCase("http://127.0.0.1:1234/v1", false)]
        [TestCase("http://localhost:11434/v1", false)]
        [TestCase("http://192.168.1.44:8080/v1", false)]
        [TestCase("http://10.0.0.5:1234/v1", false)]
        [TestCase("http://[::1]:1234/v1", false)]
        [TestCase("https://unknown.example.test/v1", false)]
        [TestCase("not a url", false)]
        public void KeyNeed_LocalServersNeverAskAndUnknownServersAreNotNagged(string baseUrl, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: new LlmProviderTemplateCatalog().RequiresApiKey(baseUrl: baseUrl));
        }

        [Test]
        public void ModelOrder_RankedFamiliesNewestFirst_AliasBeforeSnapshot_ThenUnreadIds_ThenSpecialPurpose()
        {
            string[] discovered =
            {
                "whisper-1", "text-embedding-4-large", "zephyr-7b", "gpt-5", "gpt-6.1-terra", "gpt-6-luna",
                "claude-sonnet-5-5", "claude-sonnet-4-5", "gpt-6-luna-2026-09-01", "my-current-model", "gpt-6-luna",
                "", "  "
            };
            IReadOnlyList<string> ordered =
                LlmDiscoveredModelOrder.Order(models: discovered, currentModel: "MY-CURRENT-MODEL");
            CollectionAssert.AreEqual(expected: new[]
            {
                "gpt-6.1-terra", "gpt-6-luna", "gpt-6-luna-2026-09-01", "gpt-5", "claude-sonnet-5-5",
                "claude-sonnet-4-5", "my-current-model", "zephyr-7b", "text-embedding-4-large", "whisper-1"
            }, actual: ordered, message: "Order hides nothing; the current model keeps its place");
        }

        [Test]
        public void ModelOrder_RouterIdsRankByTheirLocalNameAndTheRankingIsReplaceable()
        {
            string[] discovered = { "zeta/llama-4-70b", "openai/gpt-6", "anthropic/claude-opus-5", "acme/qwen-4" };
            CollectionAssert.AreEqual(
                expected: new[] { "openai/gpt-6", "anthropic/claude-opus-5", "acme/qwen-4", "zeta/llama-4-70b" },
                actual: LlmDiscoveredModelOrder.Order(models: discovered));
            LlmModelRanking local = new(familyOrder: new[] { "llama", "qwen" }, specializedPrefixes: new[] { "gpt" });
            CollectionAssert.AreEqual(
                expected: new[] { "zeta/llama-4-70b", "acme/qwen-4", "anthropic/claude-opus-5", "openai/gpt-6" },
                actual: LlmDiscoveredModelOrder.Order(models: discovered, ranking: local));
        }

        [Test]
        public void EndpointName_IsDerivedFromHostAndModel_UniqueAndReadable_AndThePlayerSeesNoKey()
        {
            Assert.AreEqual(expected: "api.openai.com - gpt-6.2-sol",
                actual: LlmEndpointDescriptor.DeriveDisplayName(baseUrl: "https://api.openai.com/v1", model: "gpt-6.2-sol"));
            Assert.AreEqual(expected: "127.0.0.1:1234 - qwen-local",
                actual: LlmEndpointDescriptor.DeriveDisplayName(baseUrl: "http://127.0.0.1:1234/v1", model: "qwen-local"),
                message: "A local server keeps its port, which is what tells two of them apart.");
            Assert.AreEqual(expected: "api.openai.com - gpt-6.2-sol (2)",
                actual: LlmEndpointDescriptor.DeriveDisplayName(baseUrl: "https://api.openai.com/v1", model: "gpt-6.2-sol",
                    existingNames: new[] { "API.openai.com - gpt-6.2-sol" }));
            Assert.AreEqual(expected: "", actual: LlmEndpointDescriptor.DeriveDisplayName(baseUrl: " ", model: null));

            LlmEndpointDescriptor named = new()
                { EndpointId = "bn7tiguy68-hv", DisplayName = "gpt", BaseUrl = "https://api.openai.com/v1" };
            Assert.AreEqual(expected: "'gpt' (https://api.openai.com/v1)", actual: named.DescribeForPlayer());
            LlmEndpointDescriptor unnamed = new()
                { EndpointId = "bn7tiguy68-hv", BaseUrl = "https://api.openai.com/v1", Model = "gpt-6.2-sol" };
            Assert.AreEqual(expected: "'api.openai.com - gpt-6.2-sol' (https://api.openai.com/v1)",
                actual: unnamed.DescribeForPlayer(), message: "An internal id is never the name a player reads.");
        }

        [Test]
        public void ModelFilter_MatchesEveryWordInOrderAndCapsALongList()
        {
            List<string> many = new();
            for (int index = 0; index < 400; index++)
                many.Add(item: (index % 2 == 0 ? "openai/gpt-" : "meta/llama-") + index);
            IReadOnlyList<string> ordered = LlmDiscoveredModelOrder.Order(models: many);
            IReadOnlyList<string> gpt = LlmDiscoveredModelOrder.Filter(ordered: ordered, query: "OPENAI gpt");
            Assert.AreEqual(expected: 200, actual: gpt.Count);
            Assert.IsTrue(condition: gpt.All(model => model.StartsWith(value: "openai/", comparisonType: StringComparison.Ordinal)));
            Assert.AreEqual(expected: 25, actual: LlmDiscoveredModelOrder.Filter(ordered: ordered, query: "", limit: 25).Count);
            Assert.AreEqual(expected: ordered[index: 0],
                actual: LlmDiscoveredModelOrder.Filter(ordered: ordered, query: " ")[index: 0]);
            Assert.IsEmpty(collection: LlmDiscoveredModelOrder.Filter(ordered: ordered, query: "gpt llama"));
            Assert.IsEmpty(collection: LlmDiscoveredModelOrder.Filter(ordered: null, query: "gpt"));
        }

    }
}
