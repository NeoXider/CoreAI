using System;
using System.Collections;
using System.Collections.Generic;
using CoreAI.Look;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class ShaderWarmupStepsEditModeTests
    {
        [Test]
        public void ReportsInitialProgressBeforeWorkAndRequestsOneVariantPerFrame()
        {
            const int total = 120;
            int warmed = 0;
            List<int> requests = new();
            List<int> progress = new();
            IEnumerator run = ShaderWarmupSteps.Run(total: total, variantsPerFrame: 1, warm: count =>
            {
                requests.Add(item: count);
                warmed += count;
                return warmed == total;
            }, readWarmed: () => warmed, report: (count, _) => progress.Add(item: count));

            Assert.IsTrue(condition: run.MoveNext());
            CollectionAssert.AreEqual(expected: new[] { 0 }, actual: progress);
            Assert.IsEmpty(collection: requests);

            int frames = 1;
            while (run.MoveNext()) frames++;
            Assert.AreEqual(expected: total, actual: frames);
            Assert.AreEqual(expected: total, actual: requests.Count);
            Assert.IsTrue(condition: requests.TrueForAll(match: count => count == 1));
            Assert.AreEqual(expected: total, actual: progress[total]);
            TestContext.WriteLine(value: "The one-shot baseline requests 120 variants in one frame. " +
                                         "Progressive warm-up requests one variant in each of 120 frames.");
        }

        [Test]
        public void ResumesTheCollectionAndLimitsTheLastRequest()
        {
            int warmed = 3;
            List<int> requests = new();
            List<int> progress = new();
            IEnumerator run = ShaderWarmupSteps.Run(total: 10, variantsPerFrame: 4, warm: count =>
            {
                requests.Add(item: count);
                warmed += count;
                return warmed == 10;
            }, readWarmed: () => warmed, report: (count, _) => progress.Add(item: count));
            while (run.MoveNext())
            {
            }

            CollectionAssert.AreEqual(expected: new[] { 4, 3 }, actual: requests);
            CollectionAssert.AreEqual(expected: new[] { 3, 7, 10 }, actual: progress);
        }

        [Test]
        public void FailsAnIncompleteSliceThatMadeNoProgress()
        {
            IEnumerator run = ShaderWarmupSteps.Run(total: 1, variantsPerFrame: 1, warm: _ => false,
                readWarmed: () => 0, report: (_, _) => { });
            Assert.IsTrue(condition: run.MoveNext());
            Assert.Throws<InvalidOperationException>(() => run.MoveNext());
        }
    }
}
