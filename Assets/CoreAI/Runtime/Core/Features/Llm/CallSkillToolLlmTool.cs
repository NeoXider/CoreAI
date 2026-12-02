using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>Resolves a proxy call once so execution policy and invocation use the same permitted target.</summary>
    public interface IResolvedLlmToolCallProvider
    {
        bool TryResolveInvocation(IDictionary<string, object> arguments,
            out ResolvedLlmToolInvocation invocation, out string error);
    }

    /// <summary>
    /// A tool that turns its call into a call of another tool of the same request. The execution policy hands it the
    /// tools that request offers, so it cannot reach a tool the request left out (a read-only turn, an allowlist, a
    /// reduced sub-agent), whatever the role holds besides.
    /// </summary>
    internal interface IRequestToolRouter
    {
        /// <param name="arguments">The call's arguments.</param>
        /// <param name="requestTools">The tools offered to the request the call runs in.</param>
        /// <param name="invocation">The target call.</param>
        /// <param name="error">Why there is none.</param>
        bool TryResolveInvocation(IDictionary<string, object> arguments, IReadOnlyList<ILlmTool> requestTools,
            out ResolvedLlmToolInvocation invocation, out string error);
    }

    internal interface IConditionalRequestToolRouter : IRequestToolRouter
    {
        bool ShouldRoute(IDictionary<string, object> arguments, IReadOnlyList<ILlmTool> requestTools);
    }

    /// <summary>A bound target and argument snapshot; resolving a later catalog version cannot change this call.</summary>
    public sealed class ResolvedLlmToolInvocation
    {
        private readonly SkillToolDescriptor _descriptor;
        private readonly JObject _arguments;
        private readonly Func<string, string> _rewriteResult;
        private readonly AIFunction _boundFunction;
        private string _argumentsJson;

        internal ResolvedLlmToolInvocation(SkillToolDescriptor descriptor, JObject arguments)
            : this(descriptor: descriptor, arguments: arguments, rewriteResult: null)
        {
        }

        /// <param name="rewriteResult">
        /// Applied to the target's serialized result before the model reads it; null leaves it as it is. A router
        /// whose arguments are named differently from its target's uses it so a refusal names what the model sent.
        /// </param>
        internal ResolvedLlmToolInvocation(SkillToolDescriptor descriptor, JObject arguments,
            Func<string, string> rewriteResult)
        {
            _descriptor = descriptor;
            _arguments = arguments ?? new JObject();
            _rewriteResult = rewriteResult;
        }

        private ResolvedLlmToolInvocation(ResolvedLlmToolInvocation source, AIFunction boundFunction)
        {
            _descriptor = source._descriptor;
            _arguments = source._arguments;
            _rewriteResult = source._rewriteResult;
            _boundFunction = boundFunction;
            RunsItsOwnFunction = source.RunsItsOwnFunction;
        }

        /// <summary>
        /// True when the invocation's function is not the target tool's own (a router's operation that only borrows
        /// the target's identity and rules, such as a search across the skills a reader holds). Such an invocation is
        /// never re-bound to the target's function.
        /// </summary>
        internal bool RunsItsOwnFunction { get; set; }

        /// <summary>
        /// This invocation, run through <paramref name="function"/>: the function the request bound for the target,
        /// so whatever the host wrapped around it runs for a routed call as it does for a direct one.
        /// </summary>
        internal ResolvedLlmToolInvocation BoundTo(AIFunction function)
        {
            return function == null || RunsItsOwnFunction
                ? this
                : new ResolvedLlmToolInvocation(source: this, boundFunction: function);
        }

        internal ResolvedLlmToolInvocation WithResultRewriter(Func<string, string> rewrite) =>
            new ResolvedLlmToolInvocation(descriptor: _descriptor, arguments: _arguments,
                rewriteResult: text => rewrite(arg: _rewriteResult == null ? text : _rewriteResult(arg: text)))
            {
                RunsItsOwnFunction = RunsItsOwnFunction
            };

        public ILlmTool SourceTool => _descriptor.SourceTool;
        public string Name => _descriptor.Name;

        // WHY built from the parsed object: the arguments arrive as ONE JSON string, and this call used to
        // parse it three times per skill tool call - once to validate it, once here for the
        // duplicate-call signature, once again to invoke. The parse happens once, in the resolver.
        public IDictionary<string, object> Arguments => new ReadOnlyDictionary<string, object>(
            dictionary: SkillSetToolResolver.CreateArguments(args: _arguments));

        /// <summary>Compact JSON of the captured arguments, produced on first use for JSON-invocable tools.</summary>
        private string ArgumentsJson => _argumentsJson ??= _arguments.ToString(formatting: Formatting.None);

        /// <summary>Invokes the captured binding, honoring cancellation before any tool body is entered.</summary>
        public async Task<object> InvokeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result = _boundFunction != null
                ? await _boundFunction.InvokeAsync(
                    arguments: SkillSetToolResolver.CreateArguments(args: _arguments),
                    cancellationToken: cancellationToken)
                : _descriptor.JsonTool != null
                    ? await _descriptor.JsonTool.InvokeJsonAsync(argumentsJson: ArgumentsJson,
                        cancellationToken: cancellationToken)
                    : await _descriptor.Function.InvokeAsync(
                        arguments: SkillSetToolResolver.CreateArguments(args: _arguments),
                        cancellationToken: cancellationToken);
            string serialized = SkillSetToolResolver.SerializeResult(result: result);
            return _rewriteResult == null ? serialized : _rewriteResult(arg: serialized);
        }
    }

    /// <summary>
    /// LLM tool that invokes a named runtime skill.
    /// </summary>
    public static class CallSkillToolLlmTool
    {
        /// <summary>Binds declarative memory targets for one admitted role without changing a shared catalog.</summary>
        public static ILlmTool BindForRole(ILlmTool proxy, IAgentMemoryStore store, string roleId)
        {
            if (!(proxy is CallSkillToolProxy) && !ReadSkillLlmTool.IsReadSkillProxy(proxy: proxy)) return proxy;
            return BindProxy(proxy: proxy, binding: new RoleBinding(store: store, roleId: roleId));
        }

        /// <summary>
        /// Binds one invocation's discovery and invocation proxies to the same role-local descriptors. The
        /// <c>call_skill_tool</c> proxy also reaches top-level tools only among <paramref name="tools"/>: a tool the
        /// request did not offer (a sub-agent allowlist, a per-request restriction) stays out of reach even when the
        /// model names it through the wrapper or an agent-written skill lists it.
        /// </summary>
        public static IReadOnlyList<ILlmTool> BindToolsForRole(IReadOnlyList<ILlmTool> tools,
            IAgentMemoryStore store, string roleId)
        {
            if (tools == null || tools.Count == 0) return Array.Empty<ILlmTool>();
            List<ILlmTool> bound = new(capacity: tools.Count);
            RoleBinding binding = null;
            IReadOnlyList<ILlmTool> offered = new List<ILlmTool>(collection: tools).AsReadOnly();
            foreach (ILlmTool tool in tools)
                if (tool is CallSkillToolProxy callProxy)
                {
                    binding ??= new RoleBinding(store: store, roleId: roleId);
                    bound.Add(item: callProxy.BindForRole(binding: binding, directToolsProvider: () => offered));
                }
                else if (ReadSkillLlmTool.IsReadSkillProxy(proxy: tool))
                {
                    binding ??= new RoleBinding(store: store, roleId: roleId);
                    bound.Add(item: BindProxy(proxy: tool, binding: binding));
                }
                else
                {
                    bound.Add(item: tool);
                }

            return bound.AsReadOnly();
        }

        /// <summary>
        /// <paramref name="tools"/> with every <c>call_skill_tool</c> proxy confined to that list: its fallback to
        /// top-level tools, and the tools an agent-written skill lists, reach only what the list offers. The
        /// orchestrator applies it to every request with an allowlist, so a restricted request cannot reach a role
        /// tool through the wrapper, whichever client or tool loop runs it. Skill tools of host skills are unchanged.
        /// </summary>
        internal static IReadOnlyList<ILlmTool> ConfineToOffered(IReadOnlyList<ILlmTool> tools)
        {
            if (tools == null || tools.Count == 0) return tools;
            IReadOnlyList<ILlmTool> offered = new List<ILlmTool>(collection: tools).AsReadOnly();
            List<ILlmTool> confined = new(capacity: tools.Count);
            foreach (ILlmTool tool in tools)
                confined.Add(item: tool is CallSkillToolProxy proxy
                    ? proxy.WithDirectTools(directToolsProvider: () => offered)
                    : tool);
            return confined;
        }

        /// <summary>
        /// True for a <c>call_skill_tool</c> proxy whose skills expose no tool at the moment. Such a proxy could only
        /// forward to the role's own top-level tools, a second way to call what the role already calls directly,
        /// so <c>AgentMemoryPolicy.GetToolsForRole</c> does not offer it. A live catalog that later gains a skill
        /// with tools brings it back.
        /// </summary>
        internal static bool OffersNoSkillTools(ILlmTool tool)
        {
            return tool is CallSkillToolProxy proxy && !proxy.HasSkillTools;
        }

        /// <summary>The refusal of a <c>call_skill_tool</c> call while it is not offered, naming the direct tool.</summary>
        internal static string DescribeNotOffered(string directToolName)
        {
            return string.IsNullOrEmpty(value: directToolName)
                ? "call_skill_tool is not available: no skill here has tools of its own. Call the tools listed " +
                  "under Available tools directly."
                : $"call_skill_tool is not available: '{directToolName}' is one of your own tools. Call " +
                  $"{directToolName} directly with the same arguments; nothing ran.";
        }

        /// <summary>
        /// Result text of a <c>call_skill_tool</c> call made by a request that carries no role id.
        /// </summary>
        internal const string MissingRoleError =
            "call_skill_tool needs the agent's role id to run a skill tool, and this request has none. " +
            "The host must send the request with a role (AgentRoleId / AiTaskRequest.RoleId); call the tool " +
            "directly if it is offered as a top-level tool.";

        private static ILlmTool BindProxy(ILlmTool proxy, RoleBinding binding)
        {
            // WHY no throw for a missing role: binding happens while the request is being built, so a throw
            // here failed the whole turn before the model said a word. The bound proxy refuses each call with
            // a reported tool error instead (TryResolveInvocation), which the model and the trace both see.
            if (proxy is CallSkillToolProxy skillProxy) return skillProxy.BindForRole(binding: binding);

            return ReadSkillLlmTool.BindForRole(proxy: proxy, binding: binding);
        }

        /// <summary>Invocation-owned descriptor snapshots shared by paired skill proxies.</summary>
        internal sealed class RoleBinding
        {
            private readonly IAgentMemoryStore _store;
            private readonly string _roleId;
            private readonly object _gate = new();
            private readonly Dictionary<SkillSet, IReadOnlyList<SkillToolDescriptor>> _descriptors = new();
            private AIFunction _memoryFunction;

            internal RoleBinding(IAgentMemoryStore store, string roleId)
            {
                _store = store ?? throw new ArgumentNullException(paramName: nameof(store));
                _roleId = roleId?.Trim();
            }

            /// <summary>True when the binding belongs to an admitted, non-empty role id.</summary>
            internal bool HasRole => !string.IsNullOrWhiteSpace(value: _roleId);

            internal void RequireRole()
            {
                if (string.IsNullOrWhiteSpace(value: _roleId))
                    throw new ArgumentException(message: "An admitted role id is required.", paramName: "roleId");
            }

            internal IReadOnlyList<SkillToolDescriptor> GetDescriptors(SkillSet skill)
            {
                if (skill == null) return Array.Empty<SkillToolDescriptor>();
                lock (_gate)
                {
                    if (_descriptors.TryGetValue(key: skill, value: out IReadOnlyList<SkillToolDescriptor> cached))
                        return cached;
                    List<SkillToolDescriptor> bound = new();
                    foreach (SkillToolDescriptor descriptor in SkillSetToolResolver.BuildDescriptors(skill: skill))
                        bound.Add(item: BindDescriptor(descriptor: descriptor));

                    IReadOnlyList<SkillToolDescriptor> snapshot = bound.AsReadOnly();
                    _descriptors.Add(key: skill, value: snapshot);
                    return snapshot;
                }
            }

            internal IEnumerable<SkillToolDescriptor> GetCatalogDescriptors(IReadOnlyList<SkillSet> skills)
            {
                foreach (SkillSet skill in skills)
                foreach (SkillToolDescriptor descriptor in GetDescriptors(skill: skill))
                    yield return descriptor;
            }

            internal SkillToolDescriptor BindDescriptor(SkillToolDescriptor descriptor)
            {
                if (!(descriptor?.SourceTool is AgentMemory.MemoryLlmTool)) return descriptor;
                if (!HasRole)
                    // WHY a non-invocable copy, not a throw: memory has no partition without a role, and the
                    // catalog is still listed by read_skill and by the refusal text of call_skill_tool.
                    return new SkillToolDescriptor(skill: descriptor.Skill, sourceTool: descriptor.SourceTool,
                        name: descriptor.Name,
                        description: descriptor.Description, parametersSchema: descriptor.ParametersSchema,
                        jsonTool: null, function: null);

                lock (_gate)
                {
                    RequireRole();
                    _memoryFunction ??= new MemoryTool(store: _store, roleId: _roleId).CreateAIFunction();
                    if (ReferenceEquals(objA: descriptor.Function, objB: _memoryFunction)) return descriptor;
                    return new SkillToolDescriptor(skill: descriptor.Skill, sourceTool: descriptor.SourceTool,
                        name: descriptor.Name,
                        description: descriptor.Description, parametersSchema: _memoryFunction.JsonSchema.ToString(),
                        jsonTool: null, function: _memoryFunction);
                }
            }
        }

        /// <summary>
        /// Creates the <c>call_skill_tool</c> tool.
        /// </summary>
        public static ILlmTool Create(IReadOnlyList<SkillSet> skills)
        {
            return Create(skills: skills, allowedToolNames: null, directToolsProvider: null);
        }

        /// <summary>
        /// Creates the <c>call_skill_tool</c> tool that also accepts the agent's OWN top-level tool
        /// names, resolved through <paramref name="directToolsProvider"/> at call time.
        /// </summary>
        /// <remarks>
        /// WHY: a skill's instructions teach the model to reach its tools through this wrapper, and the
        /// model generalises — it wraps top-level tools by analogy. Refusing that call is pedantry with
        /// a real cost: the refusal is an ordinary tool RESULT, not an error, so the model reads
        /// "not found", apologises in prose and moves on. Downstream this looked like "the model rarely
        /// spawns a quiz" — the model asked for it every time and we declined. The wrapper knows what
        /// was meant, so it does it. The provider is a callback, not a list, because tools are still
        /// being registered while this tool is built.
        /// </remarks>
        public static ILlmTool Create(
            IReadOnlyList<SkillSet> skills,
            Func<IReadOnlyList<ILlmTool>> directToolsProvider)
        {
            return Create(skills: skills, allowedToolNames: null, directToolsProvider: directToolsProvider);
        }

        internal static ILlmTool Create(
            IReadOnlyList<SkillSet> skills,
            IReadOnlyCollection<string> allowedToolNames,
            Func<IReadOnlyList<ILlmTool>> directToolsProvider)
        {
            return new CallSkillToolProxy(skills: skills, allowedToolNames: allowedToolNames,
                directToolsProvider: directToolsProvider);
        }

        private sealed class CallSkillToolProxy : LlmToolBase, IAIFunctionLlmTool, ISkillSetMetaLlmTool,
            IResolvedLlmToolCallProvider
        {
            private readonly IReadOnlyList<SkillSet> _skills;

            private readonly IReadOnlyCollection<string> _allowedToolNames;

            private readonly Func<IReadOnlyList<ILlmTool>> _directToolsProvider;
            private readonly RoleBinding _roleBinding;
            private AIFunction _function;

            // WHY: When the backing list is a live MutableSkillCatalog (skill authoring), the tool map
            // follows the catalog so a tool exposed by a just-authored skill is immediately invocable.
            // It is rebuilt only when the catalog's version moves: building it creates every skill tool's
            // MEAI function by reflection and serializes every schema, and doing that on every call made
            // each call_skill_tool invocation (and each per-request allowlist probe) pay the full cost of
            // registering the catalog again.
            private readonly ILiveSkillCatalog _liveCatalog;
            private readonly object _liveMapGate = new();
            private readonly Dictionary<string, SkillToolDescriptor> _toolsByName;
            private LiveToolMap _liveMap;

            private sealed class LiveToolMap
            {
                public LiveToolMap(long version, Dictionary<string, SkillToolDescriptor> map)
                {
                    Version = version;
                    Map = map;
                }

                public long Version { get; }
                public Dictionary<string, SkillToolDescriptor> Map { get; }
            }

            public CallSkillToolProxy(
                IReadOnlyList<SkillSet> skills,
                IReadOnlyCollection<string> allowedToolNames,
                Func<IReadOnlyList<ILlmTool>> directToolsProvider,
                RoleBinding roleBinding = null)
            {
                if (skills == null) throw new ArgumentNullException(paramName: nameof(skills));
                _liveCatalog = skills as ILiveSkillCatalog;
                _skills = _liveCatalog ?? (IReadOnlyList<SkillSet>)new List<SkillSet>(collection: skills).AsReadOnly();
                // WHY live catalogs are not walked here: they validate every change themselves, and walking one makes
                // a scoped catalog read its store while the policy that builds this proxy holds its lock.
                if (roleBinding == null && _liveCatalog == null) SkillSetToolResolver.ValidateCatalog(skills: _skills);
                _allowedToolNames = allowedToolNames == null
                    ? null
                    : new List<string>(collection: allowedToolNames).AsReadOnly();
                _directToolsProvider = directToolsProvider;
                _roleBinding = roleBinding;
                _toolsByName = _liveCatalog != null
                    ? null
                    : BuildToolMap(skills: _skills, allowedToolNames: allowedToolNames, roleBinding: roleBinding);
            }

            private Dictionary<string, SkillToolDescriptor> ResolveToolMap()
            {
                if (_liveCatalog == null) return _toolsByName;

                LiveToolMap cached = Volatile.Read(location: ref _liveMap);
                if (cached != null && cached.Version == _liveCatalog.Version) return cached.Map;

                lock (_liveMapGate)
                {
                    cached = _liveMap;
                    // WHY the version is read BEFORE building: a catalog change that lands during the
                    // build leaves the map tagged with the older version, so the next call rebuilds.
                    long version = _liveCatalog.Version;
                    if (cached != null && cached.Version == version) return cached.Map;

                    Dictionary<string, SkillToolDescriptor>
                        map = BuildToolMap(skills: _skills, allowedToolNames: _allowedToolNames,
                            roleBinding: _roleBinding);
                    Volatile.Write(location: ref _liveMap, value: new LiveToolMap(version: version, map: map));
                    return map;
                }
            }

            public ILlmTool BindForRole(RoleBinding binding)
            {
                return BindForRole(binding: binding, directToolsProvider: _directToolsProvider);
            }

            public ILlmTool BindForRole(RoleBinding binding, Func<IReadOnlyList<ILlmTool>> directToolsProvider)
            {
                return new CallSkillToolProxy(skills: _skills, allowedToolNames: _allowedToolNames,
                    directToolsProvider: directToolsProvider, roleBinding: binding);
            }

            public ILlmTool WithDirectTools(Func<IReadOnlyList<ILlmTool>> directToolsProvider)
            {
                return BindForRole(binding: _roleBinding, directToolsProvider: directToolsProvider);
            }

            public override string Name => "call_skill_tool";

            public override string Description =>
                "Call a tool from a skill with tool_name and arguments_json (a JSON object string with the tool's parameters). " +
                "Call read_skill first to learn the available tools and their parameters, unless the request already " +
                "gives the exact tool name and argument keys - then call this directly.";

            public override string ParametersSchema =>
                "{\"type\":\"object\",\"properties\":{\"tool_name\":{\"type\":\"string\",\"description\":\"Skill tool name returned by read_skill.\"},\"arguments_json\":{\"type\":\"string\",\"description\":\"JSON object string with the skill tool parameters.\"}},\"required\":[\"tool_name\",\"arguments_json\"]}";

            // WHY: unresolved proxies are conservative; policy uses the captured target contract once resolved.
            public override bool AllowDuplicates => false;

            public bool ContainsSkillTool(string toolName)
            {
                return !string.IsNullOrWhiteSpace(value: toolName) &&
                       ResolveToolMap().ContainsKey(key: toolName.Trim());
            }

            /// <summary>Whether a skill of the catalog exposes at least one tool the allowlist permits.</summary>
            public bool HasSkillTools => ResolveToolMap().Count > 0;

            public ILlmTool RestrictTo(IReadOnlyCollection<string> allowedToolNames)
            {
                return new CallSkillToolProxy(skills: _skills,
                    allowedToolNames: SkillSetToolResolver.IntersectAllowlist(current: _allowedToolNames,
                        requested: allowedToolNames), directToolsProvider: _directToolsProvider,
                    roleBinding: _roleBinding);
            }

            public bool TryResolveInvocation(IDictionary<string, object> arguments,
                out ResolvedLlmToolInvocation invocation, out string error)
            {
                invocation = null;
                error = null;
                if (_roleBinding != null && !_roleBinding.HasRole)
                {
                    error = MissingRoleError;
                    return false;
                }

                if (!TryReadString(arguments: arguments, name: "tool_name", value: out string name) ||
                    string.IsNullOrWhiteSpace(value: name))
                {
                    error = "tool_name must be a non-empty string.";
                    return false;
                }

                if (!TryReadString(arguments: arguments, name: "arguments_json", value: out string json))
                {
                    error = "arguments_json must be a JSON object string.";
                    return false;
                }

                string trimmed = name.Trim();
                Dictionary<string, SkillToolDescriptor> map = ResolveToolMap();
                if (!map.TryGetValue(key: trimmed, value: out SkillToolDescriptor descriptor))
                {
                    descriptor = ResolveDirectTool(toolName: trimmed);
                }
                else if (_directToolsProvider != null &&
                         SkillAuthoringCoordinator.IsAgentAuthored(skill: descriptor.Skill))
                {
                    // WHY re-resolved on every call: an agent-written skill holds no grant of its own. Its tool runs
                    // only while the role (this request, when bound per invocation) still has it, and as the
                    // instance registered now, not the one captured when the skill was written.
                    SkillSet authored = descriptor.Skill;
                    descriptor = ResolveGrantedTool(toolName: trimmed);
                    if (descriptor == null)
                    {
                        error = $"Tool '{trimmed}' listed by the agent-written skill '{authored.Name}' is not one of " +
                                "this role's current tools; nothing ran.";
                        return false;
                    }
                }

                descriptor = _roleBinding?.BindDescriptor(descriptor: descriptor) ?? descriptor;
                if (descriptor == null || !descriptor.CanInvoke)
                {
                    error = $"Tool '{trimmed}' is unavailable for this skill call.";
                    return false;
                }

                JObject parsed;
                try
                {
                    parsed = JObject.Parse(json: json);
                }
                catch (JsonException ex)
                {
                    error = $"Invalid JSON arguments: {ex.Message}";
                    return false;
                }

                // WHY the direct path's repair, against the target's own function: a "True" for a boolean or a
                // modId for mod_id must not fail here when the same call made directly would run.
                if (descriptor.PreflightFunction != null)
                {
                    AIFunctionArguments repaired = SkillSetToolResolver.CreateArguments(args: parsed);
                    LlmToolArgumentRepair.Outcome repair =
                        LlmToolArgumentRepair.Repair(function: descriptor.PreflightFunction, arguments: repaired);
                    if (!string.IsNullOrEmpty(value: repair.Refusal))
                    {
                        error = repair.Refusal + $" Retry call_skill_tool with tool_name=\"{descriptor.Name}\".";
                        return false;
                    }

                    parsed = Rebuild(original: parsed, repaired: repaired);
                }

                // WHY before binding: a missing required parameter used to reach MEAI, which threw
                // "The arguments dictionary is missing a value for the required parameter 'x'" from
                // INSIDE the invocation boundary. The model got a bare binder message (no tool, no
                // expected parameters, nothing about the name it used instead), and the policy had to
                // treat the call as possibly executed. Checked here it is a schema error that provably
                // never entered the tool body, and the text says how to retry in one step.
                string missingError =
                    SkillSetToolResolver.DescribeMissingRequiredArguments(descriptor: descriptor, arguments: parsed);
                if (missingError != null)
                {
                    error = missingError;
                    return false;
                }

                // WHY the same structural preflight as the direct path: a value of the wrong type
                // ("yes" for a bool, "many" for an int) used to fail inside MEAI's binder just like a
                // missing key did, with the same consequences - a bare binder message and a call the
                // policy had to treat as possibly executed. Run against the binder that will actually
                // bind (PreflightFunction) with the very arguments the invocation will hand it, so a
                // refusal here is a proof and never stricter than MEAI.
                if (descriptor.PreflightFunction != null &&
                    !LlmToolArgumentPreflight.TryBindArgumentsStructurally(function: descriptor.PreflightFunction,
                        normalized: SkillSetToolResolver.CreateArguments(args: parsed),
                        bindingError: out string bindingError))
                {
                    error = SkillSetToolResolver.DescribeArgumentTypeMismatch(descriptor: descriptor,
                        bindingError: bindingError);
                    return false;
                }

                invocation = new ResolvedLlmToolInvocation(descriptor: descriptor, arguments: parsed);
                return true;
            }

            /// <summary>
            /// The arguments object after a repair: every untouched value keeps its original token (a nested object
            /// stays an object for a JSON-invocable tool), a renamed one moves with its token, a coerced scalar is
            /// written as its new value.
            /// </summary>
            private static JObject Rebuild(JObject original, IDictionary<string, object> repaired)
            {
                JObject result = new();
                foreach (KeyValuePair<string, object> pair in repaired)
                {
                    JToken token = original.TryGetValue(propertyName: pair.Key, comparison: StringComparison.Ordinal,
                                       value: out JToken same) &&
                                   Equals(objA: LlmToolArgumentNormalizer.NormalizeValue(token: same), objB: pair.Value)
                        ? same
                        : FindMoved(original: original, repaired: repaired, value: pair.Value);
                    result[propertyName: pair.Key] = token != null
                        ? token.DeepClone()
                        : pair.Value == null
                            ? JValue.CreateNull()
                            : new JValue(value: pair.Value);
                }

                return result;
            }

            private static JToken FindMoved(JObject original, IDictionary<string, object> repaired, object value)
            {
                foreach (JProperty property in original.Properties())
                    if (!repaired.ContainsKey(key: property.Name) &&
                        Equals(objA: LlmToolArgumentNormalizer.NormalizeValue(token: property.Value), objB: value))
                        return property.Value;

                return null;
            }

            private static bool TryReadString(IDictionary<string, object> arguments, string name, out string value)
            {
                value = null;
                if (arguments == null || !arguments.TryGetValue(key: name, value: out object raw)) return false;
                if (raw is string text)
                {
                    value = text;
                    return true;
                }

                if (raw is System.Text.Json.JsonElement element &&
                    element.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    value = element.GetString();
                    return true;
                }

                if (raw is JValue token && token.Type == JTokenType.String)
                {
                    value = token.Value<string>();
                    return true;
                }

                return false;
            }

            /// <summary>
            /// Finds a top-level tool of the same agent by name, or null when there is none.
            /// </summary>
            /// <remarks>
            /// Runs only after the skill map missed, so building the bindings here costs nothing on the
            /// normal path. Meta-tools are skipped: dispatching the wrapper into itself would recurse.
            /// The session allowlist still applies — a tool the turn is not allowed to call must not
            /// become callable just because the name arrived wrapped.
            /// </remarks>
            private SkillToolDescriptor ResolveDirectTool(string toolName)
            {
                IReadOnlyList<ILlmTool> tools = _directToolsProvider?.Invoke();
                if (tools == null || tools.Count == 0 || string.IsNullOrWhiteSpace(value: toolName)) return null;

                List<ILlmTool> candidates = new();
                foreach (ILlmTool tool in tools)
                    if (tool != null && !(tool is ISkillSetMetaLlmTool))
                        candidates.Add(item: tool);

                foreach (SkillToolDescriptor descriptor in SkillSetToolResolver.BuildToolDescriptors(tools: candidates))
                {
                    if (descriptor == null) continue;

                    if (!string.Equals(a: descriptor.Name, b: toolName,
                            comparisonType: StringComparison.OrdinalIgnoreCase)) continue;

                    return IsAllowed(toolName: descriptor.Name, allowedToolNames: _allowedToolNames)
                        ? descriptor
                        : null;
                }

                return null;
            }

            /// <summary>
            /// The current binding of <paramref name="toolName"/> among the role's own tools and the host skills of
            /// this catalog, within the session allowlist; null when the role no longer has it.
            /// </summary>
            private SkillToolDescriptor ResolveGrantedTool(string toolName)
            {
                ILlmTool granted = ScopedSkillAuthoring.ResolveAuthorableTool(roleTools: _directToolsProvider?.Invoke(),
                    skills: _skills, name: toolName);
                if (granted == null) return null;
                foreach (SkillToolDescriptor descriptor in
                         SkillSetToolResolver.BuildToolDescriptors(tools: new[] { granted }))
                    if (descriptor != null && string.Equals(a: descriptor.Name, b: toolName,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                        return IsAllowed(toolName: descriptor.Name, allowedToolNames: _allowedToolNames)
                            ? descriptor
                            : null;
                return null;
            }

            public AIFunction CreateAIFunction()
            {
                return _function ??= AIFunctionFactory.Create(
                    method: (Func<string, string, CancellationToken, Task<string>>)ExecuteAsync,
                    options: new AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }

            private async Task<string> ExecuteAsync(
                [Description(description: "Skill tool name returned by read_skill.")]
                string tool_name,
                [Description(description: "JSON object string with the skill tool parameters.")]
                string arguments_json,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Dictionary<string, object> arguments = new()
                {
                    [key: "tool_name"] = tool_name,
                    [key: "arguments_json"] = arguments_json
                };
                if (!TryResolveInvocation(arguments: arguments, invocation: out ResolvedLlmToolInvocation invocation,
                        error: out string error))
                    return SkillSetToolResolver.SerializeFailure(message: error, available: ResolveToolMap().Keys);
                try
                {
                    return (await invocation.InvokeAsync(cancellationToken: cancellationToken))?.ToString();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return SkillSetToolResolver.SerializeFailure(
                        message: $"Tool execution failed: {Unwrap(ex: ex).Message}");
                }
            }
        }

        private static Dictionary<string, SkillToolDescriptor> BuildToolMap(
            IReadOnlyList<SkillSet> skills,
            IReadOnlyCollection<string> allowedToolNames,
            RoleBinding roleBinding = null)
        {
            Dictionary<string, SkillToolDescriptor> toolsByName = new(comparer: StringComparer.OrdinalIgnoreCase);
            IEnumerable<SkillToolDescriptor> descriptors = roleBinding == null
                ? SkillSetToolResolver.BuildDescriptors(skills: skills)
                : roleBinding.GetCatalogDescriptors(skills: skills);
            foreach (SkillToolDescriptor descriptor in descriptors)
            {
                if (descriptor == null || string.IsNullOrWhiteSpace(value: descriptor.Name)) continue;

                if (!IsAllowed(toolName: descriptor.Name, allowedToolNames: allowedToolNames)) continue;

                // WHY: shared instances may belong to several skills, but different bindings must never shadow schemas.
                if (toolsByName.TryGetValue(key: descriptor.Name, value: out SkillToolDescriptor existing))
                {
                    if (!ReferenceEquals(objA: SkillSetToolResolver.BindingIdentity(tool: existing.SourceTool),
                            objB: SkillSetToolResolver.BindingIdentity(tool: descriptor.SourceTool)))
                        throw new InvalidOperationException(
                            message: $"Skill tool name '{descriptor.Name}' has conflicting bindings.");
                    continue;
                }

                toolsByName[key: descriptor.Name] = descriptor;
            }

            return toolsByName;
        }

        private static bool IsAllowed(string toolName, IReadOnlyCollection<string> allowedToolNames)
        {
            if (allowedToolNames == null) return true;

            foreach (string allowed in allowedToolNames)
                if (string.Equals(a: allowed?.Trim(), b: toolName, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private static Exception Unwrap(Exception ex)
        {
            return ex.InnerException ?? ex;
        }
    }
}
