using System;
using System.IO;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// The live suite must follow the model and endpoint selected in the project's CoreAISettings asset:
    /// env vars still win (CI), the asset beats the gitignored local file for base URL and model, and the
    /// file keeps supplying what the asset never holds (the key, provider body fields).
    /// </summary>
    public sealed class PlayModeOpenAiTestConfigPrecedencePlayModeTests
    {
        private static readonly string[] EnvNames =
        {
            PlayModeOpenAiTestConfig.EnvBaseUrl, PlayModeOpenAiTestConfig.EnvApiKey,
            PlayModeOpenAiTestConfig.EnvModel, PlayModeOpenAiTestConfig.EnvLocalConfigPath,
            "COREAI_OPENAI_TEST_BASE", "COREAI_OPENAI_TEST_MODEL", "COREAI_OPENAI_TEST_API_KEY",
            "COREAI_OPENAI_TEST_USE_PROJECT_DEFAULTS"
        };

        private readonly System.Collections.Generic.Dictionary<string, string> _savedEnv = new();
        private Func<CoreAISettingsAsset> _savedProvider;
        private CoreAISettingsAsset _asset;
        private string _filePath;

        [SetUp]
        public void SetUp()
        {
            foreach (string name in EnvNames)
            {
                _savedEnv[key: name] = Environment.GetEnvironmentVariable(variable: name);
                Environment.SetEnvironmentVariable(variable: name, value: null);
            }

            _savedProvider = PlayModeOpenAiTestConfig.ProjectSettingsProvider;
            _filePath = Path.Combine(path1: Application.temporaryCachePath, path2: "coreai-live-tests.precedence.json");
            File.WriteAllText(path: _filePath,
                contents: "{\"baseUrl\":\"http://file.example/v1\",\"apiKey\":\"file-key\",\"model\":\"file-model\"}");
            Environment.SetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvLocalConfigPath, value: _filePath);
        }

        [TearDown]
        public void TearDown()
        {
            PlayModeOpenAiTestConfig.ProjectSettingsProvider = _savedProvider;
            foreach (string name in EnvNames)
                Environment.SetEnvironmentVariable(variable: name, value: _savedEnv[key: name]);

            if (_asset != null)
            {
                UnityEngine.Object.DestroyImmediate(obj: _asset);
                _asset = null;
            }

            if (File.Exists(path: _filePath)) File.Delete(path: _filePath);
        }

        [Test]
        public void Resolve_AssetDrivesHttpModel_AssetBeatsTheLocalFileForBaseUrlAndModel_FileStillSuppliesTheKey()
        {
            UseAsset(a => a.ConfigureHttpApi(baseUrl: "http://asset.example/v1/", key: "", model: "asset-model"));

            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve();

            Assert.AreEqual(expected: "asset-model", actual: config.Model,
                message: "the model selected in the CoreAISettings asset must drive the live suite");
            Assert.AreEqual(expected: "http://asset.example/v1", actual: config.BaseUrl);
            Assert.AreEqual(expected: "file-key", actual: config.ApiKey,
                message: "the asset never holds a key; the local file still supplies it");
            Assert.IsTrue(condition: config.IsComplete);
        }

        [Test]
        public void Resolve_EnvVarsStillWinOverTheAsset()
        {
            UseAsset(a => a.ConfigureHttpApi(baseUrl: "http://asset.example/v1", key: "", model: "asset-model"));
            Environment.SetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvModel, value: "env-model");
            Environment.SetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvBaseUrl,
                value: "http://env.example/v1");

            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve();

            Assert.AreEqual(expected: "env-model", actual: config.Model);
            Assert.AreEqual(expected: "http://env.example/v1", actual: config.BaseUrl);
        }

        [Test]
        public void Resolve_PerTestModelOverride_WinsOverTheAsset()
        {
            UseAsset(a => a.ConfigureHttpApi(baseUrl: "http://asset.example/v1", key: "", model: "asset-model"));

            Assert.AreEqual(expected: "vision-model",
                actual: PlayModeOpenAiTestConfig.Resolve(modelOverride: "vision-model").Model);
        }

        [Test]
        public void Resolve_AssetWithoutHttpModel_FallsBackToTheLocalFile()
        {
            UseAsset(a => a.ConfigureOffline());

            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve();

            Assert.AreEqual(expected: "file-model", actual: config.Model);
            Assert.AreEqual(expected: "http://file.example/v1", actual: config.BaseUrl);
        }

        [Test]
        public void Resolve_NoAssetAtAll_FallsBackToTheLocalFile()
        {
            PlayModeOpenAiTestConfig.ProjectSettingsProvider = () => null;

            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve();

            Assert.AreEqual(expected: "file-model", actual: config.Model);
        }

        private void UseAsset(Action<CoreAISettingsAsset> configure)
        {
            _asset = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            configure(obj: _asset);
            CoreAISettingsAsset captured = _asset;
            PlayModeOpenAiTestConfig.ProjectSettingsProvider = () => captured;
        }
    }
}
