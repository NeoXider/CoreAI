using System;
using System.Reflection;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>HTTP readiness must not depend on a native host, including in a WebGL player.</summary>
    public sealed class QwenDemoReadinessBackendEditModeTests
    {
        private CoreAISettingsAsset _settings;
        private MethodInfo _evaluate;

        [SetUp]
        public void SetUp()
        {
            Type readiness = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenDemoReadiness, CoreAI.Demos",
                throwOnError: false);
            if (readiness == null)
                Assert.Ignore(message: "CoreAI.Demos is not installed; Qwen demo readiness is unavailable.");

            _evaluate = readiness.GetMethod(name: "EvaluateBackendReadiness",
                bindingAttr: BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(anObject: _evaluate);
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            if (_settings != null) Object.DestroyImmediate(obj: _settings);
        }

        [TestCase(arg: RuntimePlatform.WindowsEditor)]
        [TestCase(arg: RuntimePlatform.WebGLPlayer)]
        public void ConfiguredHttpScope_DoesNotWaitForNativeHost(RuntimePlatform platform)
        {
            _settings.ConfigureHttpApi(baseUrl: "http://127.0.0.1:1234/v1", key: "", model: "qa-model");
            string error = Evaluate(ready: true, platform: platform, native: out bool native);
            Assert.IsNull(anObject: error);
            Assert.IsFalse(condition: native,
                message: "A configured HTTP scene must bypass native-host lookup and port polling.");
        }

        [Test]
        public void LocalBackend_OnUnsupportedPlatform_KeepsTheNativeLimitation()
        {
            _settings.ConfigureLlmUnity();
            string error = Evaluate(ready: true, platform: RuntimePlatform.WebGLPlayer, native: out bool native);
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: error));
            Assert.AreEqual(expected: LocalModelPlatformSupport.BrowserUnavailableMessage, actual: error);
            Assert.IsFalse(condition: native,
                message: "An unsupported native backend must fail before polling a host.");
        }

        [Test]
        public void LocalBackend_OnDesktop_StillRequiresNativeHostAndSocket()
        {
            _settings.ConfigureLlmUnity();
            Assert.IsNull(anObject: Evaluate(ready: true, platform: RuntimePlatform.WindowsEditor,
                native: out bool native));
            Assert.IsTrue(condition: native);
        }

        [Test]
        public void OfflineScope_DoesNotClaimReadiness()
        {
            _settings.ConfigureOffline();
            StringAssert.Contains(expected: "Offline",
                actual: Evaluate(ready: true, platform: RuntimePlatform.WindowsEditor, native: out bool native));
            Assert.IsFalse(condition: native);
        }

        [Test]
        public void HttpWithoutModel_DoesNotClaimReadiness()
        {
            _settings.ConfigureHttpApi(baseUrl: "http://127.0.0.1:1234/v1", key: "", model: "");
            StringAssert.Contains(expected: "model id",
                actual: Evaluate(ready: true, platform: RuntimePlatform.WindowsEditor, native: out bool native));
            Assert.IsFalse(condition: native);
        }

        [TestCase(arg: "not-an-endpoint")]
        [TestCase(arg: "file:///tmp/provider")]
        public void InvalidHttpEndpoint_DoesNotClaimReadiness(string endpoint)
        {
            _settings.ConfigureHttpApi(baseUrl: endpoint, key: "", model: "qa-model");
            StringAssert.Contains(expected: "http(s)",
                actual: Evaluate(ready: true, platform: RuntimePlatform.WindowsEditor, native: out bool native));
            Assert.IsFalse(condition: native);
        }

        [Test]
        public void HttpWithoutReadyScope_DoesNotClaimReadiness()
        {
            _settings.ConfigureHttpApi(baseUrl: "http://127.0.0.1:1234/v1", key: "", model: "qa-model");
            StringAssert.Contains(expected: "scope is not ready",
                actual: Evaluate(ready: false, platform: RuntimePlatform.WebGLPlayer, native: out bool native));
            Assert.IsFalse(condition: native);
        }

        [Test]
        public void ServerManagedHttp_AllowsTheServerToSelectTheModel()
        {
            _settings.ConfigureServerManagedApi(backendBaseUrl: "http://127.0.0.1:1234/v1", model: "",
                backendAuthToken: "");
            Assert.IsNull(anObject: Evaluate(ready: true, platform: RuntimePlatform.WebGLPlayer,
                native: out bool native));
            Assert.IsFalse(condition: native);
        }

        private string Evaluate(bool ready, RuntimePlatform platform, out bool native)
        {
            object[] arguments = { _settings, ready, platform, false };
            string error = (string)_evaluate.Invoke(obj: null, parameters: arguments);
            native = (bool)arguments[3];
            return error;
        }
    }
}
