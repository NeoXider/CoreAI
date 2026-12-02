using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;

namespace CoreAI.Crafting
{
    /// <summary>
    /// LLM tool wrapper for crafting compatibility checks.
    /// </summary>
    public sealed class CompatibilityLlmTool : LlmToolBase, IAIFunctionLlmTool
    {
        private readonly CompatibilityChecker _checker;
        private readonly ICoreAISettings _settings;

        public CompatibilityLlmTool(CompatibilityChecker checker, ICoreAISettings settings = null)
        {
            _checker = checker ?? throw new ArgumentNullException(paramName: nameof(checker));
            _settings = settings;
        }

        public override string Name => "check_compatibility";

        public override string Description =>
            "Check compatibility of ingredients/materials before crafting. " +
            "Provide ingredient names as a JSON array of strings. " +
            "Returns compatibility score (0-2), warnings, and bonuses. " +
            "Score 0 = incompatible, 1 = neutral, >1 = synergy bonus.";

        public override string ParametersSchema => JsonParams(
            ("ingredients", "array", true,
                "JSON array of ingredient names to check compatibility (e.g. ['IronOre', 'FireStone'])")
        );

        /// <summary>
        /// Creates the MEAI function exposed to the model for compatibility checks.
        /// </summary>
        public AIFunction CreateAIFunction()
        {
            Func<string[], CancellationToken, Task<string>> func = ExecuteAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = Name,
                Description = Description
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }

        public Task<string> ExecuteAsync(
            [Description(
                description: "JSON array of ingredient names to check compatibility (e.g. ['IronOre', 'FireStone'])")]
            string[] ingredients,
            CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(ingredients: (object)ingredients, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Parses model-supplied ingredients, runs the checker, and returns a JSON result.
        /// </summary>
        public Task<string> ExecuteAsync(object ingredients, CancellationToken cancellationToken = default)
        {
            string[] ingredientNames = null;

            if (ingredients != null)
            {
                if (ingredients is string[] arr)
                    ingredientNames = arr;
                else if (ingredients is Newtonsoft.Json.Linq.JArray jArr)
                    ingredientNames = jArr.ToObject<string[]>();
                else if (ingredients is string str)
                    ingredientNames = str.Split(separator: new[] { ',' },
                        options: StringSplitOptions.RemoveEmptyEntries);
            }

            if (_settings?.LogToolCalls ?? CoreAISettings.LogToolCalls)
                Log.Instance.Info(
                    message:
                    $"[Tool Call] check_compatibility: ingredients=[{string.Join(separator: ", ", value: ingredientNames ?? Array.Empty<string>())}]",
                    tag: LogTag.Llm);

            if (ingredientNames == null || ingredientNames.Length == 0)
                return Task.FromResult(result: JsonConvert.SerializeObject(value: new CompatibilityToolResult
                {
                    Success = false,
                    Error = "Ingredients parameter is required. Provide an array of names."
                }));

            try
            {
                List<string> trimmed = new();
                foreach (string item in ingredientNames)
                {
                    string t = item?.Trim();
                    if (!string.IsNullOrEmpty(value: t)) trimmed.Add(item: t);
                }

                if (trimmed.Count < 2)
                    return Task.FromResult(result: JsonConvert.SerializeObject(value: new CompatibilityToolResult
                    {
                        Success = false,
                        Error = "At least 2 ingredients are required for compatibility check."
                    }));

                CompatibilityResult result = _checker.Check(ingredients: trimmed);

                if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                    Log.Instance.Info(
                        message:
                        $"[Tool Call] check_compatibility: {(result.IsCompatible ? "COMPATIBLE" : "INCOMPATIBLE")} score={result.CompatibilityScore:F2}",
                        tag: LogTag.Llm);

                return Task.FromResult(result: JsonConvert.SerializeObject(value: new CompatibilityToolResult
                {
                    Success = true,
                    IsCompatible = result.IsCompatible,
                    Score = result.CompatibilityScore,
                    Reason = result.Reason,
                    Warnings = result.Warnings,
                    Bonuses = result.Bonuses
                }));
            }
            catch (Exception ex)
            {
                if (_settings?.LogToolCallResults ?? CoreAISettings.LogToolCallResults)
                    Log.Instance.Error(message: $"[Tool Call] check_compatibility: FAILED - {ex.Message}",
                        tag: LogTag.Llm);

                return Task.FromResult(result: JsonConvert.SerializeObject(value: new CompatibilityToolResult
                {
                    Success = false,
                    Error = $"Compatibility check failed: {ex.Message}"
                }));
            }
        }
    }
}
