using System;
using System.Text;

namespace CoreAI.Ai
{
    internal readonly struct AgentMemoryPromptParts
    {
        public AgentMemoryPromptParts(string prefixBlock, string tailBlock)
        {
            PrefixBlock = prefixBlock ?? "";
            TailBlock = tailBlock ?? "";
        }

        public string PrefixBlock { get; }

        public string TailBlock { get; }

        public bool HasTailUpdates => !string.IsNullOrWhiteSpace(value: TailBlock);
    }

    internal static class AgentMemoryPromptPlacement
    {
        private const string MemoryHeading = "## Memory";
        private const string MemoryUpdatesHeading = "## Memory (updates)";

        public static AgentMemoryPromptParts Build(AgentMemoryState state)
        {
            string current = Normalize(value: state?.Memory);
            if (string.IsNullOrEmpty(value: current)) return default;

            string snapshot = Normalize(value: state?.SystemPromptMemorySnapshot);
            if (string.IsNullOrEmpty(value: snapshot))
                return new AgentMemoryPromptParts(prefixBlock: FormatMemoryBlock(memory: current), tailBlock: "");

            string tail = string.Equals(a: snapshot, b: current, comparisonType: StringComparison.Ordinal)
                ? ""
                : FormatMemoryUpdatesBlock(snapshot: snapshot, current: current);
            return new AgentMemoryPromptParts(prefixBlock: FormatMemoryBlock(memory: snapshot), tailBlock: tail);
        }

        public static bool NeedsInitialSnapshot(AgentMemoryState state)
        {
            return !string.IsNullOrWhiteSpace(value: state?.Memory) &&
                   string.IsNullOrWhiteSpace(value: state.SystemPromptMemorySnapshot);
        }

        public static bool HasPendingUpdates(AgentMemoryState state)
        {
            string current = Normalize(value: state?.Memory);
            if (string.IsNullOrEmpty(value: current)) return false;

            string snapshot = Normalize(value: state?.SystemPromptMemorySnapshot);
            return !string.IsNullOrEmpty(value: snapshot) &&
                   !string.Equals(a: snapshot, b: current, comparisonType: StringComparison.Ordinal);
        }

        public static bool ConsolidateSnapshot(AgentMemoryState state)
        {
            string current = Normalize(value: state?.Memory);
            if (state == null || string.IsNullOrEmpty(value: current)) return false;

            int latestVersion = GetLatestVersion(state: state);
            if (string.Equals(a: state.SystemPromptMemorySnapshot ?? "", b: current,
                    comparisonType: StringComparison.Ordinal) &&
                state.SystemPromptMemoryVersion == latestVersion)
                return false;

            state.SystemPromptMemorySnapshot = current;
            state.SystemPromptMemoryVersion = latestVersion;
            return true;
        }

        private static string FormatMemoryBlock(string memory)
        {
            return MemoryHeading + "\n" + memory.Trim();
        }

        private static string FormatMemoryUpdatesBlock(string snapshot, string current)
        {
            string update = TryBuildAppendDelta(snapshot: snapshot, current: current);
            if (!string.IsNullOrWhiteSpace(value: update))
                return MemoryUpdatesHeading + "\nNew memory since the ## Memory block above:\n" + update.Trim();

            return MemoryUpdatesHeading +
                   "\nCurrent canonical memory. It replaces the ## Memory block above where they conflict:\n" +
                   current.Trim();
        }

        private static string TryBuildAppendDelta(string snapshot, string current)
        {
            if (string.IsNullOrEmpty(value: snapshot) ||
                string.IsNullOrEmpty(value: current) ||
                !current.StartsWith(value: snapshot, comparisonType: StringComparison.Ordinal))
                return "";

            string delta = current.Substring(startIndex: snapshot.Length).Trim();
            return delta;
        }

        private static int GetLatestVersion(AgentMemoryState state)
        {
            int latest = 0;
            AgentMemoryVersionSnapshot[] versions = state?.Versions;
            if (versions == null) return latest;

            for (int i = 0; i < versions.Length; i++)
                if (versions[i] != null && versions[i].Version > latest)
                    latest = versions[i].Version;

            return latest;
        }

        private static string Normalize(string value)
        {
            return string.IsNullOrWhiteSpace(value: value) ? "" : value.Trim();
        }
    }
}
