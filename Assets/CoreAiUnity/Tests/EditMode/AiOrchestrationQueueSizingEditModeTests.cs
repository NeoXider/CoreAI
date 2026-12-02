using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pins <see cref="AiOrchestrationQueueOptions.ForActorCount"/>, the sizing that turned the
    /// capacity target from failing into passing.
    /// <para>
    /// WHY this is worth tests: the default of 64 pending is a HARD REFUSAL, and on the scale
    /// staircase it turned away 96 of 600 requests at 100 actors before any work was attempted — the
    /// capacity gate failed for a reason that had nothing to do with how fast anything ran. Sized for
    /// the actor count, the same run served every request. A regression here reappears as "CoreAI
    /// cannot hold 100 players", which is exactly the wrong conclusion to draw twice.
    /// </para>
    /// </summary>
    public sealed class AiOrchestrationQueueSizingEditModeTests
    {
        [Test]
        public void SmallHost_KeepsTheSmallDefaultFloor()
        {
            AiOrchestrationQueueOptions options = AiOrchestrationQueueOptions.ForActorCount(expectedActors: 4);

            Assert.AreEqual(expected: 64, actual: options.MaxPending,
                message: "a small host must not get a queue smaller than the historical default");
            Assert.AreEqual(expected: 2, actual: options.MaxConcurrent);
        }

        [Test]
        public void HundredActors_GetAQueueThatHoldsASynchronizedBurst()
        {
            AiOrchestrationQueueOptions options = AiOrchestrationQueueOptions.ForActorCount(expectedActors: 100);

            Assert.GreaterOrEqual(arg1: options.MaxPending, arg2: 100,
                message: "every actor may have one request in flight at the same instant; a burst must queue, " +
                         "not be refused");
            Assert.Greater(arg1: options.MaxConcurrent, arg2: 2,
                message: "more actors need more lanes or the queue depth becomes latency");
        }

        [Test]
        public void TwoHundredActors_GetEnoughLanesToKeepTheTailDown()
        {
            // WHY 200 specifically: measured on the staircase, four lanes served all 200 actors but
            // stretched the burst p95 to 5,234 ms against a 5,000 ms budget; sixteen lanes brought the
            // same run to 1,346 ms.
            AiOrchestrationQueueOptions options = AiOrchestrationQueueOptions.ForActorCount(expectedActors: 200);

            Assert.GreaterOrEqual(arg1: options.MaxPending, arg2: 200);
            Assert.GreaterOrEqual(arg1: options.MaxConcurrent, arg2: 13,
                message: "the measured configuration that passed at 200 actors used sixteen lanes");
        }

        [Test]
        public void Concurrency_IsCappedSoItCannotOutrunAnyRealBackend()
        {
            // WHY a ceiling: lanes only help while the provider can answer them in parallel. The G10
            // real-provider run measured a 17.4–38.5 s p95 on a single lane, so an unbounded number
            // here would just queue inside the backend instead of inside CoreAI, and hide the wait.
            AiOrchestrationQueueOptions options = AiOrchestrationQueueOptions.ForActorCount(expectedActors: 100000);

            Assert.LessOrEqual(arg1: options.MaxConcurrent, arg2: 16);
            Assert.GreaterOrEqual(arg1: options.MaxPending, arg2: 100000,
                message: "the queue still has to hold the burst even when concurrency is capped");
        }

        [Test]
        public void NonPositiveActorCount_IsTreatedAsOne()
        {
            foreach (int actors in new[] { 0, -1, int.MinValue })
            {
                AiOrchestrationQueueOptions options = AiOrchestrationQueueOptions.ForActorCount(expectedActors: actors);
                Assert.AreEqual(expected: 64, actual: options.MaxPending, message: "actors=" + actors);
                Assert.AreEqual(expected: 2, actual: options.MaxConcurrent, message: "actors=" + actors);
            }
        }

        [Test]
        public void PlainConstruction_IsUnchanged()
        {
            // The sizing helper is opt-in; options constructed directly keep the queue bound and cap nothing.
            AiOrchestrationQueueOptions options = new();

            Assert.AreEqual(expected: 64, actual: options.MaxPending);
            Assert.AreEqual(expected: 0, actual: options.MaxConcurrent,
                message: "no default cap on parallel requests; a one-slot host sets 1");
        }
    }
}
