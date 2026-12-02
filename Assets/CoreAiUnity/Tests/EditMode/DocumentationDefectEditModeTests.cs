using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using CoreAI.Composition;
using CoreAI.Editor;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Llm.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class DocumentationDefectEditModeTests
    {
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void SceneValidation_AcceptsAssignedOrResourcesSettings(bool assigned)
        {
            GameObject host = new(name: "Validation test");
            host.SetActive(value: false);
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset previous = CoreAISettingsAsset.Instance;
            try
            {
                CoreAILifetimeScope scope = host.AddComponent<CoreAILifetimeScope>();
                if (assigned)
                {
                    SerializedObject serialized = new(obj: scope);
                    serialized.FindProperty(propertyPath: "coreAiSettings").objectReferenceValue = settings;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                else
                {
                    CoreAISettingsAsset.SetInstance(settings: settings);
                }

                Assert.IsTrue(condition: CoreAIBuildMenu.HasLlmSettings(scope: scope),
                    message:
                    "The validator must accept the settings source used by the runtime scope without requiring a scene LLMAgent.");
            }
            finally
            {
                Object.DestroyImmediate(obj: host);
                CoreAISettingsAsset.SetInstance(settings: previous);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void SceneValidation_RejectsMissingScope()
        {
            Assert.IsFalse(condition: CoreAIBuildMenu.HasLlmSettings(scope: null));
        }

        [Test]
        public void NuGetBootstrapper_VersionMatchesPackagesConfig()
        {
            FieldInfo version = typeof(CoreAINuGetBootstrapper).GetField(name: "MeaiPackageVersion",
                bindingAttr: BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(anObject: version);
            string manifest =
                File.ReadAllText(path: Path.Combine(path1: Application.dataPath, path2: "packages.config"));
            Match pin = Regex.Match(input: manifest,
                pattern: "id=\"Microsoft\\.Extensions\\.AI\"\\s+version=\"([^\"]+)\"");
            Assert.IsTrue(condition: pin.Success);
            Assert.AreEqual(expected: pin.Groups[groupnum: 1].Value, actual: version.GetRawConstantValue(),
                message: "The installer must not select assemblies that Unity cannot load.");
        }

        [Test]
        public void SettingsReset_RestoresFreshAssetDefaults()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset defaults = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.name = "Host settings";
                settings.ConfigureHttpApi(baseUrl: "https://example.com/v1", key: "test-key", model: "cloud-model");
                settings.ApplyOptions(options: new CoreAISettingsOptions { MaxTokens = 4096, EnableStreaming = false });

                CoreAISettingsAssetEditor.ResetToDefaults(settings: settings);

                Assert.AreEqual(expected: defaults.BackendType, actual: settings.BackendType);
                Assert.AreEqual(expected: defaults.ExecutionMode, actual: settings.ExecutionMode);
                Assert.AreEqual(expected: defaults.ApiBaseUrl, actual: settings.ApiBaseUrl);
                Assert.AreEqual(expected: defaults.ApiKey, actual: settings.ApiKey);
                Assert.AreEqual(expected: defaults.ModelName, actual: settings.ModelName);
                Assert.AreEqual(expected: defaults.MaxTokens, actual: settings.MaxTokens);
                Assert.AreEqual(expected: defaults.EnableStreaming, actual: settings.EnableStreaming);
                Assert.AreEqual(expected: "Host settings", actual: settings.name);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
                Object.DestroyImmediate(obj: defaults);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void SettingsApplyOptions_CopiesWorldPrimitivePermission(bool allowed)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                SerializedObject serialized = new(obj: settings);
                serialized.FindProperty(propertyPath: "allowWorldPrimitives").boolValue = !allowed;
                serialized.ApplyModifiedPropertiesWithoutUndo();

                settings.ApplyOptions(options: new CoreAISettingsOptions { AllowWorldPrimitives = allowed });

                Assert.AreEqual(expected: allowed, actual: settings.AllowWorldPrimitives);
                Assert.AreEqual(expected: allowed, actual: settings.ToOptions().AllowWorldPrimitives);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }
    }
}
