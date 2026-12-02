using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Lua;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Shares one file store per world across roles. Uses the same persistent root and WebGL persistence
    /// contract as agent memory and mods. World ids are hashed verbatim, independent of path rules and casing.
    /// </summary>
    public sealed class WorldSkillStoreProvider : IDisposable
    {
        private readonly string _root;
        private readonly ILlmAsyncMarshaler _host;
        private readonly IGameLogger _logger;
        private readonly Dictionary<string, SkillAuthoringScope> _scopes = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<AgentMemoryPolicy, List<IDisposable>> _registrations = new();
        private bool _disposed;

        public WorldSkillStoreProvider(string rootDirectory = null, ILlmAsyncMarshaler host = null,
            IGameLogger logger = null)
        {
            _root = Path.GetFullPath(path: rootDirectory ??
                                           CoreAiStorageRoot.Combine(CoreAiPersistentPaths.Skills, "worlds"));
            _host = host ?? UnityMainThreadLlmAsyncMarshaler.Instance;
            _logger = logger ?? new NullGameLogger();
        }

        /// <summary>Resolved directory containing this world's skills folder and versions.json.</summary>
        public string GetWorldDirectory(string worldId)
        {
            if (string.IsNullOrWhiteSpace(value: worldId))
                throw new ArgumentException(message: "A stable world id is required for skill authoring.",
                    paramName: nameof(worldId));
            using SHA256 hash = SHA256.Create();
            byte[] digest = hash.ComputeHash(buffer: Encoding.UTF8.GetBytes(s: worldId));
            StringBuilder key = new(capacity: digest.Length * 2);
            foreach (byte value in digest) key.Append(value: value.ToString(format: "x2"));
            return Path.Combine(path1: _root, path2: key.ToString());
        }

        public SkillAuthoringScope GetScope(string worldId)
        {
            lock (_scopes)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(WorldSkillStoreProvider));
                if (_scopes.TryGetValue(key: worldId ?? "", value: out SkillAuthoringScope scope)) return scope;
                string directory = GetWorldDirectory(worldId: worldId);
                scope = new SkillAuthoringScope(
                    store: new FileSkillStore(rootDirectory: Path.Combine(path1: directory, path2: "skills"),
                        host: _host),
                    versions: new FileLuaScriptVersionStore(logger: _logger,
                        jsonFilePath: Path.Combine(path1: directory, path2: "versions.json"), host: _host));
                _scopes.Add(key: worldId, value: scope);
                return scope;
            }
        }

        /// <summary>
        /// Apply after tool/skill installers; the id provider must return the currently published world.
        /// Reapply changed options at runtime for the next turn. The configured roles always read the current
        /// world's stored skills, also when authoring starts disabled; enablement gates only <c>manage_skills</c>
        /// and its prompt line, so a disabled role with nothing stored costs exactly what it did before.
        /// An empty id leaves built-in skills available for reading until a named world is published.
        /// </summary>
        public void Apply(AgentMemoryPolicy policy, WorldSkillAuthoringOptions options, Func<string> currentWorldId)
        {
            if (policy == null) throw new ArgumentNullException(paramName: nameof(policy));
            if (_disposed) throw new ObjectDisposedException(objectName: nameof(WorldSkillStoreProvider));
            if (_registrations.TryGetValue(key: policy, value: out List<IDisposable> previous))
            {
                foreach (IDisposable registration in previous) registration.Dispose();
                _registrations.Remove(key: policy);
            }

            options ??= new WorldSkillAuthoringOptions();
            if (currentWorldId == null)
            {
                if (!options.Enabled) return;
                throw new ArgumentNullException(paramName: nameof(currentWorldId));
            }

            SkillAuthoringLimits limits = options.BuildLimits();
            HashSet<string> roles = new(comparer: StringComparer.Ordinal);
            List<IDisposable> registrations = new();
            _registrations.Add(key: policy, value: registrations);

            SkillAuthoringScope CurrentScope()
            {
                // WHY null after disposal: the installed readers outlive this provider in the policy; they fall back
                // to host skills instead of throwing from every read.
                if (_disposed) return null;
                string worldId = currentWorldId();
                return string.IsNullOrWhiteSpace(value: worldId) ? null : GetScope(worldId: worldId);
            }

            foreach (string role in options.Roles ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(value: role) || !roles.Add(item: role.Trim())) continue;
                if (options.Enabled)
                    registrations.Add(item: ScopedSkillAuthoring.Enable(policy: policy, roleId: role.Trim(),
                        currentScope: CurrentScope, requireKnownTools: options.RequireKnownTools, limits: limits,
                        marshaler: _host));
                else
                    ScopedSkillAuthoring.InstallReader(policy: policy, roleId: role.Trim(),
                        currentScope: CurrentScope, limits: limits, marshaler: _host);
            }
        }

        /// <summary>
        /// Every skill stored for <paramref name="worldId"/>, sorted by name, with its revision history: the read side
        /// of a project archive's skills part. Nothing is changed.
        /// </summary>
        public Task<IReadOnlyList<SkillArchiveEntry>> ExportWorldSkillsAsync(string worldId,
            CancellationToken cancellationToken = default)
        {
            return SkillAuthoringArchive.ExportAsync(scope: GetScope(worldId: worldId), marshaler: _host,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Imports archived skills into <paramref name="worldId"/> outside an agent turn, under
        /// <paramref name="options"/>' limits. The host skills of <paramref name="options"/>' roles in
        /// <paramref name="policy"/> keep their names (and lookalikes of them are refused); imported skills are
        /// agent-written and grant no tool. Roles reading the world see them from their next read.
        /// </summary>
        public Task<IReadOnlyList<SkillImportReport>> ImportWorldSkillsAsync(string worldId,
            IEnumerable<SkillRecord> records, AgentMemoryPolicy policy, WorldSkillAuthoringOptions options = null,
            bool replaceExisting = false, CancellationToken cancellationToken = default)
        {
            options ??= new WorldSkillAuthoringOptions();
            List<SkillSet> hostSkills = new();
            if (policy != null)
                foreach (string role in options.Roles ?? Array.Empty<string>())
                    if (!string.IsNullOrWhiteSpace(value: role))
                        hostSkills.AddRange(collection: policy.GetHostSkillsForRole(roleId: role.Trim()));
            return SkillAuthoringArchive.ImportAsync(scope: GetScope(worldId: worldId), records: records,
                hostSkills: hostSkills, limits: options.BuildLimits(), replaceExisting: replaceExisting,
                marshaler: _host, cancellationToken: cancellationToken);
        }

        public void Dispose()
        {
            lock (_scopes)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (List<IDisposable> registrations in _registrations.Values)
                foreach (IDisposable registration in registrations)
                    registration.Dispose();
                _registrations.Clear();
                foreach (SkillAuthoringScope scope in _scopes.Values) (scope.Store as IDisposable)?.Dispose();
                _scopes.Clear();
            }
        }
    }
}
