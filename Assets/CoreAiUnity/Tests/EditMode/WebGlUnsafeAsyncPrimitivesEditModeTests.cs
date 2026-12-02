using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Forbids, in code that ships into a Unity WebGL player, the async primitives that do not work
    /// there at all. Scanned area: the portable core <c>Assets/CoreAI/Runtime</c>, the Unity layer
    /// <c>Assets/CoreAiUnity/Runtime</c> and the mods layer <c>Assets/CoreAIMods/Runtime</c>.
    /// <para>
    /// <b>Why a guard and not "remember".</b> WebGL has neither a thread pool nor a
    /// <c>System.Threading.Timer</c>. A continuation handed to the pool
    /// (<c>RunContinuationsAsynchronously</c> consumed by a context-free awaiter, <c>Task.Run</c>) never
    /// runs there, and <c>CancelAfter</c>/<c>Task.Delay</c> simply never fire. The failure is SILENT: not
    /// an exception, an eternal wait. This defect class was fixed in this repository three times (the SSE
    /// transport, request timeouts, tool drain plus per-call timeout) and came back every time, because
    /// nothing caught it.
    /// </para>
    /// <para>
    /// <b>Blocking waits are here too.</b> The same rule covers the other half of the family: a wait that
    /// parks the calling thread (<c>.Wait()</c>, <c>Monitor.Wait</c>, <c>WaitOne</c>, <c>Thread.Sleep</c>,
    /// <c>Task.WaitAll/WaitAny</c>, <c>.GetAwaiter().GetResult()</c>, <c>).Result</c>). On a desktop player
    /// that is a stutter; on the single thread of a WebGL player it is a permanent freeze, because the
    /// continuation that would release the wait can only run on the very thread that is parked.
    /// </para>
    /// <para>
    /// <b>What this guard does not replace.</b> The CAIU001 analyzer is about <c>ConfigureAwait</c>, and
    /// <see cref="CoreAiWebGlAsyncGuardEditModeTests"/> is about <c>UniTask.SwitchToThreadPool</c> and one
    /// specific loop in <c>LlmClientRegistry</c>. Neither sees these primitives.
    /// </para>
    /// <para>
    /// <b>What is not a violation.</b> Comments and string literals are stripped before the scan, and
    /// preprocessor branches unreachable in a WebGL player (<c>#if UNITY_EDITOR</c>, the <c>#else</c> of
    /// <c>#if UNITY_WEBGL &amp;&amp; !UNITY_EDITOR</c> and the like) are skipped whole: an explicit
    /// platform fork IS the right answer, not a violation.
    /// </para>
    /// <para>
    /// <b>Exceptions carry a CLAIM, not just prose.</b> Every entry in <see cref="Allowlist"/> names a
    /// <see cref="Claim"/> kind, and most claim kinds are verified mechanically by the tests below. This
    /// exists because prose rots silently: the entries for the timeout / streaming-retry decorators used
    /// to say "not on the browser-verified path", while <c>LlmPipelineInstaller</c> wrapped the routing
    /// client in exactly those two decorators, so every WebGL chat request went through them. A stale
    /// justification must go red, not stay quiet.
    /// </para>
    /// </summary>
    [TestFixture]
    public sealed class WebGlUnsafeAsyncPrimitivesEditModeTests
    {
        /// <summary>A primitive that is dead in a WebGL player. Exceptions key on the id, not on regex text.</summary>
        private enum Primitive
        {
            PoolContinuations,
            CancelAfter,
            TaskDelay,
            TaskRun,
            ConfigureAwaitFalse,
            BlockingWait,
            BlockingWaitTimeout,
            MonitorWait,
            WaitHandle,
            ThreadSleep,
            TaskWaitAllAny,
            GetAwaiterGetResult,
            TaskResultProperty
        }

        private static readonly (Primitive Id, Regex Rx, string Why)[] Forbidden =
        {
            (Primitive.PoolContinuations,
                new Regex(pattern: @"\bRunContinuationsAsynchronously\b", options: RegexOptions.Compiled),
                "forbids inline resumption; a context-free awaiter (Task.WhenAny above all) then hands the " +
                "continuation to a thread pool WebGL does not have"),
            (Primitive.CancelAfter,
                new Regex(pattern: @"\.CancelAfter\s*\(", options: RegexOptions.Compiled),
                "relies on System.Threading.Timer - never fires in WebGL, so the deadline is a fiction"),
            (Primitive.TaskDelay,
                new Regex(pattern: @"\bTask\.Delay\s*\(", options: RegexOptions.Compiled),
                "same timer; a delay must be scheduled by the host (ILlmAsyncMarshaler.DelayAsync) or UniTask.Delay"),
            (Primitive.TaskRun,
                new Regex(pattern: @"\bTask\.Run\s*\(", options: RegexOptions.Compiled),
                "needs a thread pool, which WebGL does not have"),
            (Primitive.ConfigureAwaitFalse,
                new Regex(pattern: @"\.ConfigureAwait\s*\(\s*(?:\w+\s*:\s*)?false\s*\)", options: RegexOptions.Compiled),
                "under UnitySynchronizationContext the continuation is declared non-inlinable and queued to " +
                "the thread pool - absent in WebGL, so the wait is eternal (7.0.5 ToolExecutionPolicy, " +
                "7.3.1 execute_lua path, and the whole LLM decorator chain)"),
            (Primitive.BlockingWait,
                new Regex(pattern: @"\.Wait\s*\(\s*\)", options: RegexOptions.Compiled),
                "parks the calling thread; on the single WebGL thread the completion that would release it " +
                "can never run. Use WaitAsync, or the Wait(0)-or-throw pattern the other stores use"),
            (Primitive.BlockingWaitTimeout,
                new Regex(pattern: @"\.Wait\s*\(\s*(?:\w+\s*:\s*)?(?:TimeSpan\.|[1-9])", options: RegexOptions.Compiled),
                "a bounded block is still a block: it freezes the frame for the whole timeout and cannot " +
                "succeed at all on a single thread. Wait(0) is the non-blocking probe"),
            (Primitive.MonitorWait,
                new Regex(pattern: @"\bMonitor\.Wait\s*\(", options: RegexOptions.Compiled),
                "releases the lock and parks the thread until another THREAD pulses it; there is no other thread"),
            (Primitive.WaitHandle,
                new Regex(pattern: @"\.WaitOne\s*\(", options: RegexOptions.Compiled),
                "kernel wait handle: blocks the only thread a WebGL player has"),
            (Primitive.ThreadSleep,
                new Regex(pattern: @"\bThread\.Sleep\s*\(", options: RegexOptions.Compiled),
                "freezes the frame outright; a delay belongs on the host loop"),
            (Primitive.TaskWaitAllAny,
                new Regex(pattern: @"\bTask\.Wait(?:All|Any)\s*\(", options: RegexOptions.Compiled),
                "the blocking siblings of WhenAll/WhenAny - use the awaitable ones"),
            (Primitive.GetAwaiterGetResult,
                new Regex(pattern: @"\.GetAwaiter\s*\(\s*\)\s*\.\s*GetResult\s*\(", options: RegexOptions.Compiled),
                "synchronous unwrap of an awaitable: deadlocks on a captured context and cannot ever " +
                "complete when the awaited work needs the same thread"),
            (Primitive.TaskResultProperty,
                new Regex(pattern: @"\)\s*\.Result\b", options: RegexOptions.Compiled),
                "blocking read of a task result straight off a call. A DTO property named Result reads " +
                "`value.Result`, never `Foo().Result`, so this shape is a task and only a task")
        };

        private static readonly string[] ScannedRoots =
        {
            "Assets/CoreAI/Runtime",
            "Assets/CoreAiUnity/Runtime",
            // A blind spot closed by the G11 §6.5 QA pass: the CoreAI.Mods assembly also ships into the
            // WebGL player and carries the whole Lua/Rbx contour the gate exercises in the browser.
            "Assets/CoreAIMods/Runtime"
        };

        /// <summary>
        /// Why an exception is allowed to exist. Most kinds are checked by a test, so an entry cannot
        /// keep claiming something that stopped being true.
        /// </summary>
        private enum Claim
        {
            /// <summary>
            /// The primitive IS the portable default behind a host hook that a Unity host overrides.
            /// Prose only - there is nothing mechanical to compare it against.
            /// </summary>
            PortableDefaultBehindHostHook,

            /// <summary>
            /// The type is never constructed by production runtime code.
            /// CHECKED by <see cref="Allowlist_ProductionGraphClaims_AreTrue"/>.
            /// </summary>
            NotConstructedInProduction,

            /// <summary>
            /// Every production construction of the type sits in a preprocessor branch unreachable in a
            /// WebGL player. CHECKED by <see cref="Allowlist_ProductionGraphClaims_AreTrue"/>.
            /// </summary>
            ConstructedOnlyOffWebGl,

            /// <summary>
            /// The pool-continuation flag is harmless because every awaiter in the file captures the host
            /// context: the file contains no WebGL-reachable <c>ConfigureAwait(false)</c> and no
            /// <c>Task.WhenAny</c> (whose internal continuation captures nothing).
            /// CHECKED by <see cref="Allowlist_HostContextClaims_AreTrue"/>.
            /// </summary>
            PoolContinuationsAwaitedOnHostContext,

            /// <summary>
            /// Argued safe and pinned by the test named in the reason.
            /// CHECKED by <see cref="Allowlist_PinnedByTestClaims_NameALiveTest"/>.
            /// </summary>
            PinnedByTest,

            /// <summary>
            /// No safety argument at all: a known risk with an owner. The reason must open with
            /// <see cref="RiskMarker"/> so nobody mistakes it for a proof.
            /// CHECKED by <see cref="Allowlist_RiskEntries_SaySoOutLoud"/>.
            /// </summary>
            RiskAcceptedNotEnforced
        }

        /// <summary>Mandatory opening of a <see cref="Claim.RiskAcceptedNotEnforced"/> reason.</summary>
        private const string RiskMarker = "NOT PROVEN SAFE:";

        private readonly struct Allowed
        {
            public Allowed(Claim claim, string reason)
            {
                Kind = claim;
                Reason = reason;
            }

            public Claim Kind { get; }
            public string Reason { get; }
        }

        /// <summary>
        /// Frozen exceptions: "file + primitive -> claim + reason". The key is the primitive id, not the
        /// regex text, so editing a pattern does not kill the whole list.
        /// <para>
        /// <b>Guard boundary.</b> There is no occurrence counter here, so one entry covers the whole file
        /// for that primitive: another identical occurrence added to an already-listed file slips past.
        /// That is a deliberate trade - a counter would go red on every edit above it in the file. The
        /// guarantee reads: no new occurrence in a CLEAN file gets through.
        /// </para>
        /// </summary>
        private static readonly Dictionary<(string Path, Primitive Id), Allowed> Allowlist = new()
        {
            [key: ("Assets/CoreAI/Runtime/Core/ILlmAsyncMarshaler.cs", Primitive.TaskDelay)] = new Allowed(
                claim: Claim.PortableDefaultBehindHostHook,
                reason: "this Task.Delay IS the portable default body of the DelayAsync hook; a host with a frame " +
                        "loop overrides it (UnityMainThreadLlmAsyncMarshaler), which is what makes WebGL work"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/Llm/HttpClientOpenAiTransport.cs", Primitive.CancelAfter)] =
                new Allowed(
                    claim: Claim.ConstructedOnlyOffWebGl,
                    reason: "the HttpClient transport is built only in non-WebGL preprocessor branches " +
                            "(MeaiLlmClient #else, MeaiOpenAiChatClient #if !UNITY_WEBGL || UNITY_EDITOR); the browser " +
                            "gets FetchSse/UnityWebRequest instead"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/Llm/MeaiOpenAiChatClient.cs", Primitive.TaskDelay)] =
                new Allowed(
                    claim: Claim.PinnedByTest,
                    reason:
                    "VERIFIED in a browser 2026-09-02: retries and the read timeout go through HostDelayAsync " +
                    "-> ILlmAsyncMarshaler.DelayAsync (the Unity installer sets DefaultAsyncMarshaler); the " +
                    "remaining Task.Delay is the portable fallback inside HostDelayAsync. Pinned by " +
                    "MeaiOpenAiChatClientWebGlDelayEditModeTests"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/AgentMemory/AgentConfigExtensions.cs", Primitive.PoolContinuations)] =
                new Allowed(
                    claim: Claim.PoolContinuationsAwaitedOnHostContext,
                    reason:
                    "the role-registration promise is settled UNDER the role table lock, so inline resumption " +
                    "would run waiter code inside that lock. Every waiter awaits it directly instead of racing " +
                    "it through Task.WhenAny, which is what makes the flag safe in a browser"),

            [key: ("Assets/CoreAiUnity/Runtime/Source/Features/Llm/Infrastructure/UnityWebRequestOpenAiTransport.cs",
                Primitive.PoolContinuations)] = new Allowed(
                claim: Claim.PoolContinuationsAwaitedOnHostContext,
                reason: "the UnityWebRequest completion promise. The previous reason - 'the browser uses " +
                        "FetchSseOpenAiTransport instead' - was FALSE: on WebGL MeaiLlmClient composes " +
                        "FetchSse WITH UnityWebRequest so non-streaming completions keep working. The flag is safe " +
                        "for the real reason: AwaitCompletionAsync awaits the promise directly on the host context"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/Orchestration/ScriptedLlmClient.cs", Primitive.TaskDelay)] =
                new Allowed(
                    claim: Claim.NotConstructedInProduction,
                    reason: "test double: Task.Delay(0) as a yield point, never constructed by production code"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/Orchestration/ScriptedLlmClient.cs", Primitive.ConfigureAwaitFalse)] =
                new Allowed(
                    claim: Claim.NotConstructedInProduction,
                    reason: "test double: never constructed by production code"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/Llm/HttpClientOpenAiReadinessProbe.cs", Primitive.ConfigureAwaitFalse)] =
                new Allowed(
                    claim: Claim.NotConstructedInProduction,
                    reason: "the HttpClient readiness probe is never constructed by production code; the installer " +
                            "registers UnityWebRequestOpenAiReadinessProbe"),

            [key: ("Assets/CoreAIMods/Runtime/Diagnostics/G10/G10MeasurementComposition.cs", Primitive.TaskDelay)] =
                new Allowed(
                    claim: Claim.NotConstructedInProduction,
                    reason:
                    "the G10 measurement rig: compiled into the WebGL build but never constructed outside its " +
                    "own Diagnostics/G10 folder"),

            [key: ("Assets/CoreAIMods/Runtime/Diagnostics/G10/G10MeasurementRunner.cs", Primitive.TaskDelay)] =
                new Allowed(
                    claim: Claim.NotConstructedInProduction,
                    reason: "the same G10 rig, the same conditions"),

            // ---- Risks that are NOT claimed to be safe. Each has an owner and an open task. ----

            [key: ("Assets/CoreAI/Runtime/Core/Features/AgentMemory/IAgentMemoryStore.cs", Primitive.ConfigureAwaitFalse)] =
                new Allowed(
                    claim: Claim.RiskAcceptedNotEnforced,
                    reason: RiskMarker + " agent memory/context contour, owned by the open memory-boundary task. The " +
                            "earlier reason ('not on the browser-verified G11 path') was not a proof - these extensions " +
                            "run on every turn that touches memory"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/AgentMemory/MemoryTool.cs", Primitive.ConfigureAwaitFalse)] =
                new Allowed(
                    claim: Claim.RiskAcceptedNotEnforced,
                    reason: RiskMarker + " tool body of the same class as execute_lua before 7.3.1; fixed after the " +
                            "LuaTool pattern (drop ConfigureAwait(false) + MeaiToolTaskBridge.Publish at the MEAI border)"),

            // Two entries for this file are GONE ON PURPOSE, and the pair is instructive.
            // ConfigureAwaitFalse: the flag is back on the gate awaits, so the file needs it - but as a
            // proven case, not a risk, and the argument now lives on the _gate field itself.
            // PoolContinuations: the last RunContinuationsAsynchronously left the file, so the entry
            // stopped excusing anything at all. An allowlist entry outlives the reason it was granted
            // unless someone takes it away, and a permission nobody needs is a permission somebody
            // will lean on.
            [key: ("Assets/CoreAiUnity/Runtime/Source/Features/AgentMemory/Infrastructure/FileAgentMemoryStore.cs",
                Primitive.BlockingWait)] = new Allowed(
                claim: Claim.RiskAcceptedNotEnforced,
                reason: RiskMarker + " the synchronous store API parks on the SAME SemaphoreSlim its async siblings " +
                        "hold across an await (TryLoadDetailed, Save, Clear, AppendChatMessage, ...). On the single " +
                        "WebGL thread the release can then never run. Every other store in the repo uses the " +
                        "Wait(0)-or-throw pattern; this one is the exception and belongs to the open " +
                        "memory-boundary task"),

            [key: ("Assets/CoreAI/Runtime/Core/Features/Llm/ISkillStore.cs", Primitive.MonitorWait)] = new Allowed(
                claim: Claim.RiskAcceptedNotEnforced,
                reason: RiskMarker + " SkillOperationGate.EnterSync parks a second SYNCHRONOUS holder. It is " +
                        "unreachable on a single-threaded player (a lease held by an async user throws one line " +
                        "above, and same-thread re-entry is counted), but that is an argument about the platform, " +
                        "not an enforced invariant, and concurrent EditMode tests do rely on the parking"),

            [key: ("Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsExecutionGuard.cs", Primitive.GetAwaiterGetResult)] =
                new Allowed(
                    claim: Claim.RiskAcceptedNotEnforced,
                    reason: RiskMarker +
                            " the Lua-CSharp bridge assumes a well-behaved handler reaches coroutine.yield " +
                            "synchronously, so GetResult returns without parking, and arms an instruction/time budget " +
                            "for a runaway. That is a correctness invariant, not an enforcement: a genuinely async " +
                            "LuaFunction would freeze the WASM player loop"),

            [key: ("Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsSecureEnvironment.cs", Primitive.GetAwaiterGetResult)] =
                new Allowed(
                    claim: Claim.RiskAcceptedNotEnforced,
                    reason: RiskMarker + " the direct coroutine.resume bridge requires the VM call to return or yield " +
                            "synchronously. The fenced string.format path handles an incomplete call asynchronously."),

            [key: ("Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsRbxApiBindings.ContextActions.cs",
                Primitive.GetAwaiterGetResult)] = new Allowed(
                claim: Claim.PinnedByTest,
                reason: "the callback factory chunk only builds a closure; the call is checked IsCompleted before the " +
                        "unwrap and throws otherwise. Dispatch through it is covered by RbxApiLuaBindingsEditModeTests."),

            [key: ("Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsRbxContextActionBindings.cs",
                Primitive.GetAwaiterGetResult)] = new Allowed(
                claim: Claim.PinnedByTest,
                reason: "the GetButton factory chunk only returns a function; the call is checked IsCompleted before " +
                        "the unwrap and throws otherwise. GetButton is covered by RbxContextActionLuaEditModeTests."),

            [key: ("Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsCoroutineHandle.cs", Primitive.GetAwaiterGetResult)] =
                new Allowed(
                    claim: Claim.PinnedByTest,
                    reason: "Resume checks that the VM awaitable is complete before unwrapping it. An incomplete " +
                            "resume is cancelled and refused, as RbxTaskSchedulerLuaBindingsEditModeTests verifies."),

            [key: ("Assets/CoreAIMods/Runtime/Scripting/LuaCs/LuaCsRbxSignalRunner.cs", Primitive.GetAwaiterGetResult)] =
                new Allowed(
                    claim: Claim.RiskAcceptedNotEnforced,
                    reason: RiskMarker + " same bridge, and the least protected of the four: the call sits in a " +
                            "constructor with CancellationToken.None and no hook budget armed around it"),

            [key: ("Assets/CoreAiUnity/Runtime/Source/Features/AgentMemory/Infrastructure/FileAgentMemoryStore.cs",
                Primitive.ConfigureAwaitFalse)] = new Allowed(
                claim: Claim.PinnedByTest,
                reason: "every occurrence is an await that acquires or releases _gate or a per-role mutation gate. " +
                        "Without the flag the continuation that RELEASES the gate is marshalled to the caller's " +
                        "SynchronizationContext, while a synchronous Save/TryLoad/GetTranscriptEntries on that same " +
                        "thread takes the same gate with a blocking Wait() - the thread never returns to pump the " +
                        "queue and the deadlock is permanent. That is not WebGL-specific: it reproduces in the " +
                        "editor, and it is what hung the EditMode run with no results file. The flag creates no " +
                        "browser hazard here because RunOffThread runs its action inline on WebGL and returns an " +
                        "already-completed task, so the awaits in the acquire-work-release chain are complete when " +
                        "awaited and schedule no continuation at all, let alone onto a pool WebGL does not have. " +
                        "Pinned by FileAgentMemoryStoreEditModeTests")
        };

        [Test]
        public void WebGlReachableCode_DoesNotUseAsyncPrimitivesThatAreDeadInWebGl()
        {
            List<string> violations = new();
            int scannedFiles = 0;

            foreach (string root in ScannedRoots)
            {
                string absoluteRoot = ToAbsolute(relative: root);
                Assert.IsTrue(condition: Directory.Exists(path: absoluteRoot),
                    message: $"Scan directory not found: {absoluteRoot}");

                foreach (string file in Directory.EnumerateFiles(path: absoluteRoot, searchPattern: "*.cs",
                             searchOption: SearchOption.AllDirectories))
                {
                    scannedFiles++;
                    string relative = ToRelative(absolute: file);
                    List<Hit> hits = Scan(source: File.ReadAllText(path: file), callsCoreAiWork: out bool callsCoreAiWork);
                    foreach (Hit hit in hits)
                    {
                        bool requiresWorkContext = callsCoreAiWork && hit.Id == Primitive.ConfigureAwaitFalse;
                        if (!requiresWorkContext && Allowlist.ContainsKey(key: (relative, hit.Id))) continue;

                        violations.Add(item: $"{relative}({hit.Line}): {hit.Text} - {hit.Why}");
                    }
                }
            }

            Assert.Greater(arg1: scannedFiles, arg2: 0,
                message: "The scan found no files at all - the project path is broken.");
            Assert.IsEmpty(
                collection: violations,
                message: "Code that ships into the WebGL player uses primitives that do not work there and produce " +
                         "a silent eternal wait:\n" + string.Join(separator: "\n", values: violations));
        }

        [TestCase("await CoreAiWork.RunAsync<int>(work);", true)]
        [TestCase("#if !UNITY_WEBGL || UNITY_EDITOR\nawait CoreAiWork.RunAsync(work);\n#endif\n", false)]
        [TestCase("// await CoreAiWork.RunAsync(work);\n", false)]
        public void CoreAiWorkCallersCannotUseTheWebContextWaiver(string call, bool webCaller)
        {
            List<Hit> hits = Scan(source: call + "\nawait Wrapper().ConfigureAwait(false);",
                callsCoreAiWork: out bool callsCoreAiWork);
            Assert.That(actual: callsCoreAiWork, expression: Is.EqualTo(expected: webCaller));
            Assert.That(actual: hits.Exists(h => h.Id == Primitive.ConfigureAwaitFalse), expression: Is.True);
        }

        /// <summary>
        /// A seeded violation: without it, breaking the scanner itself (a dead key, an eaten regex) would
        /// look like "no violations found", i.e. green.
        /// </summary>
        [Test]
        public void Scanner_FindsSeededViolations_AndIgnoresCommentsStringsAndPlatformBranches()
        {
            List<Hit> seeded = Scan(source: SeededViolationProbe);
            CollectionAssert.AreEquivalent(
                expected: new[]
                {
                    Primitive.PoolContinuations, Primitive.CancelAfter, Primitive.TaskDelay, Primitive.TaskRun,
                    Primitive.ConfigureAwaitFalse, Primitive.BlockingWait, Primitive.BlockingWaitTimeout,
                    Primitive.MonitorWait, Primitive.WaitHandle, Primitive.ThreadSleep,
                    Primitive.TaskWaitAllAny, Primitive.GetAwaiterGetResult, Primitive.TaskResultProperty
                },
                actual: seeded.ConvertAll(h => h.Id),
                message: "The scanner must find every one of the forbidden primitives in the seeded code. Found: " +
                         Describe(hits: seeded));

            List<Hit> decoys = Scan(source: NonViolationProbe);
            Assert.IsEmpty(
                collection: decoys,
                message: "The scanner fired on something that is not a violation (a comment, a string, UniTask, a " +
                         "preprocessor branch unreachable in WebGL, Wait(0), or a DTO property named Result): " +
                         Describe(hits: decoys));

            // An unrecognized multiline literal eats a newline and shifts the numbering, and with it the
            // reachability map. Both prefix orders ($@ and @$) are legal C#.
            List<Hit> afterVerbatim = Scan(source: "var a = $@\"line one\nline two\";\n" +
                                                   "var b = @$\"line three\nline four\";\nTask.Run(x);\n");
            CollectionAssert.AreEquivalent(
                expected: new[] { 5 },
                actual: afterVerbatim.ConvertAll(h => h.Line),
                message: "A violation after multiline verbatim literals must stay on its own line: " +
                         Describe(hits: afterVerbatim));
        }

        /// <summary>
        /// The condition evaluator: precedence, parentheses and - above all - three-valued logic. Otherwise
        /// nothing holds precedence correct, and "unknown" under negation easily degenerates back into
        /// "false", at which point the guard goes silently blind over whole regions.
        /// </summary>
        [Test]
        public void PreprocessorEvaluator_ResolvesOnlyWhatItCanProve()
        {
            List<string> mismatches = new();
            foreach ((string condition, bool? expected) in EvaluatorCases)
            {
                bool? actual = EvaluateForWebGlPlayer(condition: condition);
                if (actual != expected)
                    mismatches.Add(item: $"'{condition}': expected {Tri(value: expected)}, got {Tri(value: actual)}");
            }

            Assert.IsEmpty(collection: mismatches,
                message: "The preprocessor condition evaluator disagrees with expectations:\n" +
                         string.Join(separator: "\n", values: mismatches));
        }

        /// <summary>
        /// Reachability marking at the directive level: <c>#if</c> / <c>#elif</c> / <c>#else</c> / nesting.
        /// A branch is dropped only on a provably false condition - an unknown define and the <c>#else</c>
        /// to it must stay under the scan.
        /// </summary>
        [Test]
        public void PreprocessorReachability_DropsOnlyBranchesProvenAbsentFromWebGl()
        {
            List<string> mismatches = new();
            foreach ((string name, string source, bool expected) in ReachabilityCases)
            {
                bool actual = Scan(source: source).Count > 0;
                if (actual != expected)
                    mismatches.Add(item: $"{name}: expected {(expected ? "seen" : "not seen")}, got " +
                                         $"{(actual ? "seen" : "not seen")}");
            }

            Assert.IsEmpty(collection: mismatches, message: "Reachability marking disagrees with expectations:\n" +
                                                            string.Join(separator: "\n", values: mismatches));
        }

        /// <summary>
        /// Every exception must correspond to a match that actually exists. A rotten or mistyped entry is
        /// a hole visible only this way.
        /// </summary>
        [Test]
        public void Allowlist_HasNoStaleEntries()
        {
            List<string> stale = new();
            foreach (KeyValuePair<(string Path, Primitive Id), Allowed> entry in Allowlist)
            {
                if (string.IsNullOrWhiteSpace(value: entry.Value.Reason))
                {
                    stale.Add(item: $"{entry.Key.Path} [{entry.Key.Id}]: exception without a reason");
                    continue;
                }

                string absolute = ToAbsolute(relative: entry.Key.Path);
                if (!File.Exists(path: absolute))
                {
                    stale.Add(item: $"{entry.Key.Path} [{entry.Key.Id}]: the file is gone");
                    continue;
                }

                if (!Scan(source: File.ReadAllText(path: absolute)).Exists(h => h.Id == entry.Key.Id))
                    stale.Add(
                        item:
                        $"{entry.Key.Path} [{entry.Key.Id}]: the primitive is gone from the file - drop the entry");
            }

            Assert.IsEmpty(
                collection: stale,
                message: "The frozen exception list drifted away from the code:\n" +
                         string.Join(separator: "\n", values: stale));
        }

        /// <summary>
        /// Verifies the two claims that talk about the production object graph. THIS is the check the
        /// timeout / streaming-retry decorators failed: their entries claimed they were off the
        /// browser-verified path while <c>LlmPipelineInstaller</c> wrapped the routing client in both.
        /// <para>
        /// Evidence used: a production <c>new &lt;Type&gt;(</c> anywhere under the scanned roots, outside
        /// the file that declares the type. That proves a claim FALSE; it cannot prove one true (a type
        /// resolved purely through DI shows no <c>new</c>), and the reason text must carry that argument.
        /// </para>
        /// </summary>
        [Test]
        public void Allowlist_ProductionGraphClaims_AreTrue()
        {
            List<string> broken = new();
            foreach (KeyValuePair<(string Path, Primitive Id), Allowed> entry in Allowlist)
            {
                Claim kind = entry.Value.Kind;
                if (kind != Claim.NotConstructedInProduction && kind != Claim.ConstructedOnlyOffWebGl) continue;

                string typeName = Path.GetFileNameWithoutExtension(path: entry.Key.Path);
                List<string> sites = FindProductionConstructionSites(typeName: typeName, declaringPath: entry.Key.Path,
                    onlyWebGlReachable: kind == Claim.ConstructedOnlyOffWebGl);
                if (sites.Count > 0)
                    broken.Add(item: $"{entry.Key.Path} [{entry.Key.Id}] claims {kind}, but '{typeName}' is " +
                                     $"constructed by production code at: {string.Join(separator: ", ", values: sites)}");
            }

            Assert.IsEmpty(
                collection: broken,
                message: "An exception claims the type is off the production path, and the code says otherwise. " +
                         "Fix the code or restate the claim - do not widen the list:\n" +
                         string.Join(separator: "\n", values: broken));
        }

        /// <summary>
        /// Positive control for the checker above. Without it, a broken regex or a wrong root would make
        /// <see cref="FindProductionConstructionSites"/> find nothing, and every production-graph claim
        /// would pass for free - the same "green because the scanner died" failure the seeded-violation
        /// test exists to prevent.
        /// <para>
        /// <c>TimeoutLlmClientDecorator</c> is the type whose FALSE claim started all this:
        /// <c>LlmPipelineInstaller</c> wraps the routing client in it, so every WebGL chat request goes
        /// through it. If it ever stops being composed, this control must be re-pointed deliberately.
        /// </para>
        /// </summary>
        [Test]
        public void ProductionGraphEvidence_SeesATypeThatIsActuallyComposed()
        {
            List<string> sites = FindProductionConstructionSites(
                typeName: "TimeoutLlmClientDecorator",
                declaringPath: "Assets/CoreAI/Runtime/Core/Features/Llm/TimeoutLlmClientDecorator.cs",
                onlyWebGlReachable: true);

            CollectionAssert.IsNotEmpty(
                collection: sites,
                message: "The production-graph checker cannot see the decorator the WebGL chat chain actually " +
                         "composes. While that is true, every claim it is supposed to verify passes for free.");
        }

        /// <summary>
        /// Verifies <see cref="Claim.PoolContinuationsAwaitedOnHostContext"/>: the argument is "every
        /// awaiter in this file captures the host context", so the file must contain neither a
        /// WebGL-reachable <c>ConfigureAwait(false)</c> nor a <c>Task.WhenAny</c> - WhenAny's own internal
        /// continuation captures nothing, which is exactly how a pool-bound continuation sneaks back in.
        /// </summary>
        [Test]
        public void Allowlist_HostContextClaims_AreTrue()
        {
            Regex whenAny = new(pattern: @"\bTask\.When(?:Any|All)\s*\(", options: RegexOptions.Compiled);
            List<string> broken = new();
            foreach (KeyValuePair<(string Path, Primitive Id), Allowed> entry in Allowlist)
            {
                if (entry.Value.Kind != Claim.PoolContinuationsAwaitedOnHostContext) continue;

                string absolute = ToAbsolute(relative: entry.Key.Path);
                if (!File.Exists(path: absolute)) continue; // Allowlist_HasNoStaleEntries reports the missing file.

                string code = StripCommentsAndStringLiterals(text: File.ReadAllText(path: absolute));
                int[] lineStarts = BuildLineStarts(text: code);
                bool[] reachable = BuildWebGlReachability(code: code, lineStarts: lineStarts);

                if (Scan(source: File.ReadAllText(path: absolute)).Exists(h => h.Id == Primitive.ConfigureAwaitFalse))
                    broken.Add(item: $"{entry.Key.Path}: claims the host-context defence but still contains a " +
                                     "WebGL-reachable ConfigureAwait(false)");

                foreach (Match match in whenAny.Matches(input: code))
                    if (reachable[LineOf(lineStarts: lineStarts, index: match.Index) - 1])
                    {
                        broken.Add(
                            item:
                            $"{entry.Key.Path}({LineOf(lineStarts: lineStarts, index: match.Index)}): claims the " +
                            "host-context defence but races the promise through " +
                            $"{match.Value.Trim()} - that continuation captures no context");
                        break;
                    }
            }

            Assert.IsEmpty(
                collection: broken,
                message: "A pool-continuation exception rests on 'awaited on the host context', and the file no " +
                         "longer honours it:\n" + string.Join(separator: "\n", values: broken));
        }

        /// <summary>
        /// Verifies <see cref="Claim.PinnedByTest"/>: the reason must name a test type that still exists.
        /// A pin nobody can find is prose.
        /// </summary>
        [Test]
        public void Allowlist_PinnedByTestClaims_NameALiveTest()
        {
            Regex testName = new(pattern: @"\b(\w+(?:EditMode|PlayMode)Tests)\b", options: RegexOptions.Compiled);
            List<string> broken = new();
            foreach (KeyValuePair<(string Path, Primitive Id), Allowed> entry in Allowlist)
            {
                if (entry.Value.Kind != Claim.PinnedByTest) continue;

                Match match = testName.Match(input: entry.Value.Reason);
                if (!match.Success)
                {
                    broken.Add(item: $"{entry.Key.Path} [{entry.Key.Id}]: claims PinnedByTest but names no test type");
                    continue;
                }

                if (FindTestFile(testTypeName: match.Groups[groupnum: 1].Value) == null)
                    broken.Add(item: $"{entry.Key.Path} [{entry.Key.Id}]: the pinning test " +
                                     $"'{match.Groups[groupnum: 1].Value}' does not exist any more");
            }

            Assert.IsEmpty(collection: broken,
                message: "A PinnedByTest exception points at a test that is not there:\n" +
                         string.Join(separator: "\n", values: broken));
        }

        /// <summary>
        /// Verifies <see cref="Claim.RiskAcceptedNotEnforced"/>: such a reason must open with
        /// <see cref="RiskMarker"/>, and no other claim kind may borrow the marker. This is the anti-lie
        /// rule made mechanical - an entry with no safety argument has to say so in its first words.
        /// </summary>
        [Test]
        public void Allowlist_RiskEntries_SaySoOutLoud()
        {
            List<string> broken = new();
            foreach (KeyValuePair<(string Path, Primitive Id), Allowed> entry in Allowlist)
            {
                bool marked =
                    entry.Value.Reason.StartsWith(value: RiskMarker, comparisonType: StringComparison.Ordinal);
                if (entry.Value.Kind == Claim.RiskAcceptedNotEnforced && !marked)
                    broken.Add(item: $"{entry.Key.Path} [{entry.Key.Id}]: an unproven risk must open with " +
                                     $"'{RiskMarker}'");
                else if (entry.Value.Kind != Claim.RiskAcceptedNotEnforced && marked)
                    broken.Add(item: $"{entry.Key.Path} [{entry.Key.Id}]: '{RiskMarker}' belongs only to " +
                                     "RiskAcceptedNotEnforced");
            }

            Assert.IsEmpty(collection: broken, message: "An exception disagrees with its own claim kind:\n" +
                                                        string.Join(separator: "\n", values: broken));
        }

        // ============ production graph evidence ============

        /// <summary>
        /// Production <c>new &lt;typeName&gt;(</c> sites outside <paramref name="declaringPath"/>. When
        /// <paramref name="onlyWebGlReachable"/> is set, sites in preprocessor branches unreachable in a
        /// WebGL player are not evidence - that is exactly what "constructed only off WebGL" means.
        /// </summary>
        private static List<string> FindProductionConstructionSites(string typeName, string declaringPath,
            bool onlyWebGlReachable)
        {
            Regex construction = new(pattern: @"\bnew\s+" + Regex.Escape(str: typeName) + @"\s*[\(\{]",
                options: RegexOptions.Compiled);
            List<string> sites = new();
            foreach (string root in ScannedRoots)
            {
                string absoluteRoot = ToAbsolute(relative: root);
                if (!Directory.Exists(path: absoluteRoot)) continue;

                foreach (string file in Directory.EnumerateFiles(path: absoluteRoot, searchPattern: "*.cs",
                             searchOption: SearchOption.AllDirectories))
                {
                    string relative = ToRelative(absolute: file);
                    if (string.Equals(a: relative, b: declaringPath,
                            comparisonType: StringComparison.OrdinalIgnoreCase)) continue;

                    string code = StripCommentsAndStringLiterals(text: File.ReadAllText(path: file));
                    int[] lineStarts = BuildLineStarts(text: code);
                    bool[] reachable = null;
                    foreach (Match match in construction.Matches(input: code))
                    {
                        int line = LineOf(lineStarts: lineStarts, index: match.Index);
                        if (onlyWebGlReachable)
                        {
                            reachable ??= BuildWebGlReachability(code: code, lineStarts: lineStarts);
                            if (!reachable[line - 1]) continue;
                        }

                        sites.Add(item: $"{relative}({line})");
                    }
                }
            }

            return sites;
        }

        private static string FindTestFile(string testTypeName)
        {
            string assets = Application.dataPath;
            foreach (string file in Directory.EnumerateFiles(path: assets, searchPattern: testTypeName + ".cs",
                         searchOption: SearchOption.AllDirectories))
                return file;

            return null;
        }

        // ============ scanner ============

        private readonly struct Hit
        {
            public Hit(Primitive id, int line, string text, string why)
            {
                Id = id;
                Line = line;
                Text = text;
                Why = why;
            }

            public Primitive Id { get; }
            public int Line { get; }
            public string Text { get; }
            public string Why { get; }
        }

        /// <summary>
        /// Matches in code reachable from the WebGL player: comments and string literals removed,
        /// unreachable preprocessor branches skipped.
        /// </summary>
        private static readonly Regex CoreAiWorkCall = new(
            pattern: @"\bCoreAiWork\s*\.\s*RunAsync\s*(?:<[^;()]+>)?\s*\(",
            options: RegexOptions.Compiled);

        private static List<Hit> Scan(string source) => Scan(source: source, callsCoreAiWork: out _);

        private static List<Hit> Scan(string source, out bool callsCoreAiWork)
        {
            string code = StripCommentsAndStringLiterals(text: source);
            int[] lineStarts = BuildLineStarts(text: code);
            bool[] reachable = BuildWebGlReachability(code: code, lineStarts: lineStarts);
            callsCoreAiWork = false;
            foreach (Match match in CoreAiWorkCall.Matches(input: code))
            {
                if (!reachable[LineOf(lineStarts: lineStarts, index: match.Index) - 1]) continue;
                callsCoreAiWork = true;
                break;
            }

            List<Hit> hits = new();
            foreach ((Primitive id, Regex rx, string why) in Forbidden)
            foreach (Match match in rx.Matches(input: code))
            {
                int line = LineOf(lineStarts: lineStarts, index: match.Index);
                if (!reachable[line - 1]) continue;

                hits.Add(item: new Hit(id: id, line: line, text: match.Value.Trim(), why: why));
            }

            return hits;
        }

        /// <summary>
        /// Strips <c>//</c> tails, <c>/* */</c> and literal bodies while preserving newlines (and with
        /// them line numbers) and preprocessor directives. Otherwise the guard trips over its own
        /// comments like "WHY NOT RunContinuationsAsynchronously" - i.e. over the very file it exists for.
        /// </summary>
        private static string StripCommentsAndStringLiterals(string text)
        {
            StringBuilder code = new(capacity: text.Length);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[index: i];

                if (c == '/' && i + 1 < text.Length && text[index: i + 1] == '/')
                {
                    while (i < text.Length && text[index: i] != '\n') i++;

                    continue;
                }

                if (c == '/' && i + 1 < text.Length && text[index: i + 1] == '*')
                {
                    i += 2;
                    while (i < text.Length &&
                           !(text[index: i] == '*' && i + 1 < text.Length && text[index: i + 1] == '/'))
                    {
                        if (text[index: i] == '\n') code.Append(value: '\n');

                        i++;
                    }

                    i = Math.Min(val1: i + 2, val2: text.Length);
                    continue;
                }

                if (c == '\'')
                {
                    i = SkipCharLiteral(text: text, start: i);
                    continue;
                }

                int verbatimBody = VerbatimBodyStart(text: text, i: i);
                if (verbatimBody >= 0)
                {
                    i = SkipVerbatimString(text: text, start: verbatimBody, code: code);
                    continue;
                }

                if (c == '"')
                {
                    i = SkipRegularString(text: text, start: i + 1);
                    continue;
                }

                code.Append(value: c);
                i++;
            }

            return code.ToString();
        }

        /// <summary>
        /// Body index of a verbatim literal - <c>@"…"</c>, <c>$@"…"</c> and <c>@$"…"</c> (both orders are
        /// legal) - or <c>-1</c> when no literal starts here. An unrecognized multiline verbatim would be
        /// read as a plain string, eat a newline and shift the whole numbering.
        /// </summary>
        private static int VerbatimBodyStart(string text, int i)
        {
            if (i + 1 < text.Length && text[index: i] == '@' && text[index: i + 1] == '"') return i + 2;

            bool prefixed = i + 2 < text.Length && text[index: i + 2] == '"' &&
                            ((text[index: i] == '$' && text[index: i + 1] == '@') ||
                             (text[index: i] == '@' && text[index: i + 1] == '$'));
            return prefixed ? i + 3 : -1;
        }

        private static int SkipCharLiteral(string text, int start)
        {
            int i = start + 1;
            while (i < text.Length && text[index: i] != '\'' && text[index: i] != '\n')
                i += text[index: i] == '\\' ? 2 : 1;

            return Math.Min(val1: i + 1, val2: text.Length);
        }

        /// <summary>Skips <c>@"…"</c> (<c>""</c> is an escaped quote) while preserving newlines.</summary>
        private static int SkipVerbatimString(string text, int start, StringBuilder code)
        {
            int i = start;
            while (i < text.Length)
            {
                if (text[index: i] == '"')
                {
                    if (i + 1 < text.Length && text[index: i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    break;
                }

                if (text[index: i] == '\n') code.Append(value: '\n');

                i++;
            }

            return Math.Min(val1: i + 1, val2: text.Length);
        }

        private static int SkipRegularString(string text, int start)
        {
            int i = start;
            while (i < text.Length && text[index: i] != '"' && text[index: i] != '\n')
                i += text[index: i] == '\\' ? 2 : 1;

            return Math.Min(val1: i + 1, val2: text.Length);
        }

        // ============ reachability from the WebGL player ============

        /// <summary>
        /// For every line: can it end up in the WebGL player. Conditions are evaluated three-valued with
        /// <c>UNITY_WEBGL = true</c>, <c>UNITY_EDITOR = false</c>; any other symbol is "unknown"
        /// (<c>null</c>).
        /// <para>
        /// A branch is dropped ONLY when the condition is provably false. The rule "unknown symbol = true"
        /// would be conservative for a positive occurrence and would invert under negation:
        /// <c>#if !COREAI_LLM</c> would be declared unreachable although it compiles in a build without
        /// that define, and the same would happen to the <c>#else</c> of any unknown condition - i.e. the
        /// guard would go blind exactly where the forbidden primitives already live.
        /// </para>
        /// </summary>
        private static bool[] BuildWebGlReachability(string code, int[] lineStarts)
        {
            bool[] reachable = new bool[lineStarts.Length];
            List<(bool Active, bool AnyBranchCertain)> stack = new();

            for (int lineIndex = 0; lineIndex < lineStarts.Length; lineIndex++)
            {
                string line = LineText(text: code, lineStarts: lineStarts, lineIndex: lineIndex).Trim();
                if (line.StartsWith(value: "#if", comparisonType: StringComparison.Ordinal))
                {
                    bool? value = EvaluateForWebGlPlayer(condition: line.Substring(startIndex: "#if".Length));
                    stack.Add(item: (value != false, value == true));
                }
                else if (line.StartsWith(value: "#elif", comparisonType: StringComparison.Ordinal) && stack.Count > 0)
                {
                    bool certain = stack[index: stack.Count - 1].AnyBranchCertain;
                    bool? value = EvaluateForWebGlPlayer(condition: line.Substring(startIndex: "#elif".Length));
                    stack[index: stack.Count - 1] = (!certain && value != false, certain || value == true);
                }
                else if (line.StartsWith(value: "#else", comparisonType: StringComparison.Ordinal) && stack.Count > 0)
                {
                    // #else is unreachable only when some branch above was taken WITH CERTAINTY.
                    bool certain = stack[index: stack.Count - 1].AnyBranchCertain;
                    stack[index: stack.Count - 1] = (!certain, true);
                }
                else if (line.StartsWith(value: "#endif", comparisonType: StringComparison.Ordinal) && stack.Count > 0)
                {
                    stack.RemoveAt(index: stack.Count - 1);
                }

                bool active = true;
                foreach ((bool frameActive, bool _) in stack) active &= frameActive;

                reachable[lineIndex] = active;
            }

            return reachable;
        }

        /// <summary>
        /// Evaluates a preprocessor condition for the WebGL player: <c>true</c> / <c>false</c> /
        /// <c>null</c> - "provably unknown". Supports <c>!</c>, <c>&amp;&amp;</c>, <c>||</c> and
        /// parentheses; anything not understood (unknown symbol, foreign operator, truncated expression)
        /// gives <c>null</c>, i.e. the branch stays under the scan.
        /// </summary>
        private static bool? EvaluateForWebGlPlayer(string condition)
        {
            List<string> tokens = Tokenize(condition: condition);
            if (tokens == null) return null;

            int position = 0;
            bool? value = ParseOr(tokens: tokens, position: ref position);
            return position == tokens.Count ? value : null;
        }

        private static List<string> Tokenize(string condition)
        {
            List<string> tokens = new();
            int i = 0;
            while (i < condition.Length)
            {
                char c = condition[index: i];
                if (char.IsWhiteSpace(c: c))
                {
                    i++;
                }
                else if (c == '(' || c == ')' || c == '!')
                {
                    tokens.Add(item: c.ToString());
                    i++;
                }
                else if ((c == '&' || c == '|') && i + 1 < condition.Length && condition[index: i + 1] == c)
                {
                    tokens.Add(item: condition.Substring(startIndex: i, length: 2));
                    i += 2;
                }
                else if (char.IsLetter(c: c) || c == '_')
                {
                    int start = i;
                    while (i < condition.Length &&
                           (char.IsLetterOrDigit(c: condition[index: i]) || condition[index: i] == '_')) i++;

                    tokens.Add(item: condition.Substring(startIndex: start, length: i - start));
                }
                else
                {
                    // An operator we do not parse (==, defined(...) and so on): the whole condition is "unknown".
                    return null;
                }
            }

            return tokens;
        }

        private static bool? ParseOr(List<string> tokens, ref int position)
        {
            bool? value = ParseAnd(tokens: tokens, position: ref position);
            while (position < tokens.Count && tokens[index: position] == "||")
            {
                position++;
                bool? right = ParseAnd(tokens: tokens, position: ref position);
                value = value == true || right == true ? true
                    : value == false && right == false ? false
                    : (bool?)null;
            }

            return value;
        }

        private static bool? ParseAnd(List<string> tokens, ref int position)
        {
            bool? value = ParseUnary(tokens: tokens, position: ref position);
            while (position < tokens.Count && tokens[index: position] == "&&")
            {
                position++;
                bool? right = ParseUnary(tokens: tokens, position: ref position);
                value = value == false || right == false ? false
                    : value == true && right == true ? true
                    : (bool?)null;
            }

            return value;
        }

        /// <summary>Always consumes at least one token, so parsing a malformed condition terminates.</summary>
        private static bool? ParseUnary(List<string> tokens, ref int position)
        {
            if (position >= tokens.Count) return null;

            string token = tokens[index: position++];
            if (token == "!") return !ParseUnary(tokens: tokens, position: ref position);

            if (token == "(")
            {
                bool? value = ParseOr(tokens: tokens, position: ref position);
                if (position < tokens.Count && tokens[index: position] == ")")
                {
                    position++;
                    return value;
                }

                return null;
            }

            switch (token)
            {
                case "UNITY_WEBGL":
                case "true":
                    return true;
                case "UNITY_EDITOR":
                case "false":
                    return false;
                case ")":
                case "&&":
                case "||":
                    return null;
                default:
                    // An unknown define (COREAI_LLM, UNITY_6000_5_OR_NEWER and the like) may be either on
                    // or off in a WebGL build - there is no provable answer.
                    return null;
            }
        }

        // ============ lines and paths ============

        private static int[] BuildLineStarts(string text)
        {
            List<int> starts = new() { 0 };
            for (int i = 0; i < text.Length; i++)
                if (text[index: i] == '\n')
                    starts.Add(item: i + 1);

            return starts.ToArray();
        }

        /// <summary>Line number (one-based) for an offset - by binary search, not by counting from the start.</summary>
        private static int LineOf(int[] lineStarts, int index)
        {
            int found = Array.BinarySearch(array: lineStarts, value: index);
            return found >= 0 ? found + 1 : ~found;
        }

        private static string LineText(string text, int[] lineStarts, int lineIndex)
        {
            int start = lineStarts[lineIndex];
            int end = lineIndex + 1 < lineStarts.Length ? lineStarts[lineIndex + 1] : text.Length;
            return text.Substring(startIndex: start, length: end - start).TrimEnd('\n', '\r');
        }

        private static string ToAbsolute(string relative)
        {
            string projectRoot = Directory.GetParent(path: Application.dataPath).FullName;
            return Path.Combine(path1: projectRoot,
                path2: relative.Replace(oldChar: '/', newChar: Path.DirectorySeparatorChar));
        }

        private static string ToRelative(string absolute)
        {
            string assets = Application.dataPath.Replace(oldChar: '\\', newChar: '/');
            string normalized = absolute.Replace(oldChar: '\\', newChar: '/');
            return normalized.StartsWith(value: assets, comparisonType: StringComparison.Ordinal)
                ? "Assets" + normalized.Substring(startIndex: assets.Length)
                : normalized;
        }

        private static string Describe(List<Hit> hits)
        {
            if (hits.Count == 0) return "(empty)";

            return string.Join(separator: ", ", values: hits.ConvertAll(h => $"{h.Id}@{h.Line}:{h.Text}"));
        }

        private static string Tri(bool? value)
        {
            return value.HasValue ? value.Value.ToString() : "unknown";
        }

        // ============ seeded material for self-checking ============

        /// <summary>Preprocessor condition -> the provable answer for the WebGL player (<c>null</c> = "unknown").</summary>
        private static readonly (string Condition, bool? Expected)[] EvaluatorCases =
        {
            ("UNITY_WEBGL", true),
            ("UNITY_EDITOR", false),
            ("!UNITY_EDITOR", true),
            ("true", true),
            ("false", false),
            ("UNITY_WEBGL && !UNITY_EDITOR", true),
            ("!UNITY_WEBGL || UNITY_EDITOR", false),

            // An unknown define pretends to be neither truth nor falsehood - on its own or under "!".
            ("COREAI_LLM", null),
            ("!COREAI_LLM", null),

            // Real conditions from the repository.
            ("COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM", false),
            ("!COREAI_HAS_LLMUNITY || UNITY_WEBGL || !COREAI_LLM", true),

            // Parentheses and three-valued logic.
            ("(UNITY_WEBGL || COREAI_LLM) && UNITY_EDITOR", false),
            ("UNITY_WEBGL && (UNITY_EDITOR || COREAI_LLM)", null),
            ("!(UNITY_WEBGL)", false),
            ("!(UNITY_EDITOR && COREAI_LLM)", true),

            // "&&" binds tighter than "||": a flat left-to-right parse would answer false here.
            ("UNITY_WEBGL || UNITY_WEBGL && UNITY_EDITOR", true),
            ("UNITY_EDITOR && UNITY_WEBGL || UNITY_WEBGL", true),

            // Everything not understood is "unknown", not a silent falsehood.
            ("UNITY_WEBGL == 1", null),
            ("defined(UNITY_WEBGL)", null),
            ("UNITY_WEBGL &&", null),
            ("(UNITY_WEBGL", null),
            ("", null)
        };

        /// <summary>A source fragment -> does the scanner see the <c>Task.Run(</c> hidden in it.</summary>
        private static readonly (string Name, string Source, bool Expected)[] ReachabilityCases =
        {
            ("code without directives", "void M() { Task.Run(x); }\n", true),
            ("#if UNITY_EDITOR", "#if UNITY_EDITOR\nTask.Run(x);\n#endif\n", false),
            ("#else of #if UNITY_EDITOR", "#if UNITY_EDITOR\nNo();\n#else\nTask.Run(x);\n#endif\n", true),
            ("#if UNITY_WEBGL && !UNITY_EDITOR",
                "#if UNITY_WEBGL && !UNITY_EDITOR\nTask.Run(x);\n#endif\n", true),
            ("#else of the WebGL fork",
                "#if UNITY_WEBGL && !UNITY_EDITOR\nNo();\n#else\nTask.Run(x);\n#endif\n", false),
            ("#if UNKNOWN", "#if COREAI_LLM\nTask.Run(x);\n#endif\n", true),
            ("#if !UNKNOWN", "#if !COREAI_LLM\nTask.Run(x);\n#endif\n", true),
            ("#else of #if UNKNOWN", "#if COREAI_LLM\nNo();\n#else\nTask.Run(x);\n#endif\n", true),
            ("#if false", "#if false\nTask.Run(x);\n#endif\n", false),
            ("#elif, the taken branch", "#if UNITY_EDITOR\nNo();\n#elif UNITY_WEBGL\nTask.Run(x);\n#endif\n", true),
            ("#elif after a certainly taken branch",
                "#if UNITY_WEBGL\nNo();\n#elif COREAI_LLM\nTask.Run(x);\n#endif\n", false),
            ("#else after a certain #elif",
                "#if UNITY_EDITOR\nNo();\n#elif UNITY_WEBGL\nNo();\n#else\nTask.Run(x);\n#endif\n", false),
            ("nested #if inside a reachable one",
                "#if UNITY_WEBGL\n#if UNITY_EDITOR\nTask.Run(x);\n#endif\n#endif\n", false),
            ("nested #if inside an unreachable one",
                "#if UNITY_EDITOR\n#if UNITY_WEBGL\nTask.Run(x);\n#endif\n#endif\n", false),
            ("code after an unreachable region closes",
                "#if UNITY_EDITOR\nNo();\n#endif\nTask.Run(x);\n", true),
            ("a malformed condition keeps the branch under the scan",
                "#if UNITY_WEBGL == 1\nTask.Run(x);\n#endif\n", true)
        };

        private const string SeededViolationProbe = @"
class Seeded
{
    void Bad()
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        cts.CancelAfter(1000);
        await Task.Delay(5, token);
        Task.Run(() => Work());
        await Work().ConfigureAwait(false);
        gate.Wait();
        gate.Wait(250);
        Monitor.Wait(state);
        handle.WaitOne(100);
        Thread.Sleep(10);
        Task.WaitAll(a, b);
        Work().GetAwaiter().GetResult();
        var value = Work().Result;
    }
}
";

        private const string NonViolationProbe = @"
class NotAViolation
{
    // WHY NOT RunContinuationsAsynchronously: a comment is not code.
    // await x.ConfigureAwait(false) in a comment is not code either.
    /* Task.Delay( and cts.CancelAfter( inside a block comment are not code. */
    private const string Message = ""Task.Run( inside a string is not code either"";

    /// <summary>A reference <see cref=""Task.Delay(int, CancellationToken)""/> in xml-doc.</summary>
    void Ok()
    {
        UniTask.Delay(5);
        if (!gate.Wait(0)) throw new InvalidOperationException(""busy"");
        var stored = mutation.Result;
        var served = response.Result;
#if UNITY_EDITOR
        Task.Run(() => Work());
        await Work().ConfigureAwait(false);
        gate.Wait();
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
        Work();
#else
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        cts.CancelAfter(1000);
        Thread.Sleep(5);
#endif
    }
}
";
    }
}
