using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Portable <see cref="ILlmAsyncMarshaler"/> defaults (no Unity thread assumptions).
    /// </summary>
    public sealed class LlmAsyncMarshalerEditModeTests
    {
        [Test]
        public async Task PassThrough_InvokeAsync_RunsSynchronouslyWithFactory()
        {
            int result = await PassThroughLlmAsyncMarshaler.Instance.InvokeAsync(() => Task.FromResult(result: 91),
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 91, actual: result);
        }

        [Test]
        public async Task PassThrough_InvokeAsync_AwaitsNestedAsyncWork()
        {
            int result = await PassThroughLlmAsyncMarshaler.Instance.InvokeAsync(async () =>
            {
                await Task.Delay(millisecondsDelay: 15, cancellationToken: CancellationToken.None);
                return 3;
            }, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 3, actual: result);
        }
    }
}
