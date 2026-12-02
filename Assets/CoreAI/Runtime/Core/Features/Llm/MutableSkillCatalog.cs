using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace CoreAI.Ai
{
    /// <summary>A live skill source whose revision changes when its contents or scope change.</summary>
    public interface ILiveSkillCatalog : IReadOnlyList<SkillSet>
    {
        /// <summary>Revision used by skill tools to invalidate their cached bindings.</summary>
        long Version { get; }
    }

    /// <summary>
    /// Live, thread-safe view of a role's skills that the <c>read_skill</c> / <c>call_skill_tool</c>
    /// meta-tools read from on every call. Unlike a plain <c>IReadOnlyList&lt;SkillSet&gt;</c> snapshot
    /// captured at registration, this catalog is mutated in place by the <see cref="SkillAuthoringCoordinator"/>
    /// when the model authors a skill through <c>manage_skills</c>, so a freshly created or updated skill
    /// becomes visible to the very same agent's <c>read_skill</c> catalog without re-registering tools.
    /// <para>
    /// It implements <see cref="IReadOnlyList{T}"/> over a defensive snapshot so existing proxy code that
    /// enumerates the list (e.g. <see cref="SkillSetToolResolver"/>) keeps working unchanged while always
    /// observing the latest set.
    /// </para>
    /// </summary>
    public sealed class MutableSkillCatalog : ILiveSkillCatalog
    {
        private readonly object _lock = new();
        private readonly List<SkillSet> _skills = new();
        private readonly Dictionary<string, int> _indexByName = new(comparer: StringComparer.OrdinalIgnoreCase);
        private long _version;

        /// <summary>Creates an empty catalog.</summary>
        public MutableSkillCatalog()
        {
        }

        /// <summary>
        /// Monotonic change counter: advances on every successful <see cref="AddOrReplace"/> and
        /// <see cref="Remove"/>. Readers that derive something expensive from the catalog (the
        /// <c>call_skill_tool</c> tool map, the <c>read_skill</c> index) cache it under the version they
        /// built it from and rebuild only when this moves.
        /// <para>
        /// WHY: the live proxies used to rebuild on EVERY call - every <c>call_skill_tool</c> invocation
        /// and every per-request allowlist check re-created the MEAI function of every skill tool by
        /// reflection and re-serialized every JSON schema, for a catalog that changes only when the model
        /// authors a skill. The counter makes "has it changed" a single read.
        /// </para>
        /// </summary>
        public long Version => Volatile.Read(location: ref _version);

        /// <summary>Creates a catalog seeded with the supplied skills (host-registered ones).</summary>
        public MutableSkillCatalog(IEnumerable<SkillSet> initial)
        {
            if (initial == null) return;

            foreach (SkillSet skill in initial) AddOrReplace(skill: skill);
        }

        /// <summary>Adds a new skill or replaces an existing one with the same (case-insensitive) name.</summary>
        public void AddOrReplace(SkillSet skill)
        {
            if (skill == null || string.IsNullOrWhiteSpace(value: skill.Name)) return;

            lock (_lock)
            {
                List<SkillSet> candidate = new(collection: _skills);
                if (_indexByName.TryGetValue(key: skill.Name, value: out int replaceIndex))
                    candidate[index: replaceIndex] = skill;
                else
                    candidate.Add(item: skill);
                SkillSetToolResolver.ValidateCatalog(skills: candidate);
                if (_indexByName.TryGetValue(key: skill.Name, value: out int existing))
                {
                    _skills[index: existing] = skill;
                    Interlocked.Increment(location: ref _version);
                    return;
                }

                _indexByName[key: skill.Name] = _skills.Count;
                _skills.Add(item: skill);
                Interlocked.Increment(location: ref _version);
            }
        }

        /// <summary>Removes a skill by name. Returns true when a skill was removed.</summary>
        public bool Remove(string name)
        {
            if (string.IsNullOrWhiteSpace(value: name)) return false;

            lock (_lock)
            {
                if (!_indexByName.TryGetValue(key: name, value: out int index)) return false;

                _skills.RemoveAt(index: index);
                RebuildIndex();
                Interlocked.Increment(location: ref _version);
                return true;
            }
        }

        /// <summary>Returns the skill registered under <paramref name="name"/> or null.</summary>
        public SkillSet Get(string name)
        {
            if (string.IsNullOrWhiteSpace(value: name)) return null;

            lock (_lock)
            {
                return _indexByName.TryGetValue(key: name, value: out int index) ? _skills[index: index] : null;
            }
        }

        private void RebuildIndex()
        {
            _indexByName.Clear();
            for (int i = 0; i < _skills.Count; i++)
            {
                SkillSet s = _skills[index: i];
                if (s != null && !string.IsNullOrWhiteSpace(value: s.Name)) _indexByName[key: s.Name] = i;
            }
        }

        private List<SkillSet> Snapshot()
        {
            lock (_lock)
            {
                return new List<SkillSet>(collection: _skills);
            }
        }

        /// <inheritdoc />
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _skills.Count;
                }
            }
        }

        /// <inheritdoc />
        public SkillSet this[int index]
        {
            get
            {
                lock (_lock)
                {
                    return _skills[index: index];
                }
            }
        }

        /// <inheritdoc />
        public IEnumerator<SkillSet> GetEnumerator()
        {
            return Snapshot().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }
}
