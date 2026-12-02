using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    public sealed class QwenDemoSafetyPlayModeTests
    {
        [UnityTest]
        public IEnumerator RequestScopedGuard_AllowsExactlyOneParallelSideEffectAndResetsNextTurn()
        {
            Type guardType = Type.GetType(
                typeName: "CoreAI.Demos.QwenDemo.QwenToolTurnGuard, CoreAI.Demos", throwOnError: false);
            if (guardType == null)
            {
                Assert.Ignore(
                    message: "CoreAI.Demos is not present in this project; skipping the Qwen demo guard test.");
                yield break;
            }

            object guard = Activator.CreateInstance(type: guardType);
            MethodInfo begin = guardType.GetMethod(name: "BeginTurn");
            MethodInfo claim = guardType.GetMethod(name: "TryClaim");
            MethodInfo end = guardType.GetMethod(name: "EndTurn");

            int firstTurn = (int)begin.Invoke(obj: guard, parameters: null);
            Task<bool>[] claims = Enumerable.Range(start: 0, count: 8)
                .Select(_ => Task.Run(() => (bool)claim.Invoke(obj: guard, parameters: null)))
                .ToArray();
            Task all = Task.WhenAll(tasks: claims);
            while (!all.IsCompleted) yield return null;

            Assert.IsFalse(condition: all.IsFaulted, message: all.Exception?.ToString());
            Assert.AreEqual(expected: 1, actual: claims.Count(task => task.Result));
            end.Invoke(obj: guard, parameters: new object[] { firstTurn });
            Assert.IsFalse(condition: (bool)claim.Invoke(obj: guard, parameters: null));

            int secondTurn = (int)begin.Invoke(obj: guard, parameters: null);
            Assert.IsTrue(condition: (bool)claim.Invoke(obj: guard, parameters: null));
            Assert.IsFalse(condition: (bool)claim.Invoke(obj: guard, parameters: null));
            end.Invoke(obj: guard, parameters: new object[] { secondTurn });
        }
    }
}
