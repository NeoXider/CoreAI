using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>One agent-written skill as an archive carries it: the stored record and its revision history.</summary>
    public sealed class SkillArchiveEntry
    {
        public SkillArchiveEntry(SkillRecord record, IReadOnlyList<LuaScriptRevision> revisions)
        {
            Record = record ?? throw new ArgumentNullException(paramName: nameof(record));
            Revisions = revisions ?? Array.Empty<LuaScriptRevision>();
        }

        /// <summary>A copy of the stored record (id, description, documents, tool names, version).</summary>
        public SkillRecord Record { get; }

        /// <summary>Recorded revisions, oldest first; empty when the scope keeps no history.</summary>
        public IReadOnlyList<LuaScriptRevision> Revisions { get; }
    }

    /// <summary>What happened to one record of an import.</summary>
    public enum SkillImportOutcome
    {
        /// <summary>The skill was new and is now stored.</summary>
        Added = 0,

        /// <summary>A stored skill of that name was replaced; its version moved on by one.</summary>
        Replaced = 1,

        /// <summary>A skill of that name exists and replacing was not asked for; nothing changed.</summary>
        Skipped = 2,

        /// <summary>The record breaks a rule (name, size, count, host skill or lookalike); nothing changed.</summary>
        Refused = 3
    }

    /// <summary>The result of importing one archived record.</summary>
    public sealed class SkillImportReport
    {
        public SkillImportReport(string id, SkillImportOutcome outcome, string message, int version = 0)
        {
            Id = id ?? "";
            Outcome = outcome;
            Message = message ?? "";
            Version = version;
        }

        public string Id { get; }
        public SkillImportOutcome Outcome { get; }
        public string Message { get; }

        /// <summary>The stored version after an add or replace; 0 otherwise.</summary>
        public int Version { get; }

        public bool Imported => Outcome == SkillImportOutcome.Added || Outcome == SkillImportOutcome.Replaced;
    }

    /// <summary>
    /// Reads and writes a scope's agent-written skills outside an agent turn, for project archives and backups.
    /// An import is held to the rules a <c>manage_skills create</c> is held to (name rule, count, instruction, record
    /// and description limits, host skills read-only, no names that pass for a host skill) and stores the skills as
    /// agent-written: they carry no host trust and grant no tool, whatever the archive says. Imported records reach
    /// the scope's live catalogs from their next read, also in the current turn.
    /// </summary>
    public static class SkillAuthoringArchive
    {
        /// <summary>Every skill stored in <paramref name="scope"/>, sorted by name, with its revision history.</summary>
        public static Task<IReadOnlyList<SkillArchiveEntry>> ExportAsync(SkillAuthoringScope scope,
            ILlmAsyncMarshaler marshaler = null, CancellationToken cancellationToken = default)
        {
            if (scope == null) throw new ArgumentNullException(paramName: nameof(scope));
            return Coordinator(scope: scope, hostSkills: null, limits: null, marshaler: marshaler)
                .ExportAsync(cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Imports <paramref name="records"/> into <paramref name="scope"/> and reports each one. A name taken by a
        /// skill in <paramref name="hostSkills"/> (the host skills of the roles that read the scope) is refused, as is a
        /// lookalike of one. An existing stored skill is replaced only when <paramref name="replaceExisting"/> is set.
        /// Revision history in an archive is not replayed: each imported skill records one new revision.
        /// </summary>
        public static async Task<IReadOnlyList<SkillImportReport>> ImportAsync(SkillAuthoringScope scope,
            IEnumerable<SkillRecord> records, IEnumerable<SkillSet> hostSkills = null,
            SkillAuthoringLimits limits = null, bool replaceExisting = false, ILlmAsyncMarshaler marshaler = null,
            CancellationToken cancellationToken = default)
        {
            if (scope == null) throw new ArgumentNullException(paramName: nameof(scope));
            List<SkillImportReport> reports = new();
            if (records == null) return reports.AsReadOnly();
            SkillAuthoringCoordinator coordinator =
                Coordinator(scope: scope, hostSkills: hostSkills, limits: limits, marshaler: marshaler);
            await coordinator.RehydrateFromStoreAsync(cancellationToken: cancellationToken);
            foreach (SkillRecord record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                reports.Add(item: await coordinator.ImportAsync(record: record, replaceExisting: replaceExisting,
                    cancellationToken: cancellationToken));
            }

            return reports.AsReadOnly();
        }

        /// <summary>Lists stored documents without reading their revision history.</summary>
        public static async Task<IReadOnlyList<SkillRecord>> ListAsync(SkillAuthoringScope scope,
            CancellationToken cancellationToken = default)
        {
            if (scope == null) throw new ArgumentNullException(paramName: nameof(scope));
            if (ScopedSkillAuthoring.EffectiveStore(scope: scope) is not IAsyncSkillStore store)
                throw new InvalidOperationException(message: "An async skill store is required to list world skills.");
            List<SkillRecord> records = new();
            foreach (SkillRecord record in await store.ListAsync(cancellationToken: cancellationToken))
                if (record != null && !string.IsNullOrWhiteSpace(value: record.Id)) records.Add(item: record);
            records.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(x: left.Id, y: right.Id));
            return records.AsReadOnly();
        }

        /// <summary>Edits one document in a stored skill through the ordinary authoring validation and version store.</summary>
        public static Task<SkillAuthoringResult> WriteDocumentAsync(SkillAuthoringScope scope, string id,
            string section, string content, IEnumerable<SkillSet> hostSkills = null, SkillAuthoringLimits limits = null,
            CancellationToken cancellationToken = default)
        {
            if (scope == null) throw new ArgumentNullException(paramName: nameof(scope));
            return Coordinator(scope: scope, hostSkills: hostSkills, limits: limits, marshaler: null)
                .WriteDocumentAsync(id: id, section: section, content: content, cancellationToken: cancellationToken);
        }

        private static SkillAuthoringCoordinator Coordinator(SkillAuthoringScope scope, IEnumerable<SkillSet> hostSkills,
            SkillAuthoringLimits limits, ILlmAsyncMarshaler marshaler)
        {
            MutableSkillCatalog catalog = new();
            if (hostSkills != null)
                foreach (SkillSet skill in hostSkills)
                    if (skill != null && !SkillAuthoringCoordinator.IsAgentAuthored(skill: skill) &&
                        catalog.Get(name: skill.Name) == null)
                        catalog.AddOrReplace(skill: skill);
            // WHY no tool resolver: an archive is applied outside any role, so its tool names stay names. They are
            // resolved against a role's current tools only when that role reads or calls the skill.
            return new SkillAuthoringCoordinator(catalog: catalog, store: ScopedSkillAuthoring.EffectiveStore(scope: scope),
                versionStore: scope.Versions, toolResolver: _ => null, requireKnownTools: false,
                callbackContext: marshaler ?? PassThroughLlmAsyncMarshaler.Instance, limits: limits);
        }
    }
}
