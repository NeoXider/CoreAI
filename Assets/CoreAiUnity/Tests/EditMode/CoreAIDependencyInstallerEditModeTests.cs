using CoreAI.Editor;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Guards the <c>Packages/manifest.json</c> edit performed by
    /// <see cref="CoreAIDependencyInstaller"/>: the result must always be parseable JSON, and the
    /// "already installed" check must only consider the <c>dependencies</c> object.
    /// </summary>
    [TestFixture]
    public sealed class CoreAIDependencyInstallerEditModeTests
    {
        private const string Key = "com.cysharp.unitask";
        private const string Url = "https://github.com/Cysharp/UniTask.git";

        [Test]
        public void TryAddDependency_EmptyDependenciesObject_ProducesParseableJsonWithoutTrailingComma()
        {
            const string manifest = "{\n  \"dependencies\": {}\n}";

            Assert.IsTrue(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: manifest, key: Key,
                url: Url, updated: out string updated));

            JObject parsed = JObject.Parse(json: updated);
            Assert.AreEqual(expected: Url, actual: (string)parsed[propertyName: "dependencies"][key: Key]);
            Assert.IsFalse(condition: updated.Contains(value: ",\n}"),
                message: "An empty dependencies object must not gain a trailing comma.");
        }

        [Test]
        public void TryAddDependency_WhitespaceOnlyDependenciesObject_ProducesParseableJson()
        {
            const string manifest = "{\n  \"dependencies\": {\n  }\n}";

            Assert.IsTrue(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: manifest, key: Key,
                url: Url, updated: out string updated));

            JObject parsed = JObject.Parse(json: updated);
            Assert.AreEqual(expected: Url, actual: (string)parsed[propertyName: "dependencies"][key: Key]);
        }

        [Test]
        public void TryAddDependency_PopulatedDependenciesObject_KeepsExistingEntries()
        {
            const string manifest =
                "{\n  \"dependencies\": {\n    \"com.unity.ugui\": \"1.0.0\"\n  }\n}";

            Assert.IsTrue(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: manifest, key: Key,
                url: Url, updated: out string updated));

            JObject parsed = JObject.Parse(json: updated);
            Assert.AreEqual(expected: Url, actual: (string)parsed[propertyName: "dependencies"][key: Key]);
            Assert.AreEqual(expected: "1.0.0",
                actual: (string)parsed[propertyName: "dependencies"][key: "com.unity.ugui"]);
        }

        [Test]
        public void TryAddDependency_TwoInsertsIntoEmptyObject_StaysParseable()
        {
            const string manifest = "{\n  \"dependencies\": {}\n}";

            Assert.IsTrue(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: manifest, key: Key,
                url: Url, updated: out string once));
            Assert.IsTrue(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: once,
                key: "jp.hadashikick.vcontainer", url: "https://x",
                updated: out string twice));

            JObject parsed = JObject.Parse(json: twice);
            Assert.AreEqual(expected: Url, actual: (string)parsed[propertyName: "dependencies"][key: Key]);
            Assert.AreEqual(expected: "https://x",
                actual: (string)parsed[propertyName: "dependencies"][key: "jp.hadashikick.vcontainer"]);
        }

        [Test]
        public void DependenciesSectionContainsKey_KeyOnlyUnderTestables_IsNotReportedAsInstalled()
        {
            string manifest =
                "{\n  \"dependencies\": {\n    \"com.unity.ugui\": \"1.0.0\"\n  },\n" +
                $"  \"testables\": [\n    \"{Key}\"\n  ]\n}}";

            Assert.IsFalse(
                condition: CoreAIDependencyInstaller.DependenciesSectionContainsKey(manifestText: manifest, key: Key));
        }

        [Test]
        public void DependenciesSectionContainsKey_KeyInsideDependencies_IsReportedAsInstalled()
        {
            string manifest = $"{{\n  \"dependencies\": {{\n    \"{Key}\": \"{Url}\"\n  }}\n}}";

            Assert.IsTrue(
                condition: CoreAIDependencyInstaller.DependenciesSectionContainsKey(manifestText: manifest, key: Key));
        }

        [Test]
        public void TryAddDependency_KeyOnlyUnderTestables_StillAddsItToDependencies()
        {
            string manifest =
                "{\n  \"dependencies\": {},\n" +
                $"  \"testables\": [\n    \"{Key}\"\n  ]\n}}";

            Assert.IsTrue(condition: CoreAIDependencyInstaller.TryAddDependency(manifestText: manifest, key: Key,
                url: Url, updated: out string updated));

            JObject parsed = JObject.Parse(json: updated);
            Assert.AreEqual(expected: Url, actual: (string)parsed[propertyName: "dependencies"][key: Key]);
        }
    }
}
