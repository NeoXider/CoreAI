using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Logging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

#if COREAI_LLM
using CoreAI.Infrastructure.Llm;
#endif

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Guards for the tool contract promises the docs made and the code did not keep. Every test here is written
    /// from the defect's point of view: a tool author builds behaviour on the promise and writes no defence of
    /// their own, which makes a divergence here more dangerous than an ordinary bug.
    /// </summary>
    public sealed class ToolContractPromisesEditModeTests
    {
        private sealed class StubSettings : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 3;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 3;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 4096;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.7f;
            public int MaxToolCallRetries => 3;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => true;
            public int MaxParallelToolCalls => 1;
            public int MaxToolResultChars { get; set; } = 8000;
            public ILlmAsyncMarshaler ToolInvocationMarshaler => PassThroughLlmAsyncMarshaler.Instance;
        }

        private sealed class StubTool : ILlmTool
        {
            public StubTool(string name, string schema = "{}")
            {
                Name = name;
                ParametersSchema = schema;
            }

            public string Name { get; }
            public string Description => "stub tool description";
            public string ParametersSchema { get; }
            public bool AllowDuplicates => false;
        }

        private const string CountSchema =
            "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"description\":\"How many\"}},\"required\":[\"count\"]}";

        // ==================== Defect 5: schema on the native channel ====================

        /// <summary>
        /// Two docs promised it: on the native channel the <c>ParametersSchema</c> text is not sent. The production
        /// path (<c>AppendStableRoleToolContract</c>) printed the schema of every tool regardless of the channel,
        /// and the model received two diverging definitions of the same tool.
        /// </summary>
        [Test]
        public void StableRoleContract_NativeChannel_CarriesNoTextualDefinitions()
        {
            ILlmTool[] tools = { new StubTool(name: "buy_item", schema: CountSchema) };

            string native = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "sys", roleTools: tools, settings: new StubSettings(), supportsNativeToolCalling: true);
            string textShaped = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "sys", roleTools: tools, settings: new StubSettings(), supportsNativeToolCalling: false);

            StringAssert.Contains(expected: "## Tool Contract", actual: native,
                message: "The calling rules stay in the prefix");
            StringAssert.DoesNotContain(expected: "Role tool definitions:", actual: native);
            StringAssert.DoesNotContain(expected: "schema:", actual: native);
            StringAssert.DoesNotContain(expected: "How many", actual: native,
                message: "A hand-written schema must not reach a native endpoint: the delegate-generated one does");

            StringAssert.Contains(expected: "Role tool definitions:", actual: textShaped);
            StringAssert.Contains(expected: "schema:", actual: textShaped);
            StringAssert.Contains(expected: "How many", actual: textShaped,
                message: "Text-shaped endpoints have no other channel for it");
        }

        /// <summary>
        /// The prefix has to be byte-stable for the sake of the prompt cache: skipping definitions depends only on
        /// the role and the channel, so two calls with the same inputs produce exactly the same text.
        /// </summary>
        [Test]
        public void StableRoleContract_NativeChannel_IsByteStable()
        {
            ILlmTool[] tools = { new StubTool(name: "z_tool", schema: CountSchema), new StubTool(name: "a_tool") };

            string first = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "sys", roleTools: tools, settings: new StubSettings(), supportsNativeToolCalling: true);
            // WHY Enumerable.Reverse and not tools.Reverse(): under C# 14 an array binds to the void
            // MemoryExtensions.Reverse(Span<T>), and the portable .NET build stops compiling.
            string second = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "sys", roleTools: Enumerable.Reverse(source: tools).ToArray(), settings: new StubSettings(),
                supportsNativeToolCalling: true);

            Assert.AreEqual(expected: first, actual: second);
        }

        // ==================== The prompt names only memory actions that exist ====================

        /// <summary>
        /// The memory hint offered <c>action "append" or "store"</c> and both memory tool descriptions began
        /// "Read, store, append, …", while <c>store</c> is not an action: a model that obeyed the prompt got
        /// "Unknown action" back, and the real <c>write</c> was never named. Every action word the hint and the two
        /// descriptions offer must be one <see cref="MemoryTool"/> accepts, and each description must name all of them.
        /// </summary>
        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task MemoryHintAndDescriptions_NameOnlyActionsTheMemoryToolAccepts(bool nativeChannel)
        {
            MemoryLlmTool memoryLlmTool = new();
            MemoryTool memoryTool = new(store: new InMemoryAgentMemoryStore(), roleId: "memory_contract_role",
                settings: new StubSettings());
            string contract = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "sys", roleTools: new ILlmTool[] { memoryLlmTool }, settings: new StubSettings(),
                supportsNativeToolCalling: nativeChannel);

            string memoryToolDescription = memoryTool.CreateAIFunction().Description;
            string[] validActions = await AcceptedMemoryActionsAsync(memoryTool: memoryTool);
            string[] hintActions = MemoryHintActions(contract: contract);
            string[] memoryToolActions = DescriptionActions(description: memoryToolDescription);
            string[] memoryLlmToolActions = DescriptionActions(description: memoryLlmTool.Description);

            Assert.LessOrEqual(arg1: memoryToolDescription.Length,
                arg2: AiToolContractPromptFormatter.ToolDescriptionMaxChars,
                message: "The MemoryTool description must fit the tool contract unclipped");
            Assert.LessOrEqual(arg1: memoryLlmTool.Description.Length,
                arg2: AiToolContractPromptFormatter.ToolDescriptionMaxChars,
                message:
                "The MemoryLlmTool description must fit the tool contract unclipped, or the text channel loses its tail");
            CollectionAssert.IsNotEmpty(collection: hintActions,
                message: "The memory hint must name the action it asks the model to call");
            CollectionAssert.IsSubsetOf(subset: validActions, superset: memoryToolActions,
                message: "The MemoryTool description must name every action the tool accepts");
            CollectionAssert.IsSubsetOf(subset: validActions, superset: memoryLlmToolActions,
                message: "The MemoryLlmTool description must name every action the tool accepts");

            foreach (string action in hintActions.Concat(second: memoryToolActions).Concat(second: memoryLlmToolActions)
                         .Distinct())
            {
                string result = await memoryTool.ExecuteAsync(
                    action: action, content: "fact to remember", old_text: "fact to remember", new_text: "fact kept");

                StringAssert.DoesNotContain(expected: "Unknown action", actual: result,
                    message: $"The prompt offers memory action '{action}', which the memory tool rejects");
            }
        }

        /// <summary>
        /// "Summarize the real tool result briefly for the user" made a host whose tool results are engine-only argue
        /// with its own role prompt. The contract tells the model to continue from the real result, on both channels.
        /// </summary>
        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public void StableRoleContract_AfterToolSuccess_ContinuesFromTheRealResult(bool nativeChannel)
        {
            string contract = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "sys", roleTools: new ILlmTool[] { new StubTool(name: "buy_item", schema: CountSchema) },
                settings: new StubSettings(), supportsNativeToolCalling: nativeChannel);

            StringAssert.Contains(
                expected:
                "After a tool succeeds, continue from its real result; do not claim results the tool did not return.",
                actual: contract);
            StringAssert.DoesNotContain(expected: "summarize the real tool result", actual: contract);
        }

        private static async Task<string[]> AcceptedMemoryActionsAsync(MemoryTool memoryTool)
        {
            string result = await memoryTool.ExecuteAsync(action: "no_such_memory_action");
            string error = Newtonsoft.Json.Linq.JObject.Parse(json: result).Value<string>(key: "Error") ?? "";
            StringAssert.Contains(expected: "Unknown action", actual: error,
                message:
                "Sanity: an action the tool does not know must answer \"Unknown action\", or this guard proves nothing");
            Match valid = Regex.Match(input: error, pattern: @"Valid actions:\s*(?<list>[a-z_, ]+)");
            Assert.IsTrue(condition: valid.Success,
                message: $"The unknown-action error must list the valid actions: {error}");
            return valid.Groups[groupname: "list"].Value
                .Split(separator: new[] { ',' }, options: StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.Trim())
                .Where(a => a.Length > 0)
                .ToArray();
        }

        private static string[] MemoryHintActions(string contract)
        {
            string[] lines = contract.Split(separator: '\n').Select(l => l.Trim()).ToArray();
            string hint = lines.FirstOrDefault(l =>
                l.StartsWith(value: "Memory:", comparisonType: StringComparison.Ordinal));
            Assert.IsNotNull(anObject: hint,
                message: "The memory hint is added whenever the memory tool is registered");

            List<string> actions = Regex.Matches(input: hint, pattern: "\"(?<word>[^\"]+)\"")
                .Cast<Match>()
                .Select(m => m.Groups[groupname: "word"].Value)
                .ToList();
            foreach (string example in lines.Where(l => l.Contains(value: "\"name\":\"memory\"")))
                actions.AddRange(collection: Regex.Matches(input: example, pattern: "\"action\":\"(?<word>[^\"]+)\"")
                    .Cast<Match>()
                    .Select(m => m.Groups[groupname: "word"].Value));

            return actions.Distinct().ToArray();
        }

        /// <summary>
        /// Action words a memory tool description offers: an opening list ("Read, write, … persistent memory …")
        /// and/or the first word of each clause of an "Actions:" sentence. At least one of the two must be present.
        /// </summary>
        private static string[] DescriptionActions(string description)
        {
            description ??= "";
            Match lead = Regex.Match(input: description, pattern: @"^(?<list>[^.]*?)\s+(?:the\s+)?persistent memory\b");
            Match sentence = Regex.Match(input: description, pattern: @"Actions:\s*(?<clauses>.*)$",
                options: RegexOptions.Singleline);
            Assert.IsTrue(condition: lead.Success || sentence.Success,
                message:
                $"The description must name its actions, as an opening list or an 'Actions:' sentence: {description}");

            List<string> actions = new();
            if (lead.Success)
                foreach (string item in Regex.Split(input: lead.Groups[groupname: "list"].Value,
                             pattern: @",\s*(?:or\s+)?|\s+or\s+"))
                {
                    string word = item.Trim().ToLowerInvariant();
                    if (word.Length == 0) continue;

                    Assert.That(actual: word, expression: Does.Match(pattern: "^[a-z_]+$"),
                        message: $"Every item of the description's action list must be one action word, got '{item}'");
                    actions.Add(item: word);
                }

            if (sentence.Success)
                foreach (string clause in sentence.Groups[groupname: "clauses"].Value.Split(separator: ';'))
                {
                    Match first = Regex.Match(input: clause, pattern: @"^\s*(?<word>[a-z_]+)\b");
                    Assert.IsTrue(condition: first.Success,
                        message: $"Each 'Actions:' clause must start with its action: '{clause}'");
                    actions.Add(item: first.Groups[groupname: "word"].Value);
                }

            return actions.Distinct().ToArray();
        }

#if COREAI_LLM
        private static ToolExecutionPolicy MakePolicy(StubSettings settings, params ILlmTool[] tools)
        {
            return new ToolExecutionPolicy(logger: NullLog.Instance, settings: settings, originalTools: tools,
                allowDuplicateToolCalls: false, roleId: "Tester");
        }

        private static MEAI.ChatOptions OptionsFor(params MEAI.AIFunction[] functions)
        {
            return new MEAI.ChatOptions { Tools = functions.Cast<MEAI.AITool>().ToList() };
        }

        private static MEAI.AIFunction Function(string name, Delegate body)
        {
            return MEAI.AIFunctionFactory.Create(method: body,
                options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = name });
        }

        // ==================== Defect 8: classification without stack frames ====================

        /// <summary>
        /// A tool body (not a delegate, an ordinary function with no exception boundary) changes the world and
        /// throws an exception "shaped like a conversion". It used to be classified as an argument binding failure
        /// ("the tool was never invoked", retry-safe) - under IL2CPP any body failure would look exactly like that.
        /// Now anything that escapes the call is "invoked", and the trace stops decorators repeating the mutation.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_BodyThrowsConversionShapedException_IsRecordedAsInvoked()
        {
            int sideEffects = 0;
            MEAI.AIFunction grant = Function(name: "grant_item", body: (Func<int, string>)(count =>
            {
                sideEffects += count;
                throw new FormatException(message: "Input string was not in a correct format.");
            }));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings(),
                new StubTool(name: "grant_item", schema: CountSchema));

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "grant_item",
                    arguments: new Dictionary<string, object> { [key: "count"] = 2 }),
                chatOptions: OptionsFor(grant), cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 2, actual: sideEffects, message: "Sanity: the body ran and mutated state");
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "native", actual: policy.ExecutedTraces[index: 0].Source,
                message:
                "An exception escaping the invocation is an INVOKED call; a never-invoked verdict here would " +
                "let the retry/fallback decorators execute the mutation a second time");
            Assert.IsTrue(
                condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(trace: policy.ExecutedTraces[index: 0]));
            StringAssert.Contains(expected: "Expected parameters: count (integer, required)",
                actual: result.Result.Result.ToString(),
                message:
                "The parameter hint is still appended by exception shape — it is text for the model, not a verdict");
        }

        /// <summary>
        /// MEAI rejects an unconvertible argument before the body runs. The trace conservatively counts the boundary
        /// as invoked: our own reflection binding check does not duplicate MEAI's mechanism.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_UnconvertibleArgument_IsRejectedBeforeInvocation()
        {
            int sideEffects = 0;
            MEAI.AIFunction grant = Function(name: "grant_item", body: (Func<int, string>)(count =>
            {
                sideEffects += count;
                return "ok";
            }));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings(),
                new StubTool(name: "grant_item", schema: CountSchema));

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "grant_item",
                    arguments: new Dictionary<string, object> { [key: "count"] = "many" }),
                chatOptions: OptionsFor(grant), cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 0, actual: sideEffects,
                message: "The body must not run when the arguments cannot bind");
            Assert.IsFalse(condition: result.Succeeded);
            // WHY this now expects the structural preflight and not MEAI's own rejection: the arguments
            // are checked against the method's parameter types BEFORE the invocation boundary, so this
            // failure genuinely proves the body was never entered — which a failure thrown across MEAI's
            // boundary never could. The weaker "native"/possibly-invoked shape is still what a failure
            // INSIDE MEAI produces; it is pinned by the tests around this one.
            Assert.AreEqual(expected: "arg-conversion", actual: policy.ExecutedTraces[index: 0].Source);
            Assert.IsFalse(
                condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(trace: policy.ExecutedTraces[index: 0]),
                message: "A structural rejection happens before invocation, so a retry cannot repeat a mutation.");
            string text = result.Result.Result.ToString();
            StringAssert.Contains(expected: "count", actual: text);
            StringAssert.Contains(expected: "must be a whole number, not \"many\"", actual: text);
        }

        /// <summary>
        /// The <see cref="DelegateLlmTool"/> boundary no longer reads the stack: any body exception, synchronous or
        /// after the first await, becomes an <c>Error: ...</c> result.
        /// </summary>
        [Test]
        public async Task DelegateLlmTool_BodyExceptions_BecomeErrorResults_WithoutStackInspection()
        {
            DelegateLlmTool syncTool = new(name: "sync_tool", description: "throws synchronously",
                action: (Func<string>)(() => throw new InvalidCastException(message: "sync boom")));
            DelegateLlmTool asyncTool = new(name: "async_tool", description: "throws after an await",
                action: (Func<Task<string>>)(async () =>
                {
                    await Task.Yield();
                    throw new FormatException(message: "async boom");
                }));

            object syncResult = await syncTool.CreateAIFunction()
                .InvokeAsync(arguments: new MEAI.AIFunctionArguments(), cancellationToken: CancellationToken.None);
            object asyncResult = await asyncTool.CreateAIFunction()
                .InvokeAsync(arguments: new MEAI.AIFunctionArguments(), cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: "Error: sync boom", actual: syncResult?.ToString());
            Assert.AreEqual(expected: "Error: async boom", actual: asyncResult?.ToString());
        }

        /// <summary>
        /// The same verdict for a delegate tool as for a raw function: an unconvertible argument is rejected by the
        /// structural preflight, so the trace is <c>arg-conversion</c> and counts as never-invoked.
        /// <para>
        /// WHY this test previously expected <c>native</c>/invoked and that expectation was wrong: it was written
        /// during the interim state where the argument-vs-body distinction had been deleted OUTRIGHT. That deletion
        /// was right about the old mechanism - the verdict was guessed by hunting for the delegate's method in the
        /// exception stack, and IL2CPP/WebGL strips those frames, so an exception FROM THE BODY was read as "never
        /// invoked" and retry decorators replayed a turn that had already changed the world. But the distinction did
        /// not stay deleted: it came back as <c>TryBindArgumentsStructurally</c>, which runs MEAI's own coercion
        /// standalone BEFORE the invocation boundary and therefore PROVES the body was never entered instead of
        /// inferring it from a stack. Keeping the interim expectation would have pinned the strictly worse outcome -
        /// a turn that executed nothing being reported as "a tool ran", which blocks retry and fallback.
        /// </para>
        /// <para>
        /// What this case adds over the raw-function one next to it: a delegate tool is invoked through
        /// <c>DelegateExceptionBoundaryAIFunction</c>, a <c>DelegatingAIFunction</c> wrapper. The preflight can only
        /// prove anything while <c>UnderlyingMethod</c> and <c>JsonSerializerOptions</c> reach it through that
        /// wrapper; if a future wrapper stopped forwarding them the preflight would silently fall back to the
        /// conservative verdict, and this test is what notices.
        /// </para>
        /// </summary>
        [Test]
        public async Task DelegateLlmTool_ArgumentCoercionFailure_IsRejectedBeforeInvocation()
        {
            int sideEffects = 0;
            DelegateLlmTool tool = new(name: "grant_items", description: "Grant items.",
                action: (Func<int, string>)(count =>
                {
                    sideEffects += count;
                    return "ok";
                }));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings(), tool);
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { tool.CreateAIFunction() }
            };

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "grant_items",
                    arguments: new Dictionary<string, object> { [key: "count"] = "not-an-integer" }),
                chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 0, actual: sideEffects,
                message: "Sanity: the argument really is rejected before the body");
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "arg-conversion", actual: policy.ExecutedTraces[index: 0].Source,
                message:
                "The preflight must see through the delegate's exception-boundary wrapper to UnderlyingMethod");
            Assert.IsFalse(
                condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(trace: policy.ExecutedTraces[index: 0]),
                message: "Nothing ran, so a later 429 must stay retryable and failover-eligible");
        }

        // ==================== Defect 6: the result "verbatim" ====================

        /// <summary>
        /// Truncation at <c>MaxToolResultChars</c> must be visible to the model as an explicit marker carrying the original length.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_OversizedResult_IsTruncatedWithVisibleMarker()
        {
            string payload = new(c: 'x', count: 500);
            MEAI.AIFunction big = Function(name: "big", body: (Func<string>)(() => payload));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings { MaxToolResultChars = 100 });

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "big",
                    arguments: new Dictionary<string, object>()),
                chatOptions: OptionsFor(big), cancellationToken: CancellationToken.None);

            string text = result.Result.Result.ToString();
            Assert.IsTrue(condition: result.Succeeded);
            StringAssert.StartsWith(expected: "[Result cut: only the first 100 of 500 characters are below",
                actual: text,
                message: "The model reads the note before the cut text, not after it");
            StringAssert.Contains(expected: "\n" + new string(c: 'x', count: 100) + "\n", actual: text);
            StringAssert.Contains(expected: ToolExecutionPolicy.TruncatedResultMarker, actual: text);
            StringAssert.Contains(expected: "500 chars total -> 100 shown", actual: text,
                message: "The model must be told how much it is NOT seeing");
        }

        [Test]
        public async Task ExecuteSingle_CameraImage_SurvivesTextLimitForImageLifting()
        {
            string payload = "{\"ok\":true,\"dataUrl\":\"data:image/jpeg;base64," +
                             new string(c: 'A', count: 500) + "\"}";
            MEAI.AIFunction camera = Function(name: "camera_capture", body: (Func<string>)(() => payload));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings { MaxToolResultChars = 100 });

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "camera-call", name: "camera_capture",
                    arguments: new Dictionary<string, object>()),
                chatOptions: OptionsFor(camera), cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: payload, actual: result.Result.Result.ToString(),
                message: "The policy must leave the data URL intact for the next provider image message");
            StringAssert.DoesNotContain(expected: "dataUrl", actual: policy.ExecutedTraces[index: 0].Detail,
                message: "Image bytes should stay out of the text trace");
        }

        /// <summary>
        /// An empty result is not replaced by an invented "Success" with an execution message: the envelope says
        /// <c>empty:true</c> outright, so the model can tell "nothing to say" apart from an answer.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_EmptyResult_IsAnHonestEmptyEnvelope()
        {
            MEAI.AIFunction silent = Function(name: "silent", body: (Func<string>)(() => "   "));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings());

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "silent",
                    arguments: new Dictionary<string, object>()),
                chatOptions: OptionsFor(silent), cancellationToken: CancellationToken.None);

            Newtonsoft.Json.Linq.JObject json =
                Newtonsoft.Json.Linq.JObject.Parse(json: result.Result.Result.ToString());
            Assert.IsTrue(condition: result.Succeeded, message: "An empty result is not a failure signal");
            Assert.IsTrue(condition: json.Value<bool>(key: "empty"));
            Assert.IsTrue(condition: json.Value<bool>(key: "ok"));
            Assert.IsNull(anObject: json[propertyName: "Success"],
                message: "No invented payload key that a tool never returned");
        }

        /// <summary>
        /// Everything else reaches the model verbatim, including a refusal from the tool, so that it can fix it.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_NormalResult_ReachesTheModelVerbatim()
        {
            const string refusal =
                "{\"ok\":false,\"error\":\"not_enough_materials\",\"missing\":[{\"item_id\":\"iron\"}]}";
            MEAI.AIFunction craft = Function(name: "craft", body: (Func<string>)(() => refusal));
            ToolExecutionPolicy policy = MakePolicy(settings: new StubSettings());

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "craft",
                    arguments: new Dictionary<string, object>()),
                chatOptions: OptionsFor(craft), cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: refusal, actual: result.Result.Result.ToString());
        }
#endif
    }
}
