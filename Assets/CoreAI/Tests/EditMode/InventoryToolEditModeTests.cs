using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>Verifies inventory tool continuations remain on the host synchronization context.</summary>
    public sealed class InventoryToolEditModeTests
    {
        [Test]
        public async Task ExecuteAsync_PendingProvider_ResumesOnCapturedHostContext()
        {
            SynchronizationContext previous = SynchronizationContext.Current;
            QueuedContext context = new();
            PendingProvider provider = new();
            InventoryTool tool = new(provider: provider);
            try
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: context);
                Task<string> execution = tool.ExecuteAsync();
                Assert.IsFalse(condition: execution.IsCompleted);

                SynchronizationContext.SetSynchronizationContext(syncContext: null);
                provider.Completion.SetResult(result: new List<InventoryTool.InventoryItem>
                {
                    new() { Name = "Potion", Quantity = 2 }
                });

                Assert.AreEqual(expected: 1, actual: context.Pending.Count,
                    message: "The inventory continuation must post to the captured host context.");
                Assert.IsFalse(condition: execution.IsCompleted,
                    message: "Serialization must wait for the host continuation.");
                SynchronizationContext.SetSynchronizationContext(syncContext: context);
                (SendOrPostCallback callback, object state) = context.Pending.Dequeue();
                callback(state: state);

                Assert.IsTrue(condition: execution.IsCompletedSuccessfully);
                InventoryTool.InventoryResult result = JsonConvert.DeserializeObject<InventoryTool.InventoryResult>(
                    value: await execution);
                Assert.IsTrue(condition: result.Success);
                Assert.AreEqual(expected: "Potion", actual: result.Items[index: 0].Name);
                Assert.AreEqual(expected: 2, actual: result.Items[index: 0].Quantity);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: previous);
            }
        }

        private sealed class PendingProvider : InventoryTool.IInventoryProvider
        {
            public TaskCompletionSource<List<InventoryTool.InventoryItem>> Completion { get; } = new();

            public Task<List<InventoryTool.InventoryItem>> GetInventoryAsync(CancellationToken cancellationToken)
            {
                return Completion.Task;
            }
        }

        private sealed class QueuedContext : SynchronizationContext
        {
            public Queue<(SendOrPostCallback Callback, object State)> Pending { get; } = new();

            public override void Post(SendOrPostCallback callback, object state)
            {
                Pending.Enqueue(item: (callback, state));
            }
        }
    }
}
