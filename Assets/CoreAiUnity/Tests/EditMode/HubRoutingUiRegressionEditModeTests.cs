using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Hub.UI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubRoutingUiRegressionEditModeTests
    {
        [Test]
        public void EndpointIdHelpers_DeriveSlugAndUniqueSuffix()
        {
            Assert.AreEqual(expected: "production-api-v2",
                actual: LlmEndpointDescriptor.DeriveEndpointSlug(displayName: " Production API / v2 "));
            Assert.AreEqual(expected: "", actual: LlmEndpointDescriptor.DeriveEndpointSlug(displayName: "  "));
            Assert.AreEqual(
                expected: "production-api-3",
                actual: LlmEndpointDescriptor.EnsureUniqueEndpointId(
                    slug: "production-api",
                    existingIds: new[] { "production-api", "production-api-2" }));
        }

        [Test]
        public void HubValidation_UsesDescriptorValidation()
        {
            LlmEndpointDescriptor endpoint = new()
            {
                EndpointId = "local",
                DisplayName = "Local",
                Kind = LlmEndpointKind.LlmUnity,
                ContextWindowTokens = 128,
                Port = 70000,
                ParallelSlots = 0
            };

            string expected = string.Join(separator: " ", values: endpoint.Validate());
            MethodInfo validate = typeof(HubSettingsPage).GetMethod(
                name: "ValidateEndpoint",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            string actual = (string)validate.Invoke(obj: null, parameters: new object[] { endpoint });

            Assert.AreEqual(expected: expected, actual: actual);
        }

        [Test]
        public async Task SaveEndpointAsync_ReturnsSavedAndReady()
        {
            LlmEndpointRegistryUiController controller = new(registry: new FakeRegistry
            {
                Snapshot = Snapshot(state: LlmEndpointLifecycleState.Ready)
            });

            CoreAiRoutingUiResult result =
                await controller.SaveEndpointAsync(endpoint: Descriptor(), sessionApiKey: null);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.SavedAndReady, actual: result.SaveStatus);
            Assert.AreEqual(expected: "Saved and ready.", actual: result.Message);
        }

        [Test]
        public async Task SaveEndpointAsync_ReturnsSavedActivationFailed()
        {
            LlmEndpointRegistryUiController controller = new(registry: new FakeRegistry
            {
                Snapshot = Snapshot(state: LlmEndpointLifecycleState.Failed, error: "Probe timed out.")
            });

            CoreAiRoutingUiResult result =
                await controller.SaveEndpointAsync(endpoint: Descriptor(), sessionApiKey: null);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.SavedActivationFailed, actual: result.SaveStatus);
            Assert.AreEqual(expected: "Saved; activation failed: Probe timed out.", actual: result.Message);
        }

        [Test]
        public async Task SaveEndpointAsync_ReturnsNotSaved()
        {
            LlmEndpointRegistryUiController controller = new(registry: new FakeRegistry
            {
                SaveException = new InvalidOperationException(message: "Store unavailable.")
            });

            CoreAiRoutingUiResult result =
                await controller.SaveEndpointAsync(endpoint: Descriptor(), sessionApiKey: null);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: CoreAiRoutingUiSaveStatus.NotSaved, actual: result.SaveStatus);
            Assert.AreEqual(expected: "Store unavailable.", actual: result.Message);
        }

        private static LlmEndpointDescriptor Descriptor()
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "endpoint",
                DisplayName = "Endpoint",
                Kind = LlmEndpointKind.Offline,
                ContextWindowTokens = 1024,
                ParallelSlots = 1
            };
        }

        private static LlmEndpointSnapshot Snapshot(LlmEndpointLifecycleState state, string error = "")
        {
            return new LlmEndpointSnapshot
            {
                Descriptor = Descriptor(),
                State = state,
                Error = error
            };
        }

        private sealed class FakeRegistry : ILlmEndpointRegistry
        {
            public event Action Changed;
            public LlmEndpointSnapshot Snapshot { get; set; }
            public Exception SaveException { get; set; }

            public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
            {
                return Array.Empty<LlmEndpointSnapshot>();
            }

            public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
            {
                return Array.Empty<LlmRuntimeProfile>();
            }

            public Task<LlmEndpointSnapshot> AddOrUpdateEndpointAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey = null,
                CancellationToken cancellationToken = default)
            {
                if (SaveException != null) return Task.FromException<LlmEndpointSnapshot>(exception: SaveException);

                return Task.FromResult(result: Snapshot);
            }

            public Task<LlmEndpointSnapshot> SetEndpointActiveAsync(
                string endpointId,
                bool active,
                bool keepWarm = false,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: Snapshot);
            }

            public Task<bool> RemoveEndpointAsync(
                string endpointId,
                LlmEndpointRemovalMode mode = LlmEndpointRemovalMode.Drain,
                string replacementEndpointId = null,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: false);
            }

            public void AddOrUpdateProfile(LlmRuntimeProfile profile)
            {
            }

            public bool RemoveProfile(string profileId, string replacementProfileId = null)
            {
                return false;
            }

            public void AssignRoleProfile(string rolePattern, string profileId, int sortOrder = 0)
            {
                Changed?.Invoke();
            }

            public bool ClearRoleProfile(string rolePattern)
            {
                return false;
            }

            public string GetRoleProfile(string roleId)
            {
                return "";
            }
        }
    }
}
