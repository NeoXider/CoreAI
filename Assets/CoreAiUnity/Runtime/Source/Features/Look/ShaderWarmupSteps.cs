using System;
using System.Collections;

namespace CoreAI.Look
{
    internal static class ShaderWarmupSteps
    {
        internal static IEnumerator Run(int total, int variantsPerFrame, Func<int, bool> warm,
            Func<int> readWarmed, Action<int, int> report)
        {
            int warmed = readWarmed();
            report(arg1: warmed, arg2: total);
            while (warmed < total)
            {
                // WHY: paint the progress from the previous slice before asking the driver for more work.
                yield return null;
                bool complete = warm(arg: Math.Min(val1: variantsPerFrame, val2: total - warmed));
                int next = complete ? total : readWarmed();
                if (next <= warmed)
                    throw new InvalidOperationException(message: "Shader warm-up stopped making progress.");
                warmed = Math.Min(val1: next, val2: total);
                report(arg1: warmed, arg2: total);
            }
        }
    }
}
