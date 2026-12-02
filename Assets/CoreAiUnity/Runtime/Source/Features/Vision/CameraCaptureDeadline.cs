using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace CoreAI.Vision
{
    internal static class CameraCaptureDeadline
    {
        internal static async UniTask<T> AwaitAsync<T>(UniTask<T> capture, CancellationToken deadline,
            CancellationToken caller) where T : class
        {
            try
            {
                T frame = await capture.AttachExternalCancellation(cancellationToken: deadline);
                caller.ThrowIfCancellationRequested();
                return frame;
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return null;
            }
        }
    }
}
