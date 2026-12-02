using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// One-click installer for the Git dependencies CoreAI needs in <c>Packages/manifest.json</c>.
    /// Existing dependency entries are left unchanged so projects that pin a branch,
    /// tag, or commit keep their selected version.
    /// </summary>
    public static class CoreAIDependencyInstaller
    {
        private const string MenuPath = "CoreAI/Setup/Install Git Dependencies";
        private const int MenuPriority = 0;

        /// <summary>
        /// Dependencies inserted into the manifest when the project does not already declare them.
        /// Order matches the README quick start so the install log is easy to skim.
        /// </summary>
        private static readonly (string Key, string Url)[] RequiredDependencies =
        {
            ("jp.hadashikick.vcontainer",
                "https://github.com/hadashiA/VContainer.git?path=VContainer/Assets/VContainer#1.19.0"),
            ("com.cysharp.messagepipe",
                "https://github.com/Cysharp/MessagePipe.git?path=src/MessagePipe.Unity/Assets/Plugins/MessagePipe"),
            ("com.cysharp.messagepipe.vcontainer",
                "https://github.com/Cysharp/MessagePipe.git?path=src/MessagePipe.Unity/Assets/Plugins/MessagePipe.VContainer"),
            ("com.cysharp.unitask",
                "https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask"),
            ("ai.undream.llm",
                "https://github.com/undreamai/LLMUnity.git")
        };

        [MenuItem(itemName: MenuPath, priority = MenuPriority)]
        public static void InstallDependencies()
        {
            string manifestPath = Path.Combine(path1: Path.GetDirectoryName(path: Application.dataPath) ?? string.Empty,
                path2: "Packages", path3: "manifest.json");
            if (!File.Exists(path: manifestPath))
            {
                EditorUtility.DisplayDialog(title: "CoreAI - Install Git Dependencies",
                    message: $"Packages/manifest.json was not found:\n{manifestPath}",
                    ok: "OK");
                return;
            }

            string original;
            try
            {
                original = File.ReadAllText(path: manifestPath, encoding: Encoding.UTF8);
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog(title: "CoreAI - Install Git Dependencies",
                    message: $"Failed to read manifest.json:\n{ex.Message}", ok: "OK");
                return;
            }

            DependencySectionLocator locator = DependencySectionLocator.TryLocate(manifestText: original);
            if (!locator.IsValid)
            {
                EditorUtility.DisplayDialog(title: "CoreAI - Install Git Dependencies",
                    message:
                    "Could not find the \"dependencies\" object in manifest.json. Edit it manually using the README quick-start table.",
                    ok: "OK");
                return;
            }

            List<string> added = new();
            List<string> alreadyPresent = new();
            string updated = original;

            foreach ((string key, string url) in RequiredDependencies)
            {
                if (DependenciesSectionContainsKey(manifestText: updated, key: key))
                {
                    alreadyPresent.Add(item: key);
                    continue;
                }

                if (!TryAddDependency(manifestText: updated, key: key, url: url, updated: out string next))
                {
                    EditorUtility.DisplayDialog(title: "CoreAI - Install Git Dependencies",
                        message: $"Adding '{key}' would produce invalid JSON in Packages/manifest.json. " +
                                 "Nothing was written; add the entries manually using the README quick-start table.",
                        ok: "OK");
                    return;
                }

                updated = next;
                added.Add(item: key);
            }

            if (added.Count == 0)
            {
                EditorUtility.DisplayDialog(title: "CoreAI - Install Git Dependencies",
                    message: BuildSummary(added: added, alreadyPresent: alreadyPresent),
                    ok: "OK");
                return;
            }

            // Preview before writing.
            bool confirmed = EditorUtility.DisplayDialog(
                title: "CoreAI - Install Git Dependencies",
                message: BuildSummary(added: added, alreadyPresent: alreadyPresent) +
                         "\n\nWrite these entries to Packages/manifest.json now? Unity will then resolve and recompile.",
                ok: "Apply", cancel: "Cancel");
            if (!confirmed) return;

            try
            {
                File.WriteAllText(path: manifestPath, contents: updated,
                    encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog(title: "CoreAI - Install Git Dependencies",
                    message: $"Failed to write manifest.json:\n{ex.Message}", ok: "OK");
                return;
            }

            CoreAISetupLog.Log(
                message: $"manifest.json updated. Added: {string.Join(separator: ", ", values: added)}.");

            // Triggers UPM resolution.
            UnityEditor.PackageManager.Client.Resolve();
            AssetDatabase.Refresh();
        }

        [MenuItem(itemName: MenuPath, validate = true)]
        private static bool ValidateInstallDependencies()
        {
            return !EditorApplication.isCompiling && !EditorApplication.isUpdating;
        }

        /// <summary>
        /// True when <paramref name="key"/> is declared inside the <c>dependencies</c> object of
        /// <paramref name="manifestText"/>. Scoped to that object so a same-named entry under
        /// <c>testables</c> or <c>scopedRegistries</c> is not mistaken for an installed dependency.
        /// </summary>
        public static bool DependenciesSectionContainsKey(string manifestText, string key)
        {
            if (string.IsNullOrEmpty(value: manifestText) || string.IsNullOrEmpty(value: key)) return false;

            DependencySectionLocator locator = DependencySectionLocator.TryLocate(manifestText: manifestText);
            if (!locator.IsValid) return false;

            // Match `"key":` on a key boundary so `com.cysharp.messagepipe` does not match
            // `com.cysharp.messagepipe.vcontainer` and vice versa.
            string needle = "\"" + key + "\"";
            int scanFrom = locator.DependenciesOpenBraceIndex;
            while (true)
            {
                int idx = manifestText.IndexOf(value: needle, startIndex: scanFrom,
                    comparisonType: StringComparison.Ordinal);
                if (idx < 0 || idx >= locator.DependenciesCloseBraceIndex) return false;

                int probe = idx + needle.Length;
                while (probe < manifestText.Length && char.IsWhiteSpace(c: manifestText[index: probe])) probe++;

                if (probe < manifestText.Length && manifestText[index: probe] == ':') return true;

                scanFrom = idx + needle.Length;
            }
        }

        /// <summary>
        /// Inserts <c>"key": "url"</c> as the first entry inside the <c>dependencies</c> object of
        /// <paramref name="manifestText"/>, writing the result to <paramref name="updated"/>. Returns
        /// <c>false</c> (leaving <paramref name="updated"/> equal to the input) when no dependencies
        /// object exists or the edited text would not parse as JSON. When the key is already declared the
        /// text is returned unchanged and the result is <c>true</c>.
        /// </summary>
        public static bool TryAddDependency(string manifestText, string key, string url, out string updated)
        {
            updated = manifestText;
            if (string.IsNullOrEmpty(value: manifestText) || string.IsNullOrWhiteSpace(value: key)) return false;

            if (DependenciesSectionContainsKey(manifestText: manifestText, key: key)) return true;

            DependencySectionLocator locator = DependencySectionLocator.TryLocate(manifestText: manifestText);
            if (!locator.IsValid) return false;

            string indent = locator.DetectIndent(manifestText: manifestText);
            string entry = $"\"{key}\": \"{url}\"";
            string inserted;
            if (locator.IsSectionEmpty(manifestText: manifestText))
            {
                // WHY: a trailing comma after the only entry makes manifest.json unparseable and Unity
                // then refuses to open the project.
                string lineBreak = manifestText[index: locator.InsertOffset - 1] == '\n' ? "" : "\n";
                inserted = lineBreak + indent + entry + "\n";
            }
            else
            {
                inserted = indent + entry + ",\n";
            }

            string candidate = manifestText.Insert(startIndex: locator.InsertOffset, value: inserted);
            if (!IsParseableJson(text: candidate)) return false;

            updated = candidate;
            return true;
        }

        private static bool IsParseableJson(string text)
        {
            return ManifestJsonSyntax.IsObject(text: text);
        }

        private static string BuildSummary(List<string> added, List<string> alreadyPresent)
        {
            StringBuilder sb = new();
            if (added.Count == 0)
            {
                sb.AppendLine(value: "All required dependencies are already present in Packages/manifest.json.");
            }
            else
            {
                sb.AppendLine(value: $"Will add {added.Count} dependency(ies):");
                foreach (string key in added) sb.AppendLine(value: $"  - {key}");
            }

            if (alreadyPresent.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(value: $"Already present (left untouched):");
                foreach (string key in alreadyPresent) sb.AppendLine(value: $"  - {key}");
            }

            return sb.ToString();
        }

        private readonly struct DependencySectionLocator
        {
            public bool IsValid { get; }
            public int InsertOffset { get; }
            public int DependenciesOpenBraceIndex { get; }
            public int DependenciesCloseBraceIndex { get; }

            private DependencySectionLocator(int insertOffset, int braceIndex, int closeBraceIndex)
            {
                IsValid = true;
                InsertOffset = insertOffset;
                DependenciesOpenBraceIndex = braceIndex;
                DependenciesCloseBraceIndex = closeBraceIndex;
            }

            public static DependencySectionLocator TryLocate(string manifestText)
            {
                int depIdx = manifestText.IndexOf(value: "\"dependencies\"", comparisonType: StringComparison.Ordinal);
                if (depIdx < 0) return default;

                int braceIdx = manifestText.IndexOf(value: '{', startIndex: depIdx);
                if (braceIdx < 0) return default;

                if (!TryFindMatchingBrace(text: manifestText, openBraceIndex: braceIdx,
                        closeBraceIndex: out int closeBraceIdx)) return default;

                // Insert just after the opening brace + newline so we end up on a fresh line.
                int insertOffset = braceIdx + 1;
                if (insertOffset < manifestText.Length && manifestText[index: insertOffset] == '\r') insertOffset++;

                if (insertOffset < manifestText.Length && manifestText[index: insertOffset] == '\n') insertOffset++;

                return new DependencySectionLocator(insertOffset: insertOffset, braceIndex: braceIdx,
                    closeBraceIndex: closeBraceIdx);
            }

            /// <summary>True when the dependencies object holds nothing but whitespace.</summary>
            public bool IsSectionEmpty(string manifestText)
            {
                for (int i = DependenciesOpenBraceIndex + 1; i < DependenciesCloseBraceIndex; i++)
                    if (!char.IsWhiteSpace(c: manifestText[index: i]))
                        return false;

                return true;
            }

            private static bool TryFindMatchingBrace(string text, int openBraceIndex, out int closeBraceIndex)
            {
                closeBraceIndex = -1;
                int depth = 0;
                bool inString = false;
                bool escaped = false;
                for (int i = openBraceIndex; i < text.Length; i++)
                {
                    char c = text[index: i];
                    if (inString)
                    {
                        if (escaped)
                            escaped = false;
                        else if (c == '\\')
                            escaped = true;
                        else if (c == '"') inString = false;

                        continue;
                    }

                    if (c == '"')
                    {
                        inString = true;
                    }
                    else if (c == '{')
                    {
                        depth++;
                    }
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            closeBraceIndex = i;
                            return true;
                        }
                    }
                }

                return false;
            }

            public string DetectIndent(string manifestText)
            {
                // Find the indent of the first existing dependency entry; default to 4 spaces.
                int probe = InsertOffset;
                StringBuilder indent = new();
                while (probe < manifestText.Length)
                {
                    char c = manifestText[index: probe];
                    if (c == ' ' || c == '\t')
                    {
                        indent.Append(value: c);
                        probe++;
                        continue;
                    }

                    break;
                }

                return indent.Length > 0 ? indent.ToString() : "    ";
            }
        }
    }
}
