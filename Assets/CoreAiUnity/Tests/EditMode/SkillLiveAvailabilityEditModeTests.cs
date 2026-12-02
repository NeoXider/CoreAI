using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;
using Newtonsoft.Json.Linq;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// A skill catalog that changes while the game is running: a skill authored, revised or deleted
    /// mid-session, and a tool call that was already resolved when the catalog moved underneath it.
    /// <para>
    /// WHY these are pinned separately from <see cref="SkillSectionDisclosureEditModeTests"/>: that suite
    /// asks what one fixed catalog answers. The dangerous case is the catalog CHANGING - the model reads a
    /// skill, the host publishes a new version of it, and the pending call must still run the body it was
    /// bound to. A call silently executed by a different tool body with the same name is the worst
    /// possible outcome here, because the model gets a plausible answer from the wrong code and nothing
    /// anywhere reports an error.
    /// </para>
    /// <para>
    /// Preparation is checked too: it must go through the ASYNC store surface only. A synchronous store
    /// call inside an LLM turn parks the frame, and on a WebGL player - one thread, no pool - that is a
    /// permanent freeze rather than a stall.
    /// </para>
    /// </summary>
    public sealed class SkillLiveAvailabilityEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread
        /// (Assert.ThrowsAsync/CatchAsync does exactly that). Under Unity's SynchronizationContext the
        /// awaited continuation is posted back to the very thread the wait is holding, and the whole
        /// EditMode run hangs at this fixture with no results file - not a failure, silence.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        private static DelegateLlmTool Tool(string name, Func<string> body)
        {
            return new DelegateLlmTool(name: name, description: "Test tool: " + name, action: body);
        }

        private static SkillSet MultiDocSkill(string name, string entryBody, string referenceBody,
            params ILlmTool[] tools)
        {
            return SkillSet.FromTextParts(name: name, description: name + " description",
                namedParts: new[]
                {
                    new KeyValuePair<string, string>(key: "SKILL.md", value: entryBody),
                    new KeyValuePair<string, string>(key: "references/api.md", value: referenceBody)
                },
                tools: tools);
        }

        private static async Task<JObject> ReadSkillAsync(ILlmTool readSkill, string skillName,
            string section = null, bool all = false)
        {
            Dictionary<string, object> args = new()
            {
                [key: "skill_name"] = skillName,
                [key: "all"] = all
            };
            if (section != null) args[key: "section"] = section;

            object result = await ((IAIFunctionLlmTool)readSkill).CreateAIFunction()
                .InvokeAsync(arguments: new Microsoft.Extensions.AI.AIFunctionArguments(arguments: args),
                    cancellationToken: CancellationToken.None);
            return JObject.Parse(json: result?.ToString() ?? "{}");
        }

        private static bool TryResolve(ILlmTool callSkillTool, string toolName,
            out ResolvedLlmToolInvocation invocation, out string error)
        {
            return ((IResolvedLlmToolCallProvider)callSkillTool).TryResolveInvocation(
                arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = toolName,
                    [key: "arguments_json"] = "{}"
                },
                invocation: out invocation, error: out error);
        }

        // ============ the catalog changes while the session runs ============

        [Test]
        public async Task ASkillAddedMidSession_BecomesReadableAndCallableWithoutRebuildingTheTools()
        {
            MutableSkillCatalog catalog = new();
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: catalog);
            ILlmTool callSkillTool = CallSkillToolLlmTool.Create(skills: catalog);

            JObject before = await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz");
            Assert.IsFalse(condition: before[propertyName: "success"].Value<bool>(),
                message: "the skill does not exist yet");

            catalog.AddOrReplace(skill: MultiDocSkill(name: "Quiz", entryBody: "ENTRY_BODY",
                referenceBody: "REFERENCE_BODY",
                Tool(name: "ask_question", () => "asked")));

            JObject after = await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz");
            Assert.IsTrue(condition: after[propertyName: "success"].Value<bool>(),
                message: "the meta tools read the live catalog, so a skill published mid-session is visible " +
                         "without rebuilding the agent");
            StringAssert.Contains(expected: "ENTRY_BODY", actual: after[propertyName: "instructions"].Value<string>());
            CollectionAssert.Contains(collection: after[propertyName: "sections"].ToObject<string[]>(),
                actual: "references/api.md");

            Assert.IsTrue(
                condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question",
                    invocation: out ResolvedLlmToolInvocation call, error: out string error),
                message: "resolve failed: " + error);
            Assert.AreEqual(expected: "asked",
                actual: (await call.InvokeAsync(cancellationToken: CancellationToken.None))?.ToString());
        }

        [Test]
        public async Task ASkillRemovedMidSession_StopsBeingReadableAndCallable_WithoutThrowing()
        {
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: MultiDocSkill(name: "Quiz", entryBody: "ENTRY_BODY",
                referenceBody: "REFERENCE_BODY",
                Tool(name: "ask_question", () => "asked")));
            catalog.AddOrReplace(skill: MultiDocSkill(name: "Grading", entryBody: "GRADE_BODY",
                referenceBody: "GRADE_REFERENCE",
                Tool(name: "grade_answer", () => "graded")));
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: catalog);
            ILlmTool callSkillTool = CallSkillToolLlmTool.Create(skills: catalog);

            Assert.IsTrue(condition: catalog.Remove(name: "Quiz"));

            JObject read = await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz");
            Assert.IsFalse(condition: read[propertyName: "success"].Value<bool>());
            CollectionAssert.DoesNotContain(collection: read[propertyName: "available"].ToObject<string[]>(),
                actual: "Quiz");
            CollectionAssert.Contains(collection: read[propertyName: "available"].ToObject<string[]>(),
                actual: "Grading",
                message: "removing one skill must not take the rest of the catalog with it");

            // WHY not an exception: a withdrawn tool is an ordinary tool RESULT for the model, which can
            // then choose something else. An exception here would abort the whole turn instead.
            Assert.IsFalse(condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question",
                invocation: out _, error: out string error));
            StringAssert.Contains(expected: "ask_question", actual: error);

            Assert.IsTrue(condition: TryResolve(callSkillTool: callSkillTool, toolName: "grade_answer",
                invocation: out ResolvedLlmToolInvocation survivor, error: out _));
            Assert.AreEqual(expected: "graded",
                actual: (await survivor.InvokeAsync(cancellationToken: CancellationToken.None))?.ToString());
        }

        [Test]
        public async Task AResolvedCall_RunsTheBodyItWasBoundTo_EvenAfterTheNameIsReboundToAnother()
        {
            // WHY this is the sharp edge: two skills may legitimately expose the same tool name over
            // time (a revision, a replacement pack). A call resolved against the OLD catalog must not be
            // completed by the NEW body - the model would get a plausible answer produced by code it
            // never asked for, and nothing would report an error.
            int oldBodyRuns = 0;
            int newBodyRuns = 0;
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: MultiDocSkill(name: "Quiz", entryBody: "OLD_ENTRY",
                referenceBody: "OLD_REFERENCE",
                Tool(name: "ask_question", () =>
                {
                    oldBodyRuns++;
                    return "old-body";
                })));
            ILlmTool callSkillTool = CallSkillToolLlmTool.Create(skills: catalog);

            Assert.IsTrue(
                condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question",
                    invocation: out ResolvedLlmToolInvocation pending, error: out string error),
                message: "resolve failed: " + error);

            catalog.AddOrReplace(skill: MultiDocSkill(name: "Quiz", entryBody: "NEW_ENTRY",
                referenceBody: "NEW_REFERENCE",
                Tool(name: "ask_question", () =>
                {
                    newBodyRuns++;
                    return "new-body";
                })));

            Assert.AreEqual(expected: "old-body",
                actual: (await pending.InvokeAsync(cancellationToken: CancellationToken.None))?.ToString(),
                message: "the pending call carries its own binding; a later catalog version cannot claim it");
            Assert.AreEqual(expected: 1, actual: oldBodyRuns);
            Assert.AreEqual(expected: 0, actual: newBodyRuns, message: "the replacement body must not have run at all");

            // A call resolved AFTER the swap does get the new body - the catalog really did change.
            Assert.IsTrue(condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question",
                invocation: out ResolvedLlmToolInvocation fresh, error: out _));
            Assert.AreEqual(expected: "new-body",
                actual: (await fresh.InvokeAsync(cancellationToken: CancellationToken.None))?.ToString());
            Assert.AreEqual(expected: 1, actual: newBodyRuns);
        }

        [Test]
        public async Task AResolvedCall_SurvivesTheRemovalOfItsSkill_AndCancelsBeforeEnteringTheBody()
        {
            int runs = 0;
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: MultiDocSkill(name: "Quiz", entryBody: "ENTRY", referenceBody: "REFERENCE",
                Tool(name: "ask_question", () =>
                {
                    runs++;
                    return "asked";
                })));
            ILlmTool callSkillTool = CallSkillToolLlmTool.Create(skills: catalog);

            Assert.IsTrue(condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question",
                invocation: out ResolvedLlmToolInvocation pending, error: out _));
            Assert.IsTrue(condition: catalog.Remove(name: "Quiz"));

            // The binding outlives the catalog entry: the queued call finishes with the body it named.
            Assert.AreEqual(expected: "asked",
                actual: (await pending.InvokeAsync(cancellationToken: CancellationToken.None))?.ToString());
            Assert.AreEqual(expected: 1, actual: runs);

            Assert.IsFalse(
                condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question", invocation: out _,
                    error: out _),
                message: "a NEW resolve after the removal must fail - the tool is gone from the catalog");

            // And a cancelled queued call must not enter the body at all.
            catalog.AddOrReplace(skill: MultiDocSkill(name: "Quiz", entryBody: "ENTRY", referenceBody: "REFERENCE",
                Tool(name: "ask_question", () =>
                {
                    runs++;
                    return "asked";
                })));
            Assert.IsTrue(condition: TryResolve(callSkillTool: callSkillTool, toolName: "ask_question",
                invocation: out ResolvedLlmToolInvocation cancelled, error: out _));
            using CancellationTokenSource cts = new();
            cts.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await cancelled.InvokeAsync(cancellationToken: cts.Token));
            Assert.AreEqual(expected: 1, actual: runs,
                message: "cancellation is honoured before any tool body is entered");
        }

        // ============ multi-document skills across a mid-session revision ============

        [Test]
        public async Task RevisingTheMainDocumentMidSession_KeepsTheReferenceDocumentsAddressable()
        {
            MutableSkillCatalog catalog = new();
            SyncIsForbiddenSkillStore store = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: catalog);

            SkillSet original = MultiDocSkill(name: "Quiz", entryBody: "OLD_ENTRY", referenceBody: "REFERENCE_BODY");
            store.Seed(record: new SkillRecord(id: original.Name, description: original.Description,
                instructions: original.Instructions,
                toolNames: original.ToolNames, sections: original.Sections));
            await coordinator.RehydrateFromStoreAsync();

            SkillAuthoringResult updated = await coordinator.UpdateAsync(id: "Quiz", description: null,
                instructions: "NEW_ENTRY", toolNames: null);
            Assert.IsTrue(condition: updated.Success, message: updated.Message);
            Assert.AreEqual(expected: 1, actual: updated.Record.Version, message: "an update bumps the revision");

            JObject entry = await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz");
            Assert.AreEqual(expected: "SKILL.md", actual: entry[propertyName: "section"].Value<string>(),
                message: "the main document is still handed back whole, as the entry document");
            Assert.AreEqual(expected: "NEW_ENTRY", actual: entry[propertyName: "instructions"].Value<string>());
            Assert.That(actual: entry[propertyName: "instructions"].Value<string>(),
                expression: Does.Not.Contain(expected: "REFERENCE_BODY"),
                message: "a reference document must not arrive with the entry one");

            JObject reference =
                await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz", section: "references/api.md");
            Assert.IsTrue(condition: reference[propertyName: "success"].Value<bool>());
            Assert.AreEqual(expected: "REFERENCE_BODY", actual: reference[propertyName: "instructions"].Value<string>(),
                message: "revising the main document must not drop or rewrite the references");

            JObject all = await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz", all: true);
            StringAssert.Contains(expected: "NEW_ENTRY", actual: all[propertyName: "instructions"].Value<string>());
            StringAssert.Contains(expected: "REFERENCE_BODY",
                actual: all[propertyName: "instructions"].Value<string>());
        }

        // ============ preparation: async only, and cancellable ============

        /// <summary>
        /// A store whose synchronous surface is a trap: every sync member counts itself and throws. Any
        /// synchronous store call from an async path is a parked frame, so the double turns it into a
        /// loud failure instead of a slow one. The async surface is implemented natively - deliberately
        /// NOT through <see cref="InlineAsyncSkillStoreAdapter"/>, which would satisfy the async contract
        /// by calling the very sync members under test.
        /// </summary>
        private sealed class SyncIsForbiddenSkillStore : ISkillStore, IAsyncSkillStore
        {
            private SynchronizationContext _previousSynchronizationContext;

            /// <summary>
            /// WHY: a test here waits on a Task from the calling thread (Assert.ThrowsAsync/CatchAsync, or
            /// a blocking read of a Task local). Under Unity's SynchronizationContext the awaited
            /// continuation is posted back to the very thread the wait is holding, and the EditMode batch
            /// stops with no results file - silence, not a failure.
            /// </summary>
            [SetUp]
            public void DetachSynchronizationContext()
            {
                _previousSynchronizationContext = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(syncContext: null);
            }

            [TearDown]
            public void RestoreSynchronizationContext()
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
            }

            private readonly Dictionary<string, SkillRecord> _records = new(comparer: StringComparer.OrdinalIgnoreCase);
            private readonly Func<CancellationToken, Task> _beforeList;

            internal SyncIsForbiddenSkillStore(Func<CancellationToken, Task> beforeList = null)
            {
                _beforeList = beforeList;
            }

            internal int SyncCalls { get; private set; }

            internal void Seed(SkillRecord record)
            {
                _records[key: record.Id] = record;
            }

            private Exception Blocked(string member)
            {
                SyncCalls++;
                return new InvalidOperationException(
                    message: $"Synchronous {member} reached from an async path; that parks the frame.");
            }

            public void Save(SkillRecord record)
            {
                throw Blocked(member: nameof(Save));
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                throw Blocked(member: nameof(TryLoad));
            }

            public IReadOnlyList<SkillRecord> List()
            {
                throw Blocked(member: nameof(List));
            }

            public void Delete(string id)
            {
                throw Blocked(member: nameof(Delete));
            }

            public Task<SkillRecord> LoadAsync(string id, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = (id ?? "").Trim();
                return Task.FromResult(result: _records.TryGetValue(key: key, value: out SkillRecord record)
                    ? Copy(record: record)
                    : null);
            }

            public async Task<IReadOnlyList<SkillRecord>> ListAsync(CancellationToken cancellationToken = default)
            {
                if (_beforeList != null) await _beforeList(arg: cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                List<SkillRecord> all = new(capacity: _records.Count);
                foreach (SkillRecord record in _records.Values) all.Add(item: Copy(record: record));

                return all.AsReadOnly();
            }

            public async Task<TResult> MutateAndPublishAsync<TResult>(string id,
                Func<SkillRecord, SkillStoreMutation<TResult>> prepare,
                Func<TResult, CancellationToken, Task> publish, ILlmAsyncMarshaler callbackContext,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = (id ?? "").Trim();
                _records.TryGetValue(key: key, value: out SkillRecord current);
                SkillStoreMutation<TResult> mutation = prepare(arg: Copy(record: current));
                cancellationToken.ThrowIfCancellationRequested();
                if (mutation.Save)
                    _records[key: key] = Copy(record: mutation.Record);
                else if (mutation.Delete) _records.Remove(key: key);

                if (publish != null) await publish(arg1: mutation.Result, arg2: CancellationToken.None);

                return mutation.Result;
            }

            private static SkillRecord Copy(SkillRecord record)
            {
                return record == null
                    ? null
                    : new SkillRecord(id: record.Id, description: record.Description, instructions: record.Instructions,
                        toolNames: record.ToolNames,
                        version: record.Version, sections: record.Sections);
            }
        }

        [Test]
        public void PreparationRefusesAStoreWithoutAnAsyncSurface_InsteadOfBlockingOnIt()
        {
            // WHY loud: the alternative is a silent fallback to the synchronous store, i.e. file IO inside
            // an LLM turn. A host that knowingly wires a fast in-memory store opts in with
            // InlineAsyncSkillStoreAdapter, and the message says so.
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: new SyncOnlySkillStore(),
                versionStore: new MemoryLuaScriptVersionStore(), _ => null,
                callbackContext: PassThroughLlmAsyncMarshaler.Instance);

            InvalidOperationException refusal =
                Assert.ThrowsAsync<InvalidOperationException>(async () => await coordinator.RehydrateFromStoreAsync());
            StringAssert.Contains(expected: "InlineAsync", actual: refusal.Message);
        }

        private sealed class SyncOnlySkillStore : ISkillStore
        {
            private SynchronizationContext _previousSynchronizationContext;

            /// <summary>
            /// WHY: a test here waits on a Task from the calling thread (Assert.ThrowsAsync/CatchAsync, or
            /// a blocking read of a Task local). Under Unity's SynchronizationContext the awaited
            /// continuation is posted back to the very thread the wait is holding, and the EditMode batch
            /// stops with no results file - silence, not a failure.
            /// </summary>
            [SetUp]
            public void DetachSynchronizationContext()
            {
                _previousSynchronizationContext = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(syncContext: null);
            }

            [TearDown]
            public void RestoreSynchronizationContext()
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
            }

            public void Save(SkillRecord record)
            {
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                record = null;
                return false;
            }

            public IReadOnlyList<SkillRecord> List()
            {
                return Array.Empty<SkillRecord>();
            }

            public void Delete(string id)
            {
            }
        }

        [Test]
        public void PreparationIsCancellable_BeforeItTouchesTheCatalog()
        {
            MutableSkillCatalog catalog = new();
            SyncIsForbiddenSkillStore store = new();
            store.Seed(record: new SkillRecord(id: "Quiz", description: "d", instructions: "body",
                toolNames: Array.Empty<string>()));
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);

            using CancellationTokenSource cts = new();
            cts.Cancel();

            Assert.CatchAsync<OperationCanceledException>(async () =>
                await coordinator.RehydrateFromStoreAsync(cancellationToken: cts.Token));
            Assert.IsNull(anObject: catalog.Get(name: "Quiz"),
                message: "a cancelled preparation must leave the live catalog exactly as it was");
        }

        [Test]
        public async Task PreparationCancelledMidRead_PublishesNothing()
        {
            // WHY mid-read and not just pre-cancelled: the pre-cancelled case never reaches the store at
            // all. The interesting one is a token that fires while the batch is being read - a partial
            // hydration published into the live catalog would leave the agent with half a skill set.
            MutableSkillCatalog catalog = new();
            CancellationTokenSource cts = new();
            bool cancelledOnce = false;
            SyncIsForbiddenSkillStore store = new(_ =>
            {
                // Only the FIRST read is interrupted; the retry below must find a healthy store.
                if (!cancelledOnce)
                {
                    cancelledOnce = true;
                    cts.Cancel();
                }

                return Task.CompletedTask;
            });
            store.Seed(record: new SkillRecord(id: "Quiz", description: "d", instructions: "body",
                toolNames: Array.Empty<string>()));
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);

            Assert.CatchAsync<OperationCanceledException>(async () =>
                await coordinator.RehydrateFromStoreAsync(cancellationToken: cts.Token));
            Assert.IsNull(anObject: catalog.Get(name: "Quiz"));
            cts.Dispose();

            // The coordinator is still usable afterwards: a cancelled preparation is not a broken one.
            using CancellationTokenSource fresh = new();
            Assert.AreEqual(expected: 1,
                actual: await coordinator.RehydrateFromStoreAsync(cancellationToken: fresh.Token));
            Assert.IsNotNull(anObject: catalog.Get(name: "Quiz"));
        }

        [Test]
        public async Task RestartRehydratesEveryDocumentOfAMultiDocumentSkill()
        {
            // WHY through the store and a brand-new catalog: this is the restart path. A skill that comes
            // back with only its entry document reads as "the references were never written", and the
            // model silently loses half of what it was taught.
            SyncIsForbiddenSkillStore store = new();
            MutableSkillCatalog first = new();
            SkillAuthoringCoordinator authoring = new(catalog: first, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);

            SkillSet original = MultiDocSkill(name: "Quiz", entryBody: "ENTRY_BODY", referenceBody: "REFERENCE_BODY");
            store.Seed(record: new SkillRecord(id: original.Name, description: original.Description,
                instructions: original.Instructions,
                toolNames: original.ToolNames, sections: original.Sections));
            await authoring.RehydrateFromStoreAsync();
            Assert.IsTrue(condition: (await authoring.UpdateAsync(id: "Quiz", description: null,
                instructions: "ENTRY_BODY_V2", toolNames: null)).Success);

            MutableSkillCatalog afterRestart = new();
            SkillAuthoringCoordinator restarted = new(catalog: afterRestart, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);
            Assert.AreEqual(expected: 1, actual: await restarted.RehydrateFromStoreAsync());

            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: afterRestart);
            JObject entry = await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz");
            Assert.AreEqual(expected: "ENTRY_BODY_V2", actual: entry[propertyName: "instructions"].Value<string>());
            CollectionAssert.Contains(collection: entry[propertyName: "sections"].ToObject<string[]>(),
                actual: "references/api.md");

            JObject reference =
                await ReadSkillAsync(readSkill: readSkill, skillName: "Quiz", section: "references/api.md");
            Assert.AreEqual(expected: "REFERENCE_BODY",
                actual: reference[propertyName: "instructions"].Value<string>());
        }

        [Test]
        public async Task AsyncAuthoringNeverFallsBackToTheSynchronousStore()
        {
            // The sync surface of a store is the frame-blocking one. Everything the authoring tool does
            // during a turn - list, get, create, update, delete - must go through the async surface.
            MutableSkillCatalog catalog = new();
            SyncIsForbiddenSkillStore store = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);
            ManageSkillsLlmTool tool = new(coordinator: coordinator);

            Assert.IsTrue(condition: JObject.Parse(json: await tool.ExecuteAsync(action: "create", name: "quiz",
                    description: "d", instructions: "body", tool_names: "[]"))[propertyName: "success"]
                .Value<bool>());
            Assert.IsTrue(condition: JObject.Parse(json: await tool.ExecuteAsync(action: "update", name: "Quiz",
                    description: null, instructions: "body v2", tool_names: null))[propertyName: "success"]
                .Value<bool>());
            Assert.IsTrue(
                condition: JObject.Parse(json: await tool.ExecuteAsync(action: "get", name: "Quiz"))[
                    propertyName: "success"].Value<bool>());
            Assert.IsTrue(
                condition: JObject.Parse(json: await tool.ExecuteAsync(action: "list"))[propertyName: "success"]
                    .Value<bool>());
            Assert.IsTrue(
                condition: JObject.Parse(json: await tool.ExecuteAsync(action: "delete", name: "Quiz"))[
                    propertyName: "success"].Value<bool>());

            Assert.AreEqual(expected: 0, actual: store.SyncCalls,
                message: "manage_skills reached the synchronous store surface, which parks the frame");
            Assert.IsNull(anObject: catalog.Get(name: "Quiz"));
        }

        [Test]
        public void AuthoringIsCancellable_AndACancelledEditPublishesNothing()
        {
            MutableSkillCatalog catalog = new();
            SyncIsForbiddenSkillStore store = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(),
                _ => null, callbackContext: PassThroughLlmAsyncMarshaler.Instance);

            using CancellationTokenSource cts = new();
            cts.Cancel();

            Assert.CatchAsync<OperationCanceledException>(async () =>
                await coordinator.CreateAsync(id: "Quiz", description: "d", instructions: "body",
                    toolNames: Array.Empty<string>(), cancellationToken: cts.Token));
            Assert.IsNull(anObject: catalog.Get(name: "Quiz"),
                message: "a cancelled create must not reach the live catalog");
            Assert.AreEqual(expected: 0, actual: store.SyncCalls);
        }
    }
}
