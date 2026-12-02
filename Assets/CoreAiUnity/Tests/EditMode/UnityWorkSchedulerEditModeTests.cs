using System;
using CoreAI.Threading;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class UnityWorkSchedulerEditModeTests
    {
        [Test]
        public void BurstRegistrationRequiresAClosedJobDeclaration()
        {
            Assert.Throws<ArgumentException>(code: () =>
                UnityWorkScheduler.RegisterBurstKernel<Unregistered>(declarations: typeof(Unregistered).Assembly));
            Assert.DoesNotThrow(code: () => UnityWorkScheduler.RegisterBurstKernel<VoxelColumnNoiseKernel>(
                declarations: typeof(UnityWorkScheduler).Assembly));
        }

        private readonly struct Unregistered : IBurstRangeKernel
        {
            public void Execute(int start, int end) { }
        }
    }
}
