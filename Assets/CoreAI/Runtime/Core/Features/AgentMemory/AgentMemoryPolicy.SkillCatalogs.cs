using System;
using System.Collections.Generic;

namespace CoreAI.Ai
{
    public sealed partial class AgentMemoryPolicy
    {
        internal IProjectSkillSource ProjectSkillSource { get; set; }

        private readonly Dictionary<string, ILiveSkillCatalog> _externalSkillCatalogs =
            new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, SkillAuthoringRuntime> _builderSkillAuthoring =
            new(comparer: StringComparer.Ordinal);

        /// <summary>
        /// Runtime state of the skill authoring an <see cref="AgentBuilder.WithSkillAuthoring"/> role was built with:
        /// read by its <c>manage_skills</c> tool and coordinator on every call, so the public setters apply from the
        /// next call without rebuilding the agent.
        /// </summary>
        internal sealed class SkillAuthoringRuntime
        {
            private volatile bool _enabled = true;
            private volatile bool _published;
            private volatile SkillAuthoringLimits _limits;

            public SkillAuthoringRuntime(SkillAuthoringLimits limits)
            {
                _limits = limits ?? SkillAuthoringLimits.Default;
            }

            public bool Enabled
            {
                get => _enabled;
                set => _enabled = value;
            }

            /// <summary>True once the role is live; tool names then resolve against the role's current tools.</summary>
            public bool Published
            {
                get => _published;
                set => _published = value;
            }

            public SkillAuthoringLimits Limits
            {
                get => _limits;
                set => _limits = value ?? SkillAuthoringLimits.Default;
            }

            public ILlmTool ManageTool;
        }

        /// <summary>
        /// Installs a host-owned live catalog after role/profile composition. Scope changes are observed by
        /// the existing read and call proxies, including their per-request tool allowlist binding.
        /// </summary>
        public void SetSkillCatalogForRole(string roleId, ILiveSkillCatalog catalog)
        {
            if (string.IsNullOrWhiteSpace(value: roleId))
                throw new ArgumentException(message: "Role id is required.", paramName: nameof(roleId));
            if (catalog == null) throw new ArgumentNullException(paramName: nameof(catalog));
            roleId = roleId.Trim();
            lock (_lock)
            {
                _externalSkillCatalogs[key: roleId] = catalog;
            }

            AddToolForRole(roleId: roleId, tool: ReadSkillLlmTool.Create(skills: catalog));
            AddToolForRole(roleId: roleId,
                tool: CallSkillToolLlmTool.Create(skills: catalog,
                    directToolsProvider: DirectToolsProviderFor(roleId: roleId)));
        }

        /// <summary>
        /// Turns the skill authoring a role was built with (<see cref="AgentBuilder.WithSkillAuthoring"/>) on or off.
        /// It applies from the role's next turn: off removes <c>manage_skills</c> and its prompt line, and a
        /// <c>manage_skills</c> function captured earlier refuses; authored skills stay readable. Returns false
        /// when the role was not built with skill authoring (per-world authoring is switched through its provider).
        /// </summary>
        public bool SetSkillAuthoringEnabled(string roleId, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;
            roleId = roleId.Trim();
            lock (_lock)
            {
                if (!_builderSkillAuthoring.TryGetValue(key: roleId, value: out SkillAuthoringRuntime runtime))
                    return false;
                runtime.Enabled = enabled;
                if (runtime.ManageTool == null) return true;
                if (enabled)
                {
                    if (!_customTools.TryGetValue(key: roleId, value: out List<ILlmTool> tools))
                    {
                        tools = new List<ILlmTool>();
                        _customTools[key: roleId] = tools;
                    }

                    if (!tools.Exists(tool => ReferenceEquals(objA: tool, objB: runtime.ManageTool)))
                        tools.Add(item: runtime.ManageTool);
                    AddSkillAuthoringHintLocked(roleId: roleId);
                }
                else
                {
                    RemoveToolLocked(roleId: roleId, tool: runtime.ManageTool);
                    RemoveSkillAuthoringHintLocked(roleId: roleId);
                }

                return true;
            }
        }

        /// <summary>
        /// Replaces the limits of the skill authoring a role was built with; the next create, update or reload uses
        /// them. Returns false when the role was not built with skill authoring.
        /// </summary>
        public bool SetSkillAuthoringLimits(string roleId, SkillAuthoringLimits limits)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;
            lock (_lock)
            {
                if (!_builderSkillAuthoring.TryGetValue(key: roleId.Trim(), value: out SkillAuthoringRuntime runtime))
                    return false;
                runtime.Limits = limits;
                return true;
            }
        }

        /// <summary>True while the role offers <c>manage_skills</c>, whichever way authoring was enabled.</summary>
        public bool IsSkillAuthoringEnabled(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;
            lock (_lock)
            {
                return _customTools.TryGetValue(key: roleId.Trim(), value: out List<ILlmTool> tools) &&
                       tools.Exists(tool => tool != null && string.Equals(a: tool.Name, b: "manage_skills",
                           comparisonType: StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// The role's tools without the skill-proxy pruning of <see cref="GetToolsForRole"/>: what an authored skill may
        /// reference. A live skill catalog reads it while <see cref="GetToolsForRole"/> asks that catalog what it
        /// offers, so going through the pruning here would recurse.
        /// </summary>
        internal IReadOnlyList<ILlmTool> GetToolsForSkillResolution(string roleId)
        {
            return GetToolsForRole(roleId: roleId, pruneUnusedSkillProxies: false);
        }

        internal IReadOnlyList<SkillSet> GetHostSkillsForRole(string roleId)
        {
            lock (_lock)
            {
                return _roleSkillCatalogs.TryGetValue(key: roleId, value: out MutableSkillCatalog catalog)
                    ? new List<SkillSet>(collection: catalog)
                    : Array.Empty<SkillSet>();
            }
        }

        private void RegisterSkillCatalogTools(string roleId, MutableSkillCatalog host)
        {
            ILiveSkillCatalog effective;
            lock (_lock)
            {
                effective = _externalSkillCatalogs.TryGetValue(key: roleId, value: out ILiveSkillCatalog external)
                    ? external
                    : host;
            }

            AddToolForRole(roleId: roleId, tool: ReadSkillLlmTool.Create(skills: effective));
            AddToolForRole(roleId: roleId,
                tool: CallSkillToolLlmTool.Create(skills: effective,
                    directToolsProvider: DirectToolsProviderFor(roleId: roleId)));
        }

        internal void RemoveSkillAuthoringTool(string roleId, ILlmTool manageTool)
        {
            lock (_lock)
            {
                RemoveToolLocked(roleId: roleId, tool: manageTool);
            }
        }

        /// <summary>
        /// <paramref name="systemPrompt"/> without the authoring prompt line when <paramref name="offered"/> has no
        /// <c>manage_skills</c>: a restricted sub-agent of an authoring role, or a request without tools, is not told
        /// about a tool it cannot call.
        /// </summary>
        internal static string WithoutUnofferedSkillAuthoringHint(string systemPrompt, IReadOnlyList<ILlmTool> offered)
        {
            string hint = AgentConfig.SkillAuthoringPromptHint;
            if (string.IsNullOrEmpty(value: systemPrompt) ||
                systemPrompt.IndexOf(value: hint, comparisonType: StringComparison.Ordinal) < 0) return systemPrompt;
            if (offered != null)
                foreach (ILlmTool tool in offered)
                    if (tool != null &&
                        string.Equals(a: tool.Name, b: "manage_skills", comparisonType: StringComparison.Ordinal))
                        return systemPrompt;
            return systemPrompt.Replace(oldValue: "\n" + hint, newValue: "").Replace(oldValue: hint, newValue: "")
                .TrimEnd();
        }

        internal void AddSkillAuthoringHint(string roleId)
        {
            lock (_lock)
            {
                AddSkillAuthoringHintLocked(roleId: roleId);
            }
        }

        internal void RemoveSkillAuthoringHint(string roleId)
        {
            lock (_lock)
            {
                RemoveSkillAuthoringHintLocked(roleId: roleId);
            }
        }

        /// <summary>Records a published builder role's authoring state; a replaced one stops accepting edits.</summary>
        private void PublishBuilderSkillAuthoringLocked(string roleId, SkillAuthoringRuntime runtime)
        {
            if (_builderSkillAuthoring.TryGetValue(key: roleId, value: out SkillAuthoringRuntime previous) &&
                !ReferenceEquals(objA: previous, objB: runtime))
                previous.Enabled = false;
            if (runtime == null)
            {
                _builderSkillAuthoring.Remove(key: roleId);
                return;
            }

            runtime.Published = true;
            _builderSkillAuthoring[key: roleId] = runtime;
        }

        private void RemoveToolLocked(string roleId, ILlmTool tool)
        {
            if (tool == null || !_customTools.TryGetValue(key: roleId, value: out List<ILlmTool> tools)) return;
            tools.RemoveAll(candidate => ReferenceEquals(objA: candidate, objB: tool));
            if (tools.Count == 0) _customTools.Remove(key: roleId);
        }

        private void AddSkillAuthoringHintLocked(string roleId)
        {
            string hint = AgentConfig.SkillAuthoringPromptHint;
            _additionalSystemPrompts.TryGetValue(key: roleId, value: out string prompt);
            if (!string.IsNullOrEmpty(value: prompt) &&
                prompt.IndexOf(value: hint, comparisonType: StringComparison.Ordinal) >= 0) return;
            _additionalSystemPrompts[key: roleId] =
                string.IsNullOrWhiteSpace(value: prompt) ? hint : prompt.TrimEnd() + "\n" + hint;
        }

        private void RemoveSkillAuthoringHintLocked(string roleId)
        {
            if (!_additionalSystemPrompts.TryGetValue(key: roleId, value: out string prompt) || prompt == null) return;
            string hint = AgentConfig.SkillAuthoringPromptHint;
            string remaining = prompt.Replace(oldValue: "\n" + hint, newValue: "").Replace(oldValue: hint, newValue: "")
                .Trim();
            if (remaining.Length == 0)
                _additionalSystemPrompts.Remove(key: roleId);
            else
                _additionalSystemPrompts[key: roleId] = remaining;
        }
    }
}
