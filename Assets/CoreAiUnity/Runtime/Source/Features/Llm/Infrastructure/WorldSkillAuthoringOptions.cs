using System;
using CoreAI.Ai;
using UnityEngine;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Host composition settings; authoring remains opt-in outside scenes that enable it.</summary>
    [Serializable]
    public sealed class WorldSkillAuthoringOptions
    {
        public bool Enabled;
        public string[] Roles = { BuiltInAgentRoleIds.Agent };
        public bool RequireKnownTools = true;

        [Min(min: 1)]
        public int MaxSkills = 64;

        [Min(min: 1)]
        public int MaxInstructionCharacters = 32768;

        [Min(min: 1)]
        public int MaxRecordCharacters = 65536;

        [Min(min: 1)]
        public int MaxDescriptionCharacters = 1024;

        public SkillAuthoringLimits BuildLimits()
        {
            // WHY the fallback: options serialized before the description limit existed may carry 0 for it.
            return new SkillAuthoringLimits(maxSkills: MaxSkills, maxInstructionCharacters: MaxInstructionCharacters,
                maxRecordCharacters: MaxRecordCharacters,
                maxDescriptionCharacters: MaxDescriptionCharacters < 1 ? 1024 : MaxDescriptionCharacters);
        }
    }
}
