#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// P16: the argument shapes a small model gets wrong are accepted or refused in one sentence, on the direct path
    /// and through <c>call_skill_tool</c>; a cut result says so first; a read whose result was trimmed from the
    /// history runs again.
    /// </summary>
    [TestFixture]
    public sealed class ToolArgumentRepairEditModeTests
    {
        private static async Task<(ToolExecutionPolicy.ToolCallResult Result, ToolExecutionPolicy Policy)> CallAsync(
            ILlmTool tool, Dictionary<string, object> arguments, CoreAISettingsOptions settings = null)
        {
            ToolExecutionPolicy policy = new(logger: NullLog.Instance,
                settings: settings ?? new CoreAISettingsOptions(),
                originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new()
                { Tools = new List<MEAI.AITool> { ((IAIFunctionLlmTool)tool).CreateAIFunction() } };
            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: tool.Name, arguments: arguments),
                chatOptions: options, cancellationToken: CancellationToken.None);
            return (result, policy);
        }

        private static string Text(ToolExecutionPolicy.ToolCallResult result)
        {
            return result.Result.Result?.ToString() ?? "";
        }

        [TestCase(arg1: "True", arg2: true)]
        [TestCase(arg1: "true", arg2: true)]
        [TestCase(arg1: "FALSE", arg2: false)]
        [TestCase(arg1: "1", arg2: true)]
        [TestCase(arg1: 1L, arg2: true)]
        [TestCase(arg1: 0L, arg2: false)]
        public async Task Boolean_WrittenAsTextOrNumber_IsAccepted(object sent, bool expected)
        {
            bool? received = null;
            DelegateLlmTool tool = new(name: "get_mod_logs", description: "Logs.",
                action: new Func<string, bool, string>((mod_id, since_reload) =>
                {
                    received = since_reload;
                    return "{\"success\":true}";
                }));

            (ToolExecutionPolicy.ToolCallResult result, ToolExecutionPolicy policy) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object> { [key: "mod_id"] = "m", [key: "since_reload"] = sent });

            Assert.IsTrue(condition: result.Succeeded, message: Text(result: result));
            Assert.AreEqual(expected: expected, actual: received);
            Assert.AreEqual(expected: "native", actual: policy.ExecutedTraces.Single().Source);
        }

        [TestCase(arg1: "5", arg2: 5)]
        [TestCase(arg1: " 7 ", arg2: 7)]
        [TestCase(arg1: 5.0d, arg2: 5)]
        [TestCase(arg1: "12.0", arg2: 12)]
        public async Task Integer_WrittenAsTextOrWholeReal_IsAccepted(object sent, int expected)
        {
            int received = -1;
            DelegateLlmTool tool = new(name: "page", description: "Page.", action: new Func<int, string>(from_line =>
            {
                received = from_line;
                return "ok";
            }));

            (ToolExecutionPolicy.ToolCallResult result, _) =
                await CallAsync(tool: tool, arguments: new Dictionary<string, object> { [key: "from_line"] = sent });

            Assert.IsTrue(condition: result.Succeeded, message: Text(result: result));
            Assert.AreEqual(expected: expected, actual: received);
        }

        [Test]
        public async Task String_WrittenAsNumberOrBoolean_IsAccepted()
        {
            List<string> received = new();
            DelegateLlmTool tool = new(name: "echo", description: "Echo.",
                action: new Func<string, string, string>((mod_id, flag) =>
                {
                    received.Add(item: mod_id);
                    received.Add(item: flag);
                    return "ok";
                }));

            (ToolExecutionPolicy.ToolCallResult result, _) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object> { [key: "mod_id"] = 123L, [key: "flag"] = true });

            Assert.IsTrue(condition: result.Succeeded, message: Text(result: result));
            CollectionAssert.AreEqual(expected: new[] { "123", "true" }, actual: received);
        }

        [TestCase(arg: "modId")]
        [TestCase(arg: "ModID")]
        [TestCase(arg: "mod-id")]
        [TestCase(arg: "MOD_ID")]
        public async Task Key_DifferingOnlyInCaseOrSeparators_IsRenamedToTheDeclaredName(string key)
        {
            string received = null;
            DelegateLlmTool tool = new(name: "source", description: "Source.",
                action: new Func<string, string>(mod_id =>
                {
                    received = mod_id;
                    return "ok";
                }));

            (ToolExecutionPolicy.ToolCallResult result, _) =
                await CallAsync(tool: tool, arguments: new Dictionary<string, object> { [key: key] = "arena" });

            Assert.IsTrue(condition: result.Succeeded, message: Text(result: result));
            Assert.AreEqual(expected: "arena", actual: received);
            StringAssert.DoesNotContain(expected: "argument_note", actual: Text(result: result));
        }

        [Test]
        public async Task Key_ResemblingAnAbsentDeclaredName_IsRefusedBeforeTheBody_WithThatName()
        {
            int runs = 0;
            DelegateLlmTool tool = new(name: "manage_mods", description: "Mods.",
                action: new Func<string, string, int, int, string>((action, mod_id, from_line, line_count) =>
                {
                    runs++;
                    return "ok";
                }));

            (ToolExecutionPolicy.ToolCallResult result, ToolExecutionPolicy policy) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object>
                {
                    [key: "action"] = "get_source", [key: "mod_id"] = "arena", [key: "start_line"] = 40L
                });

            string text = Text(result: result);
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 0, actual: runs, message: "running it would answer the first page, not line 40");
            StringAssert.Contains(expected: "no argument 'start_line'", actual: text);
            StringAssert.Contains(expected: "'from_line'", actual: text);
            Assert.AreEqual(expected: "schema-validation", actual: policy.ExecutedTraces.Single().Source);
        }

        [Test]
        public async Task Key_ResemblingNothing_IsIgnored_AndTheResultSaysSo()
        {
            int runs = 0;
            DelegateLlmTool tool = new(name: "source", description: "Source.",
                action: new Func<string, string>(mod_id =>
                {
                    runs++;
                    return "{\"success\":true,\"message\":\"done\"}";
                }));

            (ToolExecutionPolicy.ToolCallResult result, _) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object> { [key: "mod_id"] = "arena", [key: "banana"] = "x" });

            Assert.IsTrue(condition: result.Succeeded, message: Text(result: result));
            Assert.AreEqual(expected: 1, actual: runs);
            JObject parsed = JObject.Parse(json: Text(result: result));
            StringAssert.Contains(expected: "'banana'", actual: parsed.Value<string>(key: "argument_note"));
            Assert.AreEqual(expected: "done", actual: parsed.Value<string>(key: "message"));
        }

        [Test]
        public async Task ToolWithoutArguments_IgnoresWhatItIsSent_WithoutANote()
        {
            DelegateLlmTool tool = new(name: "list", description: "List.", action: (Func<string>)(() => "plain"));

            (ToolExecutionPolicy.ToolCallResult result, _) =
                await CallAsync(tool: tool, arguments: new Dictionary<string, object> { [key: "key"] = "value" });

            Assert.AreEqual(expected: "plain", actual: Text(result: result));
        }

        [Test]
        public async Task UncoercibleValue_IsRefusedInOneSentence_WithoutDotNetText()
        {
            int runs = 0;
            DelegateLlmTool tool = new(name: "get_mod_logs", description: "Logs.",
                action: new Func<bool, string>(since_reload =>
                {
                    runs++;
                    return "ok";
                }));

            (ToolExecutionPolicy.ToolCallResult result, ToolExecutionPolicy policy) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object> { [key: "since_reload"] = "maybe" });

            string text = Text(result: result);
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 0, actual: runs);
            StringAssert.Contains(expected: "'since_reload'", actual: text);
            StringAssert.Contains(expected: "must be true or false, not \"maybe\"", actual: text);
            StringAssert.DoesNotContain(expected: "System.", actual: text);
            StringAssert.DoesNotContain(expected: "schema", actual: text);
            Assert.AreEqual(expected: "arg-conversion", actual: policy.ExecutedTraces.Single().Source);
        }

        [Test]
        public async Task MissingRequiredArgument_IsNamedWithItsDescription_WithoutTheSchema()
        {
            DelegateLlmTool tool = new(name: "save_world", description: "Save.",
                action: new Func<string, string>(slot => "ok"));

            (ToolExecutionPolicy.ToolCallResult result, _) =
                await CallAsync(tool: tool, arguments: new Dictionary<string, object>());

            string text = Text(result: result);
            Assert.IsFalse(condition: result.Succeeded);
            StringAssert.Contains(expected: "missing required argument(s): slot", actual: text);
            StringAssert.Contains(expected: "slot (string)", actual: text);
            StringAssert.DoesNotContain(expected: "\"properties\"", actual: text);
        }

        [Test]
        public async Task MissingRequiredArgument_NextToAnUnknownKey_NamesBoth()
        {
            DelegateLlmTool tool = new(name: "execute_lua", description: "Lua.",
                action: new Func<string, string>(code => "ok"));

            (ToolExecutionPolicy.ToolCallResult result, _) =
                await CallAsync(tool: tool, arguments: new Dictionary<string, object> { [key: "source"] = "print(1)" });

            string text = Text(result: result);
            StringAssert.Contains(expected: "missing required argument(s): code", actual: text);
            StringAssert.Contains(expected: "Not its argument(s): source.", actual: text);
        }

        [Test]
        public void ReflectionConversionText_IsRewordedForTheModel()
        {
            string text = ToolExecutionPolicy.DescribeReflectionConversion(ex: new ArgumentException(
                message: "Object of type 'System.String' cannot be converted to type 'System.Boolean'."));

            StringAssert.Contains(expected: "text", actual: text);
            StringAssert.Contains(expected: "true or false", actual: text);
            StringAssert.DoesNotContain(expected: "System.", actual: text);
            Assert.IsNull(
                anObject: ToolExecutionPolicy.DescribeReflectionConversion(
                    ex: new InvalidOperationException(message: "world")));
        }

        [Test]
        public async Task SkillProxy_RepairsTheTargetsArguments_LikeTheDirectPath()
        {
            bool? received = null;
            DelegateLlmTool verdict = new(name: "submit_task_verdict", description: "Verdict",
                action: new Func<string, bool, string>((task_id, accepted) =>
                {
                    received = accepted;
                    return "{\"success\":true}";
                }));
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new[]
                { new SkillSet(name: "briefing", description: "", instructions: "", verdict) });
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new[] { proxy }, allowDuplicateToolCalls: false,
                roleId: "test");
            MEAI.ChatOptions options = new()
                { Tools = new List<MEAI.AITool> { ((IAIFunctionLlmTool)proxy).CreateAIFunction() } };

            ToolExecutionPolicy.ToolCallResult ran = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "call_skill_tool",
                    arguments: new Dictionary<string, object>
                    {
                        [key: "tool_name"] = "submit_task_verdict",
                        [key: "arguments_json"] = "{\"taskId\":\"t1\",\"accepted\":\"True\"}"
                    }), chatOptions: options, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult refused = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c2", name: "call_skill_tool",
                    arguments: new Dictionary<string, object>
                    {
                        [key: "tool_name"] = "submit_task_verdict",
                        [key: "arguments_json"] = "{\"task_id\":\"t2\",\"accept\":true}"
                    }), chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: ran.Succeeded, message: Text(result: ran));
            Assert.AreEqual(expected: true, actual: received);
            Assert.IsFalse(condition: refused.Succeeded);
            StringAssert.Contains(expected: "'accepted'", actual: Text(result: refused));
        }

        [Test]
        public async Task CutResult_StartsWithTheNote_AndTheToolsOwnAdvice()
        {
            AdvisingTool tool = new();
            ToolExecutionPolicy policy = new(logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 100 },
                originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: tool.Name,
                    arguments: new Dictionary<string, object> { [key: "count"] = 500L }),
                chatOptions: options, cancellationToken: CancellationToken.None);

            string text = Text(result: result);
            StringAssert.StartsWith(expected: "[Result cut: only the first 100 of 500 characters are below",
                actual: text);
            StringAssert.Contains(expected: "Pass a smaller count.", actual: text.Split(separator: '\n')[0]);
            StringAssert.Contains(expected: "500 chars total -> 100 shown", actual: text);
        }

        [Test]
        public async Task Advisory_UsesToolAdviceWhenAvailable()
        {
            AdvisingTool tool = new();
            (ToolExecutionPolicy.ToolCallResult result, _) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object> { [key: "count"] = 500L },
                settings: new CoreAISettingsOptions { ToolResultWarnChars = 400 });

            Assert.AreEqual(expected: new string(c: 'x', count: 500) +
                                     "\n[Result size: 500 characters. Pass a smaller count. Keep the same item.]",
                actual: Text(result: result));
        }

        [Test]
        public async Task CutResult_WithoutAdvice_CarriesTheGenericSentence()
        {
            DelegateLlmTool tool = new(name: "big", description: "Big.",
                action: (Func<string>)(() => new string(c: 'x', count: 300)));

            (ToolExecutionPolicy.ToolCallResult result, _) = await CallAsync(tool: tool,
                arguments: new Dictionary<string, object>(),
                settings: new CoreAISettingsOptions { MaxToolResultChars = 100 });

            StringAssert.Contains(expected: ToolExecutionPolicy.GenericCutAdvice,
                actual: Text(result: result).Split(separator: '\n')[0]);
        }

        [Test]
        public async Task RepeatedRead_RunsAgain_OnceTheHistoryWasTrimmed()
        {
            int reads = 0;
            DelegateLlmTool read = new(name: "get_source", description: "Read.",
                action: new Func<string, string>(mod_id =>
                {
                    reads++;
                    return "{\"success\":true}";
                }));
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new ILlmTool[] { read },
                allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { read.CreateAIFunction() } };

            async Task<ToolExecutionPolicy.BatchToolCallResult> Turn(string id)
            {
                return await policy.ExecuteBatchAsync(toolCalls: new List<MEAI.FunctionCallContent>
                {
                    new(callId: id, name: "get_source",
                        arguments: new Dictionary<string, object> { [key: "mod_id"] = "arena" })
                }, chatOptions: options, cancellationToken: CancellationToken.None);
            }

            await Turn(id: "a");
            ToolExecutionPolicy.BatchToolCallResult echo = await Turn(id: "b");
            policy.OnToolHistoryTrimmed(removedMessages: 2);
            await Turn(id: "c");

            Assert.IsTrue(condition: echo.AllDuplicates,
                message: "an echo while the earlier result is still in the history is a no-op");
            Assert.AreEqual(expected: 2, actual: reads,
                message: "after the trim the earlier result may be gone, so the read runs again");
        }

        [Test]
        public async Task WrappedDirectTool_SharesTheDirectCallsDuplicateSignature()
        {
            int runs = 0;
            DelegateLlmTool direct = new(name: "manage_mods", description: "Mods.",
                action: new Func<string, string, string>((action, mod_id) =>
                {
                    runs++;
                    return "{\"success\":true}";
                })) { IsMutating = true };
            DelegateLlmTool skillTool = new(name: "other", description: "Other.", action: (Func<string>)(() => "ok"));
            ILlmTool proxy = CallSkillToolLlmTool.Create(
                skills: new[] { new SkillSet(name: "s", description: "", instructions: "", skillTool) },
                () => new ILlmTool[] { direct });
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new[] { direct, proxy }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                    { direct.CreateAIFunction(), ((IAIFunctionLlmTool)proxy).CreateAIFunction() }
            };

            await policy.ExecuteBatchAsync(toolCalls: new List<MEAI.FunctionCallContent>
            {
                new(callId: "a", name: "manage_mods",
                    arguments: new Dictionary<string, object> { [key: "action"] = "reload", [key: "mod_id"] = "arena" })
            }, chatOptions: options, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult wrapped = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent>
                {
                    new(callId: "b", name: "call_skill_tool", arguments: new Dictionary<string, object>
                    {
                        [key: "tool_name"] = "manage_mods",
                        [key: "arguments_json"] = "{\"action\":\"reload\",\"mod_id\":\"arena\"}"
                    })
                }, chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1, actual: runs, message: "the wrapper is not a way around the duplicate guard");
            Assert.IsTrue(condition: wrapped.AllDuplicates);
        }

        [Test]
        public void CallSkillTool_IsOfferedOnlyWhileASkillHasTools_AlsoOnAnAuthoringRole()
        {
            AgentMemoryPolicy policy = new();
            policy.AddSkillForRole(roleId: "Modder",
                skill: SkillSet.FromTextContent(name: "Lua Modding", description: "Mods.", instructionsContent: "x"));
            policy.AddSkillForRole(roleId: "Author",
                skill: SkillSet.FromTextContent(name: "Notes", description: "Notes.", instructionsContent: "y"));
            policy.AddToolForRole(roleId: "Author",
                tool: new DelegateLlmTool(name: "manage_skills", description: "Skills.",
                    action: (Func<string>)(() => "ok")));

            string[] modder = policy.GetToolsForRole(roleId: "Modder").Select(t => t.Name).ToArray();
            CollectionAssert.Contains(collection: modder, actual: "read_skill");
            CollectionAssert.DoesNotContain(collection: modder, actual: "call_skill_tool",
                message: "instruction-only skills: a second door only");
            CollectionAssert.DoesNotContain(
                collection: policy.GetToolsForRole(roleId: "Author").Select(t => t.Name).ToArray(),
                actual: "call_skill_tool",
                message: "an authored skill lists only the role's own tools, which the role calls directly");

            policy.AddSkillForRole(roleId: "Modder", skill: new SkillSet(name: "Quiz", description: "Quiz.",
                instructions: "Ask.",
                new DelegateLlmTool(name: "spawn_quiz", description: "Quiz.", action: (Func<string>)(() => "ok"))));

            CollectionAssert.Contains(
                collection: policy.GetToolsForRole(roleId: "Modder").Select(t => t.Name).ToArray(),
                actual: "call_skill_tool", message: "a skill with tools brings it back");
            StringAssert.DoesNotContain(expected: "call_skill_tool",
                actual: SkillSet.BuildCatalog(skills: new[]
                    { SkillSet.FromTextContent(name: "Lua Modding", description: "Mods.", instructionsContent: "x") }));
        }

        [Test]
        public async Task CallToAnUnofferedSkillProxy_NamesTheDirectTool()
        {
            DelegateLlmTool direct = new(name: "manage_mods", description: "Mods.",
                action: new Func<string, string>(action => "ok"));
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new ILlmTool[] { direct },
                allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { direct.CreateAIFunction() } };

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "call_skill_tool",
                    arguments: new Dictionary<string, object>
                    {
                        [key: "tool_name"] = "manage_mods", [key: "arguments_json"] = "{\"action\":\"list\"}"
                    }), chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            StringAssert.Contains(expected: "Call manage_mods directly with the same arguments",
                actual: Text(result: result));
        }

        private sealed class AdvisingTool : ILlmTool, IAIFunctionLlmTool, ILlmToolResultCutAdvice
        {
            public string Name => "numbers";
            public string Description => "Numbers.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;

            public MEAI.AIFunction CreateAIFunction()
            {
                return MEAI.AIFunctionFactory.Create(
                    method: new Func<int, string>(count => new string(c: 'x', count: count)),
                    options: new MEAI.AIFunctionFactoryOptions { Name = Name, Description = Description });
            }

            public string AdviseOnCut(string functionName, IDictionary<string, object> arguments)
            {
                return "Pass a smaller count.\r\nKeep the same item.";
            }
        }
    }
}
#endif
