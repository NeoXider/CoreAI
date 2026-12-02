using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace CoreAI.Ai
{
    /// <summary>A cached instruction block and the budget that governs its use.</summary>
    public sealed class CoreAIProjectInstructionContext
    {
        private readonly AgentContextBudgetOptions _budget;
        private readonly Action<string> _warn;

        internal CoreAIProjectInstructionContext(string text, int tokens, AgentContextBudgetOptions budget,
            Action<string> warn)
        {
            Text = text;
            Tokens = tokens;
            _budget = budget;
            _warn = warn;
        }

        public string Text { get; }
        public int Tokens { get; }

        internal string CheckTotal(int totalTokens, int providerWindow = 0, bool isSubAgent = false)
        {
            int ceiling = isSubAgent ? _budget.SubAgentStartCeilingTokens : _budget.StartCeilingTokens;
            if (providerWindow > 0 && (ceiling <= 0 || providerWindow < ceiling)) ceiling = providerWindow;
            if (ceiling <= 0 || totalTokens <= ceiling || Text.Length == 0) return "";

            const string message = "Project instructions put the full request over the agent context budget.";
            _warn?.Invoke(obj: message);
            return message;
        }
    }

    /// <summary>Provides reusable project instruction text for request budgeting.</summary>
    public interface ICoreAIProjectContextProvider : IAiPromptContextProvider
    {
        CoreAIProjectInstructionContext GetProjectContext(AiTaskRequest request);
    }

    /// <summary>Resolves project instructions from the root through the requested instance scope.</summary>
    public sealed class CoreAIProjectInstructions
    {
        private readonly PromptTokenCostMeter _meter = new();
        private readonly ConditionalWeakTable<CoreAIProjectFile, FileTokenCount> _costs = new();
        private readonly ConditionalWeakTable<CoreAIProjectFile, FileTokenCount>.CreateValueCallback _count;
        private readonly ConditionalWeakTable<IReadOnlyList<string>, ScopeContext> _scopes = new();

        private sealed class ScopeContext
        {
            internal Snapshot Cached;
        }

        private sealed class Snapshot
        {
            internal readonly CoreAIProjectFiles Files;
            internal readonly CoreAIProjectInstructionContext Context;
            internal readonly int Cap;
            internal readonly Action<string> Warning;

            internal Snapshot(CoreAIProjectFiles files, CoreAIProjectInstructionContext context, int cap,
                Action<string> warning)
            {
                Files = files;
                Context = context;
                Cap = cap;
                Warning = warning;
            }
        }

        public CoreAIProjectInstructions() => _count = CountFile;

        public AgentContextBudgetOptions Budget { get; } = new();

        public CoreAIProjectInstructionContext Render(CoreAIProjectFiles files, IReadOnlyList<string> scopes,
            Action<string> warn = null)
        {
            scopes ??= Array.Empty<string>();
            ScopeContext scope = _scopes.GetOrCreateValue(key: scopes);
            Snapshot cached = Volatile.Read(location: ref scope.Cached);
            int cap = Budget.ProjectInstructionsHardCapTokens;
            if (cached != null && ReferenceEquals(objA: cached.Files, objB: files) && cached.Cap == cap &&
                ReferenceEquals(objA: cached.Warning, objB: warn)) return cached.Context;

            StringBuilder context = new();
            int tokens = 0;
            bool excluded = false;
            Append(path: "AGENTS.md");
            for (int i = 0; i < scopes.Count; i++) Append(path: scopes[i]);

            if (excluded)
            {
                const string message = "The project instruction hard cap excluded one or more whole AGENTS.md files.";
                warn?.Invoke(obj: message);
                context.AppendLine(value: message);
                tokens += _meter.CountText(text: message);
            }

            if (context.Length != 0)
            {
                const string end = "## End of project instructions";
                context.AppendLine(value: end);
                tokens += _meter.CountText(text: end);
            }

            if (files != null && files.AgentFileLanguage != CoreAIProjectFiles.DefaultAgentFileLanguage)
            {
                string language = "Project agent-facing file language: " + files.AgentFileLanguage +
                    ". Use the author's requested language for player-facing text.";
                context.AppendLine().AppendLine(value: language);
                tokens += _meter.CountText(text: language);
            }

            CoreAIProjectInstructionContext result = new(text: context.ToString().TrimEnd(), tokens: tokens,
                budget: Budget, warn: warn);
            Volatile.Write(location: ref scope.Cached, value: new Snapshot(files: files, context: result,
                cap: cap, warning: warn));
            return result;

            void Append(string path)
            {
                CoreAIProjectFile file = files?.Find(path: path);
                if (file == null) return;
                FileTokenCount count = _costs.GetValue(key: file, createValueCallback: _count);
                if (cap > 0 && (excluded || count.Tokens > cap - tokens))
                {
                    excluded = true;
                    return;
                }

                tokens += count.Tokens;
                context.Append(value: count.Heading).Append(value: file.Content).Append(value: "\n\n");
            }
        }

        public string Build(CoreAIProjectFiles files, string instancePath, Action<string> warn = null)
        {
            List<string> scopes = null;
            if (CoreAIProjectFiles.IsPath(path: instancePath))
            {
                scopes = new List<string>();
                int end = 0;
                while (end < instancePath.Length)
                {
                    end = instancePath.IndexOf(value: '/', startIndex: end);
                    if (end < 0) end = instancePath.Length;
                    scopes.Add(item: instancePath.Substring(startIndex: 0, length: end) + "/AGENTS.md");
                    end++;
                }
            }

            CoreAIProjectInstructionContext rendered = Render(files: files, scopes: scopes, warn: warn);
            string warning = rendered.CheckTotal(totalTokens: rendered.Tokens);
            return warning.Length == 0 ? rendered.Text : rendered.Text + "\n" + warning;
        }

        private FileTokenCount CountFile(CoreAIProjectFile file)
        {
            string heading = "## Project instructions (" + file.Path + ")\n";
            return new FileTokenCount(heading: heading,
                tokens: _meter.CountText(text: heading) + _meter.CountText(text: file.Content));
        }

        private sealed class FileTokenCount
        {
            internal FileTokenCount(string heading, int tokens)
            {
                Heading = heading;
                Tokens = tokens;
            }

            internal string Heading { get; }
            internal int Tokens { get; }
        }
    }
}
