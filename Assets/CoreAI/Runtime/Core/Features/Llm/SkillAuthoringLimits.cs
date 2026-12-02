using System;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>
    /// Immutable resource limits for agent-authored skills, shared by every role in a world. The same limits apply
    /// to create, update and every record read back from a store (rehydration), so a hand-edited or imported
    /// store file cannot publish a skill a create would have refused.
    /// </summary>
    public sealed class SkillAuthoringLimits
    {
        public static SkillAuthoringLimits Default { get; } = new();
        public int MaxSkills { get; }
        public int MaxInstructionCharacters { get; }
        public int MaxRecordCharacters { get; }

        /// <summary>Longest catalog description; <c>manage_skills list</c> returns every description at once.</summary>
        public int MaxDescriptionCharacters { get; }

        /// <summary>Limits count, and per record instruction, serialized JSON and description characters.</summary>
        public SkillAuthoringLimits(int maxSkills = 64, int maxInstructionCharacters = 32768,
            int maxRecordCharacters = 65536, int maxDescriptionCharacters = 1024)
        {
            if (maxSkills < 1) throw new ArgumentOutOfRangeException(paramName: nameof(maxSkills));
            if (maxInstructionCharacters < 1)
                throw new ArgumentOutOfRangeException(paramName: nameof(maxInstructionCharacters));
            if (maxRecordCharacters < 1) throw new ArgumentOutOfRangeException(paramName: nameof(maxRecordCharacters));
            if (maxDescriptionCharacters < 1)
                throw new ArgumentOutOfRangeException(paramName: nameof(maxDescriptionCharacters));
            MaxSkills = maxSkills;
            MaxInstructionCharacters = maxInstructionCharacters;
            MaxRecordCharacters = maxRecordCharacters;
            MaxDescriptionCharacters = maxDescriptionCharacters;
        }

        internal bool Validate(SkillRecord record, out string error, bool allowLegacyCase = false)
        {
            string name = allowLegacyCase ? record.Id?.ToLowerInvariant() : record.Id;
            if (string.IsNullOrEmpty(value: name) || name.Length > 64 || name[index: 0] < 'a' || name[index: 0] > 'z')
            {
                error = "Skill name must match [a-z][a-z0-9_-]{0,63}.";
                return false;
            }

            foreach (char character in name)
            {
                if ((character >= 'a' && character <= 'z') || (character >= '0' && character <= '9') ||
                    character == '_' || character == '-') continue;
                error = "Skill name must match [a-z][a-z0-9_-]{0,63}.";
                return false;
            }

            if ((record.Description?.Length ?? 0) > MaxDescriptionCharacters)
            {
                error = $"Skill description exceeds the {MaxDescriptionCharacters}-character limit; keep it to one line.";
                return false;
            }

            long instructionLength = record.Instructions?.Length ?? 0;
            if (record.Sections != null && record.Sections.Count > 0)
            {
                instructionLength = 0;
                foreach (SkillSection section in record.Sections) instructionLength += section.Content?.Length ?? 0;
            }

            // WHY the joined text of a skill with documents is not measured: it is those documents under their
            // headings, written by the catalog, so it is always longer than their sum. Measuring it made a record
            // pass when it was written and fail when it was loaded. The record limit below still bounds it.
            if (instructionLength > MaxInstructionCharacters)
            {
                error = $"Skill instructions exceed the {MaxInstructionCharacters}-character limit.";
                return false;
            }

            if (JsonConvert.SerializeObject(value: record).Length > MaxRecordCharacters)
            {
                error = $"Skill record exceeds the {MaxRecordCharacters}-character JSON limit.";
                return false;
            }

            error = null;
            return true;
        }
    }
}
