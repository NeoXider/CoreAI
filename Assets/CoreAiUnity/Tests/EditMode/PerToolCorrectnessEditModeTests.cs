using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Crafting;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class PerToolCorrectnessEditModeTests
    {
        [Test]
        public void DelegateLlmTool_ParameterizedDelegate_ExposesGeneratedSchema()
        {
            DelegateLlmTool tool = new(name: "echo_value", description: "Echo a value.",
                action: new Func<string, string>(EchoValue));

            Assert.AreNotEqual(expected: "{}", actual: tool.ParametersSchema);

            JObject schema = JObject.Parse(json: tool.ParametersSchema);
            Assert.IsNotNull(anObject: schema[propertyName: "properties"]?["value"]);
        }

        [Test]
        public void DelegateLlmTool_NoParameterDelegate_KeepsEmptySchema()
        {
            DelegateLlmTool tool = new(name: "mark_done", description: "Mark done.", action: new Action(() => { }));

            Assert.AreEqual(expected: "{}", actual: tool.ParametersSchema);
        }

        [Test]
        public void InventoryLlmTool_NullProvider_ThrowsAtConstruction()
        {
            Assert.Throws<ArgumentNullException>(() => new InventoryLlmTool(provider: null));
        }

        [Test]
        public void CompatibilityLlmTool_DescriptionRequestsJsonArray()
        {
            CompatibilityLlmTool tool = new(checker: new CompatibilityChecker());

            StringAssert.Contains(expected: "JSON array", actual: tool.Description);
            StringAssert.DoesNotContain(expected: "comma-separated", actual: tool.Description);
            StringAssert.Contains(expected: "JSON array", actual: tool.ParametersSchema);
        }

        [Test]
        public void WaitLlmTool_ContractSaysOverMaxValuesAreClamped()
        {
            WaitLlmTool tool = new(maxSeconds: 2d);

            StringAssert.Contains(expected: "clamped", actual: tool.ParametersSchema);

            AIFunction function = tool.CreateAIFunction();
            StringAssert.Contains(expected: "clamped", actual: function.JsonSchema.ToString());
        }

        [Test]
        public async Task SceneLlmTool_FindObjects_BlankTermListsAllAndNullMethodDefaultsToName()
        {
            GameObject go = new(name: "PerToolCorrectness_FindObjects");
            try
            {
                AIFunction function = new SceneLlmTool().CreateAIFunctions()
                    .Single(f => f.Name == "find_objects");

                object result = await function.InvokeAsync(
                    arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                    {
                        [key: "searchTerm"] = "",
                        [key: "searchMethod"] = null,
                        [key: "includeInactive"] = true
                    }),
                    cancellationToken: CancellationToken.None);

                JObject payload = JObject.Parse(json: result.ToString());
                Assert.IsTrue(condition: (bool)payload[propertyName: "success"]);
                Assert.IsTrue(
                    condition: payload[propertyName: "data"].Any(item => (string)item[key: "name"] == go.name));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public async Task SceneLlmTool_SetTransformWithoutFields_ReturnsValidationError()
        {
            GameObject go = new(name: "PerToolCorrectness_SetTransform");
            try
            {
                AIFunction function = new SceneLlmTool().CreateAIFunctions()
                    .Single(f => f.Name == "set_transform");

                object result = await function.InvokeAsync(
                    arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                    {
                        [key: "instanceId"] = go.GetEntityId().GetHashCode()
                    }),
                    cancellationToken: CancellationToken.None);

                JObject payload = JObject.Parse(json: result.ToString());
                Assert.IsFalse(condition: (bool)payload[propertyName: "success"]);
                StringAssert.Contains(expected: "At least one transform field",
                    actual: (string)payload[propertyName: "error"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        private static string EchoValue([System.ComponentModel.Description(description: "Value to echo.")] string value)
        {
            return value;
        }
    }
}
