using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class LuaModAutoRepairPolicyEditModeTests
    {
        private static LuaModAutoRepairPolicy NewPolicy(int minErrors = 3, int maxAttempts = 2, double cooldown = 20d)
        {
            return new LuaModAutoRepairPolicy(minConsecutiveErrors: minErrors, maxAttemptsPerMod: maxAttempts,
                cooldownSeconds: cooldown);
        }

        [Test]
        public void Evaluate_BelowThreshold_Skips()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 1, nowSeconds: 0d,
                    attemptNumber: out int attempt));
            Assert.AreEqual(expected: 0, actual: attempt);
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 2, nowSeconds: 0d, attemptNumber: out _));
        }

        [Test]
        public void Evaluate_AtThreshold_RepairsAndCountsAttempt()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 0d,
                    attemptNumber: out int attempt));
            Assert.AreEqual(expected: 1, actual: attempt);
            Assert.IsTrue(condition: policy.IsRepairing(modId: "m"));
        }

        [Test]
        public void Evaluate_WhileInFlight_Skips()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            // A second error arriving before the in-flight repair finishes must not launch another.
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 4, nowSeconds: 1d, attemptNumber: out _));
        }

        [Test]
        public void Evaluate_SecondAttempt_RequiresCooldownThenRepairs()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3, maxAttempts: 2, cooldown: 20d);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            policy.OnRepairCompleted(modId: "m");

            // Still within cooldown -> skip.
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 4, nowSeconds: 10d, attemptNumber: out _));
            // After cooldown -> second attempt.
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 5, nowSeconds: 21d,
                    attemptNumber: out int attempt));
            Assert.AreEqual(expected: 2, actual: attempt);
        }

        [Test]
        public void Evaluate_ExhaustedBudget_ReportsGaveUpOnceThenSkips()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3, maxAttempts: 1, cooldown: 0d);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            policy.OnRepairCompleted(modId: "m");

            // Budget is spent: first follow-up error reports GaveUp exactly once, then stays quiet.
            Assert.AreEqual(expected: LuaModAutoRepairDecision.GaveUp,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 4, nowSeconds: 5d, attemptNumber: out _));
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 5, nowSeconds: 6d, attemptNumber: out _));
        }

        [Test]
        public void OnModReloaded_WhileInFlight_KeepsAttemptBudget()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3, maxAttempts: 2, cooldown: 0d);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            // The repair's own manage_mods reload fires while still in flight: clears in-flight, keeps count.
            policy.OnModReloaded(modId: "m");
            Assert.IsFalse(condition: policy.IsRepairing(modId: "m"));
            Assert.AreEqual(expected: 1, actual: policy.AttemptsFor(modId: "m"));
        }

        [Test]
        public void OnModReloaded_ExternalReload_ResetsAttemptBudget()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3, maxAttempts: 1, cooldown: 0d);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            policy.OnRepairCompleted(modId: "m");

            // A manual reload (not in flight) is a clean slate: auto-repair is armed again.
            policy.OnModReloaded(modId: "m");
            Assert.AreEqual(expected: 0, actual: policy.AttemptsFor(modId: "m"));
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 3, nowSeconds: 100d,
                    attemptNumber: out int attempt));
            Assert.AreEqual(expected: 1, actual: attempt);
        }

        [Test]
        public void Evaluate_IndependentMods_TrackedSeparately()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 3);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "a", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Repair,
                actual: policy.Evaluate(modId: "b", consecutiveCount: 3, nowSeconds: 0d, attemptNumber: out _));
            Assert.IsTrue(condition: policy.IsRepairing(modId: "a"));
            Assert.IsTrue(condition: policy.IsRepairing(modId: "b"));
        }

        [Test]
        public void Evaluate_EmptyModId_Skips()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 1);

            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "", consecutiveCount: 5, nowSeconds: 0d, attemptNumber: out _));
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: null, consecutiveCount: 5, nowSeconds: 0d, attemptNumber: out _));
        }

        [Test]
        public void Evaluate_ZeroMaxAttempts_NeverRepairs()
        {
            LuaModAutoRepairPolicy policy = NewPolicy(minErrors: 1, maxAttempts: 0);

            // With no budget at all the very first qualifying error reports GaveUp, then goes quiet.
            Assert.AreEqual(expected: LuaModAutoRepairDecision.GaveUp,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 1, nowSeconds: 0d, attemptNumber: out _));
            Assert.AreEqual(expected: LuaModAutoRepairDecision.Skip,
                actual: policy.Evaluate(modId: "m", consecutiveCount: 2, nowSeconds: 1d, attemptNumber: out _));
        }

        [Test]
        public void CreateAgentRepairTask_CarriesModErrorSourceAndVersionContext()
        {
            AiTaskRequest task = LuaModAutoRepairTaskFactory.CreateAgentRepairTask(
                modId: "broken_mod",
                source: "hooks_every(1, function() error('boom') end)",
                error: "attempt to index nil",
                attempt: 2,
                modVersionKeyPrefix: "demo.live_mechanics.mods_chat.mod.",
                sourceTag: "demo_auto_repair");

            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: task.RoleId);
            Assert.AreEqual(expected: 2, actual: task.LuaRepairGeneration);
            Assert.AreEqual(expected: "hooks_every(1, function() error('boom') end)",
                actual: task.LuaRepairPreviousCode);
            Assert.AreEqual(expected: "attempt to index nil", actual: task.LuaRepairErrorMessage);
            Assert.AreEqual(expected: "demo_auto_repair", actual: task.SourceTag);
            Assert.AreEqual(expected: "demo.live_mechanics.mods_chat.mod.broken_mod", actual: task.LuaScriptVersionKey);
            StringAssert.Contains(expected: "broken_mod", actual: task.Hint);
            StringAssert.Contains(expected: "fix_this_lua", actual: task.Hint);
            StringAssert.Contains(expected: "lua_error", actual: task.Hint);
            StringAssert.Contains(expected: "manage_mods reload", actual: task.Hint);
            // WHY: The error policy is quarantine, not unload — the prompt must teach that the mod is
            // still loaded and that reload clears the quarantine, not a reload-vs-load workaround.
            StringAssert.Contains(expected: "QUARANTINE", actual: task.Hint);
            StringAssert.Contains(expected: "clears the", actual: task.Hint);
            StringAssert.DoesNotContain(expected: "manage_mods load", actual: task.Hint);
            StringAssert.Contains(expected: "do not create a new mod id", actual: task.Hint);
        }
    }
}
