using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreAI.Crafting
{
    /// <summary>
    /// Evaluates crafting compatibility rules for requested element combinations.
    /// </summary>
    public sealed class CompatibilityChecker
    {
        private readonly Dictionary<string, string> _elementGroups = new(comparer: StringComparer.OrdinalIgnoreCase);
        private readonly List<CompatibilityRule> _rules = new();
        private readonly List<ICompatibilityValidator> _validators = new();
        private readonly float _defaultScore;

        /// <summary>
        /// Creates a checker with the score used when no explicit rule matches.
        /// </summary>
        /// <param name="defaultScore">Compatibility score for otherwise neutral combinations.</param>
        public CompatibilityChecker(float defaultScore = 1.0f)
        {
            _defaultScore = defaultScore;
        }

        /// <summary>
        /// Registers an element-to-group mapping so group rules can match concrete ingredients.
        /// </summary>
        public void RegisterElement(string element, string group)
        {
            if (string.IsNullOrEmpty(value: element)) throw new ArgumentNullException(paramName: nameof(element));

            if (string.IsNullOrEmpty(value: group)) throw new ArgumentNullException(paramName: nameof(group));

            _elementGroups[key: element] = group;
        }

        /// <summary>
        /// Adds an explicit compatibility rule.
        /// </summary>
        public void AddRule(CompatibilityRule rule)
        {
            if (rule == null) throw new ArgumentNullException(paramName: nameof(rule));

            if (rule.Elements.Count < 2)
                throw new ArgumentException(message: "Rule must have at least 2 elements", paramName: nameof(rule));

            _rules.Add(item: rule);
        }

        /// <summary>
        /// Adds a pairwise compatibility rule.
        /// </summary>
        public void AddRule(string elementA, string elementB, float score, string reason = null)
        {
            _rules.Add(item: CompatibilityRule.Pair(a: elementA, b: elementB, score: score, reason: reason));
        }

        /// <summary>
        /// Adds a compatibility rule that matches all supplied elements or groups.
        /// </summary>
        public void AddGroupRule(float score, string reason, params string[] elements)
        {
            AddRule(rule: CompatibilityRule.Group(score: score, reason: reason, elements: elements));
        }

        /// <summary>
        /// Adds a custom validator that can modify or reject a compatibility result.
        /// </summary>
        public void AddValidator(ICompatibilityValidator validator)
        {
            _validators.Add(item: validator ?? throw new ArgumentNullException(paramName: nameof(validator)));
        }

        /// <summary>
        /// Evaluates the supplied ingredients against explicit rules, groups, and validators.
        /// Each rule element consumes a distinct ingredient, independently of either element order.
        /// </summary>
        public CompatibilityResult Check(IReadOnlyList<string> ingredients)
        {
            if (ingredients == null || ingredients.Count == 0)
                return new CompatibilityResult
                {
                    IsCompatible = false,
                    CompatibilityScore = 0f,
                    Reason = "No ingredients provided"
                };

            if (ingredients.Count == 1)
                return new CompatibilityResult
                {
                    IsCompatible = true,
                    CompatibilityScore = 1.0f,
                    Reason = "Single ingredient is always compatible"
                };

            List<string> warnings = new();
            List<string> bonuses = new();
            bool hasBlocking = false;
            string blockingReason = null;

            List<string> resolved = new();
            foreach (string ing in ingredients) resolved.Add(item: GetGroup(element: ing) ?? ing);

            List<CompatibilityRule> sortedRules = _rules.OrderByDescending(r => r.Size).ToList();
            List<CompatibilityRule> matchedRules = new();

            foreach (CompatibilityRule rule in sortedRules)
                if (IsSubsetMatch(ruleElements: rule.Elements, ingredients: ingredients, resolvedGroups: resolved))
                    matchedRules.Add(item: rule);

            float combinedScore;

            if (matchedRules.Count > 0)
            {
                float weightedSum = 0f;
                float totalWeight = 0f;

                foreach (CompatibilityRule rule in matchedRules)
                {
                    float weight = rule.Size; // Weight is the number of rule elements.
                    weightedSum += rule.Score * weight;
                    totalWeight += weight;

                    if (rule.IsBlocking)
                    {
                        hasBlocking = true;
                        string elements = string.Join(separator: ", ", values: rule.Elements);
                        blockingReason = rule.Reason ?? $"Combination [{elements}] is incompatible";
                        warnings.Add(item: blockingReason);
                    }
                    else if (rule.Score > 1.0f)
                    {
                        string elements = string.Join(separator: ", ", values: rule.Elements);
                        bonuses.Add(item: rule.Reason ?? $"[{elements}] synergy bonus (x{rule.Score:F1})");
                    }
                    else if (rule.Score < 1.0f)
                    {
                        string elements = string.Join(separator: ", ", values: rule.Elements);
                        warnings.Add(item: rule.Reason ?? $"[{elements}] reduced compatibility ({rule.Score:F1})");
                    }
                }

                combinedScore = totalWeight > 0 ? weightedSum / totalWeight : _defaultScore;
            }
            else
            {
                combinedScore = _defaultScore;
            }

            foreach (ICompatibilityValidator validator in _validators)
            {
                CompatibilityResult customResult = validator.Validate(ingredients: ingredients);
                if (customResult != null)
                {
                    if (!customResult.IsCompatible)
                    {
                        hasBlocking = true;
                        blockingReason = customResult.Reason ?? "Custom validator rejected combination";
                    }

                    combinedScore *= customResult.CompatibilityScore;
                    warnings.AddRange(collection: customResult.Warnings);
                    bonuses.AddRange(collection: customResult.Bonuses);
                }
            }

            if (hasBlocking)
                return new CompatibilityResult
                {
                    IsCompatible = false,
                    CompatibilityScore = 0f,
                    Reason = blockingReason,
                    Warnings = warnings,
                    Bonuses = bonuses
                };

            return new CompatibilityResult
            {
                IsCompatible = true,
                CompatibilityScore = Math.Min(val1: combinedScore, val2: 2.0f),
                Reason = combinedScore > 1.0f
                    ? "Ingredients have bonus synergy"
                    : "Ingredients are compatible",
                Warnings = warnings,
                Bonuses = bonuses
            };
        }

        /// <summary>
        /// Evaluates a params-array ingredient list.
        /// </summary>
        public CompatibilityResult Check(params string[] ingredients)
        {
            return Check(ingredients: (IReadOnlyList<string>)ingredients);
        }

        /// <summary>
        /// Returns whether every rule element matches a distinct ingredient or resolved group.
        /// </summary>
        private bool IsSubsetMatch(List<string> ruleElements, IReadOnlyList<string> ingredients,
            List<string> resolvedGroups)
        {
            if (ruleElements.Count > ingredients.Count) return false;

            int[] ingredientMatches = new int[ingredients.Count];
            int[] ruleMatches = new int[ruleElements.Count];
            int[] predecessors = new int[ingredients.Count];
            int[] pendingRules = new int[ruleElements.Count];
            Array.Fill(array: ingredientMatches, value: -1);
            Array.Fill(array: ruleMatches, value: -1);

            for (int ruleIndex = 0; ruleIndex < ruleElements.Count; ruleIndex++)
            {
                Array.Fill(array: predecessors, value: -1);
                int nextRule = 0;
                int pendingCount = 1;
                int freeIngredient = -1;
                pendingRules[0] = ruleIndex;

                while (nextRule < pendingCount && freeIngredient < 0)
                {
                    int candidateRule = pendingRules[nextRule++];
                    string ruleElement = ruleElements[index: candidateRule];
                    for (int ingredientIndex = 0; ingredientIndex < ingredients.Count; ingredientIndex++)
                    {
                        if (predecessors[ingredientIndex] >= 0 ||
                            (!ruleElement.Equals(value: ingredients[index: ingredientIndex],
                                 comparisonType: StringComparison.OrdinalIgnoreCase) &&
                             !ruleElement.Equals(value: resolvedGroups[index: ingredientIndex],
                                 comparisonType: StringComparison.OrdinalIgnoreCase)))
                            continue;

                        predecessors[ingredientIndex] = candidateRule;
                        int assignedRule = ingredientMatches[ingredientIndex];
                        if (assignedRule < 0)
                        {
                            freeIngredient = ingredientIndex;
                            break;
                        }

                        pendingRules[pendingCount++] = assignedRule;
                    }
                }

                if (freeIngredient < 0) return false;

                // WHY: Reassign along the augmenting path so a broad group cannot reserve the
                // only ingredient for an exact requirement. Each search visits an ingredient once.
                while (freeIngredient >= 0)
                {
                    int matchedRule = predecessors[freeIngredient];
                    int previousIngredient = ruleMatches[matchedRule];
                    ingredientMatches[freeIngredient] = matchedRule;
                    ruleMatches[matchedRule] = freeIngredient;
                    freeIngredient = previousIngredient;
                }
            }

            return true;
        }

        private string GetGroup(string element)
        {
            return _elementGroups.TryGetValue(key: element, value: out string group) ? group : null;
        }

        /// <summary>Rule count.</summary>
        public int RuleCount => _rules.Count;

        /// <summary>Element count.</summary>
        public int ElementCount => _elementGroups.Count;
    }
}
