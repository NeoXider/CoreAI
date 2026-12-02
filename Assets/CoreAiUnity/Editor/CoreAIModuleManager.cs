using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// Enable / disable the optional CoreAI modules from the editor:
    /// <list type="bullet">
    /// <item><b>LLM providers</b> — provider-backed HTTP/MEAI/LLMUnity implementations, enabled
    /// explicitly with <c>COREAI_LLM</c>. Portable orchestration, chat, and scripted/stub clients
    /// remain available without the symbol.</item>
    /// <item><b>Lua (Lua-CSharp)</b> — the managed, AOT-safe Lua runtime ships bundled inside the
    /// <c>com.neoxider.coreaimods</c> package (no external package to install). Lua is disabled by
    /// default; the <c>COREAI_LUA</c> scripting define opts a target into the runtime and its security
    /// surface (the runtime guards on <c>COREAI_LUA</c>).</item>
    /// <item><b>LLMUnity</b> — package <c>ai.undream.llm</c>; its presence sets <c>COREAI_HAS_LLMUNITY</c>.</item>
    /// <item><b>Markdown renderer</b> — package <c>com.neoxider.markdownrenderer</c>, pinned to a release; its presence
    /// sets <c>COREAI_HAS_MARKDOWN_RENDERER</c> and chat answers render as Markdown.</item>
    /// </list>
    /// "Enable + Update" runs <see cref="Client.Add(string)"/> with the canonical git URL, which both
    /// installs the package when missing and re-resolves it to the latest commit of its branch.
    /// </summary>
    public static class CoreAIModuleManager
    {
        private const string LlmUnityId = "ai.undream.llm";
        private const string LlmUnityUrl = "https://github.com/undreamai/LLMUnity.git";

        internal const string MarkdownRendererId = "com.neoxider.markdownrenderer";
        internal const string MarkdownRendererUrl = "https://github.com/NeoXider/NeoxiderMarkdownRenderer.git#v1.2.1";

        private const string LlmDefine = "COREAI_LLM";
        private const string LuaDefine = "COREAI_LUA";
        private const string MarkdownOffDefine = "COREAI_DISABLE_MARKDOWN_RENDERER";

        private static bool _busy;

        [MenuItem(itemName: "CoreAI/Setup/Modules/LLM Providers/Enable Providers", priority = 0)]
        public static void EnableLlm()
        {
            SetDefine(symbol: LlmDefine, enabled: true);
            EditorUtility.DisplayDialog(title: "CoreAI Modules",
                message: "LLM providers enabled. Concrete HTTP/MEAI and available LLMUnity implementations now " +
                         "compile for the current build target. Portable orchestration, chat, and scripted/stub " +
                         "clients are always available. COREAI_LUA remains an independent opt-in.",
                ok: "OK");
        }

        [MenuItem(itemName: "CoreAI/Setup/Modules/LLM Providers/Disable Providers", priority = 1)]
        public static void DisableLlm()
        {
            if (!EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message: "Disable provider-backed LLM implementations by removing COREAI_LLM?\n\nHTTP/MEAI/" +
                             "LLMUnity provider clients and their focused tests compile out. Portable orchestration, " +
                             "chat, scripted/stub clients, and required MEAI contracts remain available. Lua stays " +
                             "independently controlled by COREAI_LUA.",
                    ok: "Disable", cancel: "Cancel"))
                return;

            SetDefine(symbol: LlmDefine, enabled: false);
        }

        // ----------------------------------------------------------------- Lua (Lua-CSharp)

        [MenuItem(itemName: "CoreAI/Setup/Modules/Lua (Lua-CSharp)/Enable Lua", priority = 0)]
        public static void EnableLua()
        {
            SetDefine(symbol: LuaDefine, enabled: true);
            EditorUtility.DisplayDialog(title: "CoreAI Modules",
                message: "Lua enabled. The Lua-CSharp runtime is bundled with the CoreAI Mods package — there is " +
                         "no external package to install. Scripts recompile with all Lua features (sandbox, mods, " +
                         "logic slots, Full reflection) available.",
                ok: "OK");
        }

        [MenuItem(itemName: "CoreAI/Setup/Modules/Lua (Lua-CSharp)/Disable Lua", priority = 1)]
        public static void DisableLua()
        {
            if (!EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message:
                    "Disable Lua by removing COREAI_LUA?\n\nEvery Lua feature (sandbox, mods, logic slots, Full " +
                    "reflection) compiles out. The bundled Lua-CSharp assembly stays in the project; only " +
                    "the CoreAI Lua surface is removed. Re-enable from the same menu.",
                    ok: "Disable", cancel: "Cancel"))
                return;

            SetDefine(symbol: LuaDefine, enabled: false);
        }

        // ----------------------------------------------------------------- LLMUnity

        [MenuItem(itemName: "CoreAI/Setup/Modules/LLMUnity/Enable + Update to latest", priority = 20)]
        public static void EnableLlmUnity()
        {
            AddOrUpdatePackage(label: "LLMUnity", identifier: LlmUnityUrl);
        }

        [MenuItem(itemName: "CoreAI/Setup/Modules/LLMUnity/Remove package", priority = 21)]
        public static void RemoveLlmUnity()
        {
            if (!EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message:
                    "Remove the LLMUnity package entirely?\n\nCOREAI_HAS_LLMUNITY will unset and the local-LLM " +
                    "pipeline compiles out. HTTP/OpenAI-compatible backends are unaffected.",
                    ok: "Remove", cancel: "Cancel"))
                return;

            RemovePackage(label: "LLMUnity", packageName: LlmUnityId);
        }

        // ----------------------------------------------------------------- Markdown renderer

        [MenuItem(itemName: "CoreAI/Setup/Modules/Markdown Renderer/Install (v1.2.1)", priority = 30)]
        public static void InstallMarkdownRenderer()
        {
            if (!EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message:
                    "Install com.neoxider.markdownrenderer v1.2.1 from GitHub?\n\nChat answers in CoreAiChatPanel and " +
                    "the Hub then render as Markdown. It is a separate package with its own licence: Neoxider's " +
                    "changes are MIT, the original Markdown UIElement code stays under the Unity Companion License, " +
                    "and the bundled Markdig is BSD-2-Clause (see its LICENSE.md). Remove it from the same menu.",
                    ok: "Install", cancel: "Cancel"))
                return;

            AddOrUpdatePackage(label: "Markdown renderer", identifier: MarkdownRendererUrl);
        }

        [MenuItem(itemName: "CoreAI/Setup/Modules/Markdown Renderer/Remove package", priority = 31)]
        public static void RemoveMarkdownRenderer()
        {
            if (!EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message:
                    "Remove the Markdown renderer package?\n\nCOREAI_HAS_MARKDOWN_RENDERER will unset and chat answers " +
                    "go back to plain text. Nothing else changes.",
                    ok: "Remove", cancel: "Cancel"))
                return;

            RemovePackage(label: "Markdown renderer", packageName: MarkdownRendererId);
        }

        // ----------------------------------------------------------------- Status

        [MenuItem(itemName: "CoreAI/Setup/Modules/Report module status", priority = 40)]
        public static void ReportStatus()
        {
            if (!BeginRequest()) return;

            ListRequest list = Client.List(offlineMode: false, includeIndirectDependencies: false);
            Pump(request: list, () =>
            {
                string llmunity = DescribePackage(list: list, packageName: LlmUnityId);
                string markdown = DescribePackage(list: list, packageName: MarkdownRendererId);
                bool llmEnabled = HasDefine(symbol: LlmDefine);
                bool luaEnabled = HasDefine(symbol: LuaDefine);

                string message =
                    $"COREAI_LLM define: {(llmEnabled ? "SET (providers enabled)" : "not set")}\n" +
                    $"-> Provider-backed LLM implementations: {(llmEnabled ? "ENABLED" : "disabled")}\n" +
                    "-> Portable orchestration/chat + scripted/stub clients: ENABLED\n\n" +
                    $"Lua runtime: Lua-CSharp (bundled with CoreAI Mods)\n" +
                    $"COREAI_LUA define: {(luaEnabled ? "SET (Lua enabled)" : "not set")}\n" +
                    $"-> Lua effective: {(luaEnabled ? "ENABLED" : "disabled")}\n\n" +
                    $"LLMUnity package: {llmunity}\n" +
                    $"-> Local LLM effective: {(llmEnabled && llmunity != "not installed" ? "ENABLED" : "disabled")}\n\n" +
                    $"Markdown renderer package: {markdown}\n" +
                    $"-> Chat answers as Markdown: {(markdown != "not installed" && !HasDefine(symbol: MarkdownOffDefine) ? "ENABLED" : "disabled")}";

                EditorUtility.DisplayDialog(title: "CoreAI - Module status", message: message, ok: "OK");
            });
        }

        // ----------------------------------------------------------------- Helpers

        private static void AddOrUpdatePackage(string label, string identifier)
        {
            if (!BeginRequest()) return;

            AddRequest request = Client.Add(identifier: identifier);
            Pump(request: request, () =>
            {
                if (request.Status == StatusCode.Success)
                    CoreAIEditorLog.Log(message: $"{label}: installed/updated to {request.Result.packageId}.");
                else
                    EditorUtility.DisplayDialog(title: "CoreAI Modules",
                        message: $"{label}: install/update failed.\n\n{request.Error?.message}", ok: "OK");
            });
        }

        private static void RemovePackage(string label, string packageName)
        {
            if (!BeginRequest()) return;

            RemoveRequest request = Client.Remove(packageName: packageName);
            Pump(request: request, () =>
            {
                if (request.Status == StatusCode.Success)
                    CoreAIEditorLog.Log(message: $"{label}: package '{packageName}' removed.");
                else
                    EditorUtility.DisplayDialog(title: "CoreAI Modules",
                        message: $"{label}: removal failed.\n\n{request.Error?.message}", ok: "OK");
            });
        }

        private static string DescribePackage(ListRequest list, string packageName)
        {
            if (list.Status != StatusCode.Success || list.Result == null) return "unknown (list failed)";

            foreach (UnityEditor.PackageManager.PackageInfo info in list.Result)
                if (string.Equals(a: info.name, b: packageName, comparisonType: StringComparison.Ordinal))
                    return $"{info.version} ({info.source})";

            return "not installed";
        }

        private static bool BeginRequest()
        {
            if (_busy)
            {
                EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message: "A package operation is already running. Wait for it to finish.", ok: "OK");
                return false;
            }

            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                EditorUtility.DisplayDialog(title: "CoreAI Modules",
                    message: "Editor is busy compiling/updating. Try again in a moment.", ok: "OK");
                return false;
            }

            _busy = true;
            return true;
        }

        private static void EndRequest()
        {
            _busy = false;
        }

        // UPM requests resolve on the editor's main loop, so we must poll via EditorApplication.update
        // (a busy-wait would starve the resolver and deadlock).
        private static void Pump(Request request, Action onCompleted)
        {
            EditorUtility.DisplayProgressBar(title: "CoreAI Modules", info: "Resolving package via UPM...",
                progress: 0.5f);

            void Tick()
            {
                if (request == null || !request.IsCompleted) return;

                EditorApplication.update -= Tick;
                EditorUtility.ClearProgressBar();

                try
                {
                    onCompleted();
                }
                finally
                {
                    EndRequest();
                }
            }

            EditorApplication.update += Tick;
        }

        private static bool HasDefine(string symbol)
        {
            return GetDefines().Contains(item: symbol);
        }

        private static void SetDefine(string symbol, bool enabled)
        {
            List<string> defines = GetDefines();
            bool has = defines.Contains(item: symbol);
            if (enabled == has) return;

            if (enabled)
                defines.Add(item: symbol);
            else
                defines.RemoveAll(d => d == symbol);

            PlayerSettings.SetScriptingDefineSymbols(buildTarget: CurrentNamedBuildTarget(),
                defines: string.Join(separator: ";", values: defines));
            CoreAIEditorLog.Log(message: $"Scripting define '{symbol}' {(enabled ? "added" : "removed")}.");
        }

        private static List<string> GetDefines()
        {
            string raw = PlayerSettings.GetScriptingDefineSymbols(buildTarget: CurrentNamedBuildTarget());
            return raw.Split(separator: ';').Where(s => !string.IsNullOrWhiteSpace(value: s)).ToList();
        }

        private static NamedBuildTarget CurrentNamedBuildTarget()
        {
            BuildTargetGroup group = EditorUserBuildSettings.selectedBuildTargetGroup;
            if (group == BuildTargetGroup.Unknown) group = BuildTargetGroup.Standalone;

            return NamedBuildTarget.FromBuildTargetGroup(buildTargetGroup: group);
        }
    }
}
