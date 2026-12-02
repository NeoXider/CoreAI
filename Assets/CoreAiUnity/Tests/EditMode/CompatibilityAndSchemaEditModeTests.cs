using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Crafting;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CompatibilityChecker"/> and <see cref="JsonSchemaValidator"/>.
    /// </summary>
    public sealed class CompatibilityAndSchemaEditModeTests
    {
        // ═══════════════════════════════════════════════════
        // CompatibilityChecker Tests
        // ═══════════════════════════════════════════════════

        [Test]
        public void Compatibility_EmptyIngredients_ReturnsIncompatible()
        {
            CompatibilityChecker checker = new();
            CompatibilityResult result = checker.Check(ingredients: new List<string>());
            Assert.IsFalse(condition: result.IsCompatible);
            Assert.AreEqual(expected: 0f, actual: result.CompatibilityScore);
        }

        [Test]
        public void Compatibility_SingleIngredient_ReturnsCompatible()
        {
            CompatibilityChecker checker = new();
            CompatibilityResult result = checker.Check("IronOre");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.AreEqual(expected: 1.0f, actual: result.CompatibilityScore);
        }

        [Test]
        public void Compatibility_TwoIngredients_NoRules_ReturnsDefault()
        {
            CompatibilityChecker checker = new(defaultScore: 0.8f);
            CompatibilityResult result = checker.Check("IronOre", "Coal");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.AreEqual(expected: 0.8f, actual: result.CompatibilityScore);
        }

        [Test]
        public void Compatibility_PairRule_BlockingScore_ReturnsIncompatible()
        {
            CompatibilityChecker checker = new();
            checker.AddRule(elementA: "Fire", elementB: "Water", score: 0f, reason: "Fire and Water cancel each other");

            CompatibilityResult result = checker.Check("Fire", "Water");
            Assert.IsFalse(condition: result.IsCompatible);
            Assert.AreEqual(expected: 0f, actual: result.CompatibilityScore);
            Assert.IsTrue(condition: result.Warnings.Count > 0);
        }

        [Test]
        public void Compatibility_PairRule_SynergyScore_ReturnsBonuses()
        {
            CompatibilityChecker checker = new();
            checker.AddRule(elementA: "Fire", elementB: "Earth", score: 1.5f, reason: "Fire and Earth form lava");

            CompatibilityResult result = checker.Check("Fire", "Earth");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.Greater(arg1: result.CompatibilityScore, arg2: 1.0f);
            Assert.IsTrue(condition: result.Bonuses.Count > 0);
        }

        [Test]
        public void Compatibility_PairRule_OrderIndependent()
        {
            CompatibilityChecker checker = new();
            checker.AddRule(elementA: "Fire", elementB: "Water", score: 0f, reason: "Incompatible");

            // Check that the order does not matter
            CompatibilityResult r1 = checker.Check("Fire", "Water");
            CompatibilityResult r2 = checker.Check("Water", "Fire");
            Assert.IsFalse(condition: r1.IsCompatible);
            Assert.IsFalse(condition: r2.IsCompatible);
        }

        [Test]
        public void Compatibility_GroupRule_ThreeElements_Matches()
        {
            CompatibilityChecker checker = new();
            checker.AddGroupRule(score: 1.8f, reason: "Triple synergy: Fire+Earth+Air", "Fire", "Earth", "Air");

            CompatibilityResult result = checker.Check("Fire", "Earth", "Air");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.Greater(arg1: result.CompatibilityScore, arg2: 1.0f);
            Assert.IsTrue(condition: result.Bonuses.Count > 0);
        }

        [Test]
        public void Compatibility_GroupRule_FourElements_Matches()
        {
            CompatibilityChecker checker = new();
            checker.AddGroupRule(score: 2.0f, reason: "Master recipe: all four elements", "Fire", "Water", "Earth",
                "Air");

            CompatibilityResult result = checker.Check("Fire", "Water", "Earth", "Air");
            Assert.IsTrue(condition: result.IsCompatible);
            // Score capped at 2.0
            Assert.AreEqual(expected: 2.0f, actual: result.CompatibilityScore);
        }

        [Test]
        public void Compatibility_GroupRule_DoesNotMatchSubset()
        {
            CompatibilityChecker checker = new();
            checker.AddGroupRule(score: 0f, reason: "Four elements cancel out", "Fire", "Water", "Earth", "Air");

            // Only 3 out of 4 - the four-element rule must not match
            CompatibilityResult result = checker.Check("Fire", "Water", "Earth");
            Assert.IsTrue(condition: result.IsCompatible); // default score 1.0
        }

        [Test]
        public void Compatibility_GroupRule_MatchesAsSubsetOfLargerInput()
        {
            CompatibilityChecker checker = new();
            checker.AddGroupRule(score: 1.5f, reason: "Fire+Earth synergy", "Fire", "Earth");

            // 3 ingredients, but the Fire+Earth pair rule still matches
            CompatibilityResult result = checker.Check("Fire", "Earth", "Wind");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.Greater(arg1: result.CompatibilityScore, arg2: 1.0f);
        }

        [Test]
        public void Compatibility_GroupRule_LargerRuleHasMoreWeight()
        {
            CompatibilityChecker checker = new();
            // Pair rule: Fire+Earth = 0.5 (bad)
            checker.AddRule(elementA: "Fire", elementB: "Earth", score: 0.5f, reason: "Pair: weak");
            // Triple rule: Fire+Earth+Air = 1.8 (synergy, outweighs the pair)
            checker.AddGroupRule(score: 1.8f, reason: "Triple: synergy!", "Fire", "Earth", "Air");

            CompatibilityResult result = checker.Check("Fire", "Earth", "Air");
            Assert.IsTrue(condition: result.IsCompatible);
            // The triple rule weighs 3 against the pair weight of 2
            // (0.5*2 + 1.8*3) / (2+3) = (1.0 + 5.4) / 5 = 1.28
            Assert.Greater(arg1: result.CompatibilityScore, arg2: 1.0f,
                message: "Triple rule should outweigh pair rule");
        }

        [Test]
        public void Compatibility_ElementGroups_MatchesByGroup()
        {
            CompatibilityChecker checker = new();
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "CopperOre", group: "Metal");
            checker.RegisterElement(element: "WaterFlask", group: "Water");
            checker.AddRule(elementA: "Metal", elementB: "Water", score: 0.3f, reason: "Metal rusts in water");

            // IronOre -> Metal, WaterFlask -> Water -> the Metal+Water rule matches
            CompatibilityResult result = checker.Check("IronOre", "WaterFlask");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.Less(arg1: result.CompatibilityScore, arg2: 1.0f);
            Assert.IsTrue(condition: result.Warnings.Count > 0);
        }

        [Test]
        public void Compatibility_ElementGroups_ThreeIngredients_GroupMatch()
        {
            CompatibilityChecker checker = new();
            checker.RegisterElement(element: "FireStone", group: "Fire");
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "WaterFlask", group: "Water");
            checker.AddGroupRule(score: 0f, reason: "Fire+Metal+Water = explosion!", "Fire", "Metal", "Water");

            CompatibilityResult result = checker.Check("FireStone", "IronOre", "WaterFlask");
            Assert.IsFalse(condition: result.IsCompatible);
            Assert.AreEqual(expected: 0f, actual: result.CompatibilityScore);
        }

        [TestCase("Metal", "IronOre", "IronOre", "CopperOre")]
        [TestCase("Metal", "IronOre", "CopperOre", "IronOre")]
        [TestCase("IronOre", "Metal", "IronOre", "CopperOre")]
        [TestCase("IronOre", "Metal", "CopperOre", "IronOre")]
        [TestCase("METAL", "ironore", "IRONORE", "copperore")]
        public async Task Compatibility_OverlappingGroupAndExactRule_IsOrderIndependent(
            string firstRequirement, string secondRequirement, string firstIngredient, string secondIngredient)
        {
            CompatibilityChecker checker = new();
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "CopperOre", group: "Metal");
            checker.AddGroupRule(score: 0f, reason: "Overlapping rule blocks", firstRequirement, secondRequirement);

            await AssertCheckerAndToolResult(checker: checker, ingredients: new[] { firstIngredient, secondIngredient },
                expectedCompatible: false, expectedScore: 0f, expectedReason: "Overlapping rule blocks");
        }

        [TestCase(arg1: "IronOre", arg2: "CopperOre", arg3: "TinOre")]
        [TestCase(arg1: "TinOre", arg2: "IronOre", arg3: "CopperOre")]
        [TestCase(arg1: "CopperOre", arg2: "TinOre", arg3: "IronOre")]
        public async Task Compatibility_RepeatedGroups_ReserveOneIngredientPerRequirement(
            string firstIngredient, string secondIngredient, string thirdIngredient)
        {
            CompatibilityChecker checker = new();
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "CopperOre", group: "Metal");
            checker.RegisterElement(element: "TinOre", group: "Metal");
            checker.AddGroupRule(score: 0f, reason: "Three distinct metals block", "Metal", "Metal", "IronOre");

            await AssertCheckerAndToolResult(checker: checker,
                ingredients: new[] { firstIngredient, secondIngredient, thirdIngredient },
                expectedCompatible: false, expectedScore: 0f, expectedReason: "Three distinct metals block");
        }

        [TestCase(arg1: "IronOre", arg2: "CopperOre", arg3: "Stone")]
        [TestCase(arg1: "Stone", arg2: "IronOre", arg3: "CopperOre")]
        public async Task Compatibility_InsufficientGroupMultiset_DoesNotReuseIngredients(
            string firstIngredient, string secondIngredient, string thirdIngredient)
        {
            CompatibilityChecker checker = new(defaultScore: 0.75f);
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "CopperOre", group: "Metal");
            checker.AddGroupRule(score: 0f, reason: "Requires three metals", "Metal", "Metal", "IronOre");

            await AssertCheckerAndToolResult(checker: checker,
                ingredients: new[] { firstIngredient, secondIngredient, thirdIngredient },
                expectedCompatible: true, expectedScore: 0.75f, expectedReason: "Ingredients are compatible");
        }

        [TestCase(arg1: "IronOre", arg2: "IronOre", arg3: false)]
        [TestCase(arg1: "IronOre", arg2: "CopperOre", arg3: true)]
        [TestCase(arg1: "CopperOre", arg2: "IronOre", arg3: true)]
        public async Task Compatibility_RepeatedExactRequirement_UsesMultisetCounts(
            string firstIngredient, string secondIngredient, bool expectedCompatible)
        {
            CompatibilityChecker checker = new(defaultScore: 0.75f);
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "CopperOre", group: "Metal");
            checker.AddGroupRule(score: 0f, reason: "Requires two iron ores", "IronOre", "IronOre");

            await AssertCheckerAndToolResult(checker: checker, ingredients: new[] { firstIngredient, secondIngredient },
                expectedCompatible: expectedCompatible, expectedScore: expectedCompatible ? 0.75f : 0f,
                expectedReason: expectedCompatible ? "Ingredients are compatible" : "Requires two iron ores");
        }

        [TestCase(arg1: "IronOre", arg2: "Metal", arg3: "Resource")]
        [TestCase(arg1: "Resource", arg2: "Metal", arg3: "IronOre")]
        public async Task Compatibility_GroupAndElementNamesOverlap_ReassignsAlongAnAugmentingPath(
            string firstIngredient, string secondIngredient, string thirdIngredient)
        {
            CompatibilityChecker checker = new();
            checker.RegisterElement(element: "IronOre", group: "Metal");
            checker.RegisterElement(element: "Metal", group: "Resource");
            checker.AddGroupRule(score: 0f, reason: "Chained assignment blocks", "Metal", "Resource", "IronOre");

            await AssertCheckerAndToolResult(checker: checker,
                ingredients: new[] { firstIngredient, secondIngredient, thirdIngredient },
                expectedCompatible: false, expectedScore: 0f, expectedReason: "Chained assignment blocks");
        }

        [Test]
        public void Compatibility_CustomValidator_Rejects()
        {
            CompatibilityChecker checker = new();
            checker.AddValidator(validator: new RejectAllValidator());

            CompatibilityResult result = checker.Check("A", "B");
            Assert.IsFalse(condition: result.IsCompatible);
        }

        [Test]
        public void Compatibility_CustomValidator_AddsBonuses()
        {
            CompatibilityChecker checker = new();
            checker.AddValidator(validator: new BonusValidator());

            CompatibilityResult result = checker.Check("A", "B");
            Assert.IsTrue(condition: result.IsCompatible);
            Assert.IsTrue(condition: result.Bonuses.Count > 0);
        }

        [Test]
        public void Compatibility_RuleCount_TracksAddedRules()
        {
            CompatibilityChecker checker = new();
            Assert.AreEqual(expected: 0, actual: checker.RuleCount);
            checker.AddRule(elementA: "A", elementB: "B", score: 1.0f);
            Assert.AreEqual(expected: 1, actual: checker.RuleCount);
            checker.AddGroupRule(score: 1.0f, reason: "triple", "A", "B", "C");
            Assert.AreEqual(expected: 2, actual: checker.RuleCount);
        }

        [Test]
        public void Compatibility_ElementCount_TracksRegistered()
        {
            CompatibilityChecker checker = new();
            Assert.AreEqual(expected: 0, actual: checker.ElementCount);
            checker.RegisterElement(element: "IronOre", group: "Metal");
            Assert.AreEqual(expected: 1, actual: checker.ElementCount);
        }

        [Test]
        public void Compatibility_MixedPairAndGroupRules_BothApply()
        {
            CompatibilityChecker checker = new();
            checker.AddRule(elementA: "A", elementB: "B", score: 0.8f, reason: "A+B weak");
            checker.AddRule(elementA: "C", elementB: "D", score: 1.2f, reason: "C+D good");
            checker.AddGroupRule(score: 1.5f, reason: "A+B+C+D together = great", "A", "B", "C", "D");

            CompatibilityResult result = checker.Check("A", "B", "C", "D");
            Assert.IsTrue(condition: result.IsCompatible);
            // All 3 rules match. Weighted: (0.8*2 + 1.2*2 + 1.5*4) / (2+2+4) = (1.6+2.4+6.0)/8 = 1.25
            Assert.Greater(arg1: result.CompatibilityScore, arg2: 1.0f);
        }

        [Test]
        public void CompatibilityRule_Pair_FactoryMethod()
        {
            CompatibilityRule rule = CompatibilityRule.Pair(a: "A", b: "B", score: 0.5f, reason: "test");
            Assert.AreEqual(expected: 2, actual: rule.Size);
            Assert.AreEqual(expected: 0.5f, actual: rule.Score);
            Assert.AreEqual(expected: "test", actual: rule.Reason);
        }

        [Test]
        public void CompatibilityRule_Group_FactoryMethod()
        {
            CompatibilityRule rule = CompatibilityRule.Group(score: 1.5f, reason: "synergy", "A", "B", "C");
            Assert.AreEqual(expected: 3, actual: rule.Size);
            Assert.AreEqual(expected: 1.5f, actual: rule.Score);
        }

        [Test]
        public void CompatibilityRule_IsBlocking_WhenScoreZero()
        {
            CompatibilityRule rule = CompatibilityRule.Pair(a: "A", b: "B", score: 0f);
            Assert.IsTrue(condition: rule.IsBlocking);
        }

        [Test]
        public void CompatibilityRule_IsNotBlocking_WhenScorePositive()
        {
            CompatibilityRule rule = CompatibilityRule.Pair(a: "A", b: "B", score: 0.1f);
            Assert.IsFalse(condition: rule.IsBlocking);
        }

        // ═══════════════════════════════════════════════════
        // JsonSchemaValidator Tests
        // ═══════════════════════════════════════════════════

        [Test]
        public void Schema_EmptyJson_ReturnsErrors()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            JsonValidationResult result = schema.Validate(json: "");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.Errors.Count > 0);
        }

        [Test]
        public void Schema_InvalidJson_ReturnsErrors()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            JsonValidationResult result = schema.Validate(json: "not json at all");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "Invalid JSON"));
        }

        [Test]
        public void Schema_MissingRequiredField_ReturnsError()
        {
            JsonSchemaValidator schema = new(schemaName: "CraftResult");
            schema.AddField(name: "itemName", type: "string", required: true);

            JsonValidationResult result = schema.Validate(json: "{}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "Missing required field 'itemName'"));
        }

        [Test]
        public void Schema_AllRequiredFieldsPresent_IsValid()
        {
            JsonSchemaValidator schema = new(schemaName: "CraftResult");
            schema.AddField(name: "itemName", type: "string", required: true);
            schema.AddField(name: "quality", type: "number", required: true);

            JsonValidationResult result = schema.Validate(json: "{\"itemName\":\"Sword\",\"quality\":85}");
            Assert.IsTrue(condition: result.IsValid);
            Assert.IsNotNull(anObject: result.ParsedObject);
        }

        [TestCase(arg1: "\"2026-10-24T12:00:00Z\"", arg2: "2026-10-24T12:00:00Z")]
        [TestCase(arg1: "\"2026-10-24T17:00:00+05:00\"", arg2: "2026-10-24T17:00:00+05:00")]
        [TestCase(arg1: "\"2026-10-24T12\\u003a00\\u003a00Z\"", arg2: "2026-10-24T12:00:00Z")]
        public void Schema_DateLikeQuotedValues_RemainStringsAndHonorAllowedValues(
            string literal, string expectedValue)
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "Timestamp")
                .AddField(name: "when", type: "string", required: true, allowedValues: new[] { expectedValue });

            JsonValidationResult result = schema.Validate(json: "{\"when\":" + literal + "}");

            Assert.IsTrue(condition: result.IsValid, message: result.ErrorSummary);
            Assert.AreEqual(expected: JTokenType.String, actual: result.ParsedObject[propertyName: "when"].Type);
            Assert.AreEqual(expected: expectedValue, actual: result.ParsedObject[propertyName: "when"].Value<string>());

            JsonSchemaValidator differentAllowedValue = new JsonSchemaValidator(schemaName: "Timestamp")
                .AddField(name: "when", type: "string", required: true, allowedValues: new[] { "another timestamp" });
            JsonValidationResult rejected = differentAllowedValue.Validate(json: "{\"when\":" + literal + "}");
            Assert.IsFalse(condition: rejected.IsValid);
            StringAssert.Contains(expected: "not in allowed values", actual: rejected.ErrorSummary);
        }

        [TestCase(arg: "42")]
        [TestCase(arg: "true")]
        [TestCase(arg: "{}")]
        [TestCase(arg: "[]")]
        public void Schema_StringConstraint_StillRejectsOtherJsonTypes(string literal)
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "Timestamp")
                .AddField(name: "when", type: "string", required: true);

            JsonValidationResult result = schema.Validate(json: "{\"when\":" + literal + "}");

            Assert.IsFalse(condition: result.IsValid);
            StringAssert.Contains(expected: "expected string", actual: result.ErrorSummary);
        }

        [TestCase(arg: " {}")]
        [TestCase(arg: " 5")]
        [TestCase(arg: " true")]
        [TestCase(arg: " trailing text")]
        public void Schema_TrailingContent_IsRejectedAfterDatePreservingLoad(string trailingContent)
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "Timestamp")
                .AddField(name: "when", type: "string", required: true);

            JsonValidationResult result = schema.Validate(
                json: "{\"when\":\"2026-10-24T12:00:00Z\"}" + trailingContent);

            Assert.IsFalse(condition: result.IsValid);
            Assert.IsNull(anObject: result.ParsedObject);
            StringAssert.Contains(expected: "Invalid JSON", actual: result.ErrorSummary);
        }

        [TestCase(arg: " \r\n\t")]
        [TestCase(arg: " /* trailing comment */")]
        public void Schema_TrailingWhitespaceAndJsonNetComments_RetainExistingBehavior(string trailingContent)
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "Timestamp")
                .AddField(name: "when", type: "string", required: true);

            JsonValidationResult result = schema.Validate(
                json: "{\"when\":\"2026-10-24T12:00:00Z\"}" + trailingContent);

            Assert.IsTrue(condition: result.IsValid, message: result.ErrorSummary);
            Assert.AreEqual(expected: JTokenType.String, actual: result.ParsedObject[propertyName: "when"].Type);
        }

        [Test]
        public void Schema_WrongType_String_ReturnsError()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "name", type: "string", required: true);

            JsonValidationResult result = schema.Validate(json: "{\"name\": 42}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "expected string"));
        }

        [Test]
        public void Schema_WrongType_Number_ReturnsError()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "value", type: "number", required: true);

            JsonValidationResult result = schema.Validate(json: "{\"value\": \"not a number\"}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "expected number"));
        }

        [Test]
        public void Schema_NumberBelowMin_ReturnsError()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "quality", type: "number", required: true, min: 0, max: 100);

            JsonValidationResult result = schema.Validate(json: "{\"quality\": -5}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "below minimum"));
        }

        [Test]
        public void Schema_NumberAboveMax_ReturnsError()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "quality", type: "number", required: true, min: 0, max: 100);

            JsonValidationResult result = schema.Validate(json: "{\"quality\": 150}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "exceeds maximum"));
        }

        [Test]
        public void Schema_NumberInRange_IsValid()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "quality", type: "number", required: true, min: 0, max: 100);

            JsonValidationResult result = schema.Validate(json: "{\"quality\": 85.5}");
            Assert.IsTrue(condition: result.IsValid);
        }

        [Test]
        public void Schema_EnumValue_Valid()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "rarity", type: "string", required: true,
                allowedValues: new[] { "common", "rare", "epic", "legendary" });

            JsonValidationResult result = schema.Validate(json: "{\"rarity\": \"epic\"}");
            Assert.IsTrue(condition: result.IsValid);
        }

        [Test]
        public void Schema_EnumValue_Invalid()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "rarity", type: "string", required: true,
                allowedValues: new[] { "common", "rare", "epic", "legendary" });

            JsonValidationResult result = schema.Validate(json: "{\"rarity\": \"mythic\"}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.IsTrue(condition: result.ErrorSummary.Contains(value: "not in allowed values"));
        }

        [Test]
        public void Schema_EnumValue_CaseInsensitive()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "rarity", type: "string", required: true,
                allowedValues: new[] { "common", "rare" });

            JsonValidationResult result = schema.Validate(json: "{\"rarity\": \"Rare\"}");
            Assert.IsTrue(condition: result.IsValid);
        }

        [Test]
        public void Schema_OptionalField_MissingIsOk()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "name", type: "string", required: true);
            schema.AddField(name: "description", type: "string", required: false);

            JsonValidationResult result = schema.Validate(json: "{\"name\": \"Sword\"}");
            Assert.IsTrue(condition: result.IsValid);
        }

        [Test]
        public void Schema_BooleanField_Validates()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "isActive", type: "boolean", required: true);

            Assert.IsTrue(condition: schema.Validate(json: "{\"isActive\": true}").IsValid);
            Assert.IsFalse(condition: schema.Validate(json: "{\"isActive\": \"yes\"}").IsValid);
        }

        [Test]
        public void Schema_ArrayField_Validates()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "ingredients", type: "array", required: true);

            Assert.IsTrue(condition: schema.Validate(json: "{\"ingredients\": [\"a\",\"b\"]}").IsValid);
            Assert.IsFalse(condition: schema.Validate(json: "{\"ingredients\": \"not array\"}").IsValid);
        }

        [Test]
        public void Schema_ObjectField_Validates()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "stats", type: "object", required: true);

            Assert.IsTrue(condition: schema.Validate(json: "{\"stats\": {\"hp\": 100}}").IsValid);
            Assert.IsFalse(condition: schema.Validate(json: "{\"stats\": 42}").IsValid);
        }

        [Test]
        public void Schema_IntegerField_AcceptsWholeFloat()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "count", type: "integer", required: true);

            Assert.IsTrue(condition: schema.Validate(json: "{\"count\": 5}").IsValid);
            Assert.IsTrue(condition: schema.Validate(json: "{\"count\": 5.0}").IsValid);
            Assert.IsFalse(condition: schema.Validate(json: "{\"count\": 5.7}").IsValid);
        }

        [Test]
        public void Schema_NonFiniteNumericFields_ReturnStableErrors(
            [Values("number", "Number", "NUMBER", "integer", "Integer", "INTEGER")]
            string fieldType,
            [Values(arg1: "NaN", arg2: "Infinity", arg3: "-Infinity")]
            string literal,
            [Values(arg1: false, arg2: true)]
            bool bounded)
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "FiniteNumber")
                .AddField(name: "value", type: fieldType, required: true, min: bounded ? 1d : (double?)null,
                    max: bounded ? 100d : (double?)null);

            JsonValidationResult result = null;
            Assert.DoesNotThrow(() => result = schema.Validate(json: "{\"value\":" + literal + "}"));

            Assert.IsNotNull(anObject: result);
            Assert.IsFalse(condition: result.IsValid);
            Assert.AreEqual(expected: 1, actual: result.Errors.Count);
            StringAssert.Contains(expected: "expected finite " + fieldType.ToLowerInvariant(),
                actual: result.ErrorSummary);
        }

        [Test]
        public void Schema_FiniteNumericFields_RetainIntegerAndInclusiveRangeRules(
            [Values("number", "Number", "NUMBER", "integer", "Integer", "INTEGER")]
            string fieldType)
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "FiniteNumber")
                .AddField(name: "value", type: fieldType, required: true, min: 1d, max: 100d);

            foreach (string literal in new[] { "1", "100", "1.0", "5.0" })
            {
                JsonValidationResult valid = schema.Validate(json: "{\"value\":" + literal + "}");
                Assert.IsTrue(condition: valid.IsValid, message: literal + ": " + valid.ErrorSummary);
            }

            JsonValidationResult belowMinimum = schema.Validate(json: "{\"value\":0}");
            JsonValidationResult aboveMaximum = schema.Validate(json: "{\"value\":101}");
            Assert.IsFalse(condition: belowMinimum.IsValid);
            Assert.IsFalse(condition: aboveMaximum.IsValid);
            StringAssert.Contains(expected: "below minimum", actual: belowMinimum.ErrorSummary);
            StringAssert.Contains(expected: "exceeds maximum", actual: aboveMaximum.ErrorSummary);

            JsonValidationResult fractional = schema.Validate(json: "{\"value\":5.5}");
            Assert.AreEqual(expected: fieldType.ToLowerInvariant() == "number", actual: fractional.IsValid);
        }

        [Test]
        public void Schema_MarkdownFences_StrippedBeforeParsing()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            schema.AddField(name: "name", type: "string", required: true);

            JsonValidationResult result = schema.Validate(json: "```json\n{\"name\": \"Sword\"}\n```");
            Assert.IsTrue(condition: result.IsValid);
        }

        [Test]
        public void Schema_MultipleErrors_AllReported()
        {
            JsonSchemaValidator schema = new(schemaName: "CraftResult");
            schema.AddField(name: "itemName", type: "string", required: true);
            schema.AddField(name: "quality", type: "number", required: true, min: 0, max: 100);
            schema.AddField(name: "rarity", type: "string", required: true,
                allowedValues: new[] { "common", "rare" });

            // All three fields wrong or missing
            JsonValidationResult result = schema.Validate(json: "{\"quality\": -1, \"rarity\": \"mythic\"}");
            Assert.IsFalse(condition: result.IsValid);
            Assert.AreEqual(expected: 3,
                actual: result.Errors.Count); // missing itemName, quality below min, rarity invalid
        }

        [Test]
        public void Schema_ToPromptDescription_ContainsFieldNames()
        {
            JsonSchemaValidator schema = new(schemaName: "CraftResult");
            schema.AddField(name: "itemName", type: "string", required: true, description: "Name of the crafted item");
            schema.AddField(name: "quality", type: "number", required: true, min: 0, max: 100);

            string prompt = schema.ToPromptDescription();
            Assert.IsTrue(condition: prompt.Contains(value: "itemName"));
            Assert.IsTrue(condition: prompt.Contains(value: "quality"));
            Assert.IsTrue(condition: prompt.Contains(value: "REQUIRED"));
            Assert.IsTrue(condition: prompt.Contains(value: "CraftResult"));
        }

        [Test]
        public void Schema_FieldCount_TracksAddedFields()
        {
            JsonSchemaValidator schema = new(schemaName: "Test");
            Assert.AreEqual(expected: 0, actual: schema.FieldCount);
            schema.AddField(name: "a", type: "string");
            Assert.AreEqual(expected: 1, actual: schema.FieldCount);
            schema.AddField(name: "b", type: "number");
            Assert.AreEqual(expected: 2, actual: schema.FieldCount);
        }

        [Test]
        public void Schema_SchemaName_Accessible()
        {
            JsonSchemaValidator schema = new(schemaName: "MyCraft");
            Assert.AreEqual(expected: "MyCraft", actual: schema.SchemaName);
        }

        [Test]
        public void Schema_FluentApi_Chainable()
        {
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "Test")
                .AddField(name: "a", type: "string", required: true)
                .AddField(name: "b", type: "number")
                .AddField(name: "c", type: "boolean");

            Assert.AreEqual(expected: 3, actual: schema.FieldCount);
        }

        [Test]
        public void Schema_ComplexCraftResult_FullValidation()
        {
            // Realistic scenario: CoreMechanicAI returns a crafting result
            JsonSchemaValidator schema = new JsonSchemaValidator(schemaName: "CraftResult")
                .AddField(name: "itemName", type: "string", required: true, description: "Name of crafted item")
                .AddField(name: "quality", type: "number", required: true, min: 0, max: 100)
                .AddField(name: "rarity", type: "string", required: true,
                    allowedValues: new[] { "common", "uncommon", "rare", "epic", "legendary" })
                .AddField(name: "durability", type: "integer", required: true, min: 1, max: 1000)
                .AddField(name: "effects", type: "array", required: false)
                .AddField(name: "isCursed", type: "boolean", required: false);

            string validJson = @"{
                ""itemName"": ""Flaming Sword"",
                ""quality"": 87.5,
                ""rarity"": ""epic"",
                ""durability"": 450,
                ""effects"": [""fire_damage"", ""glow""],
                ""isCursed"": false
            }";

            JsonValidationResult result = schema.Validate(json: validJson);
            Assert.IsTrue(condition: result.IsValid, message: $"Expected valid but got errors: {result.ErrorSummary}");
            Assert.AreEqual(expected: "Flaming Sword",
                actual: result.ParsedObject[propertyName: "itemName"].ToString());
        }

        // ═══════════════════════════════════════════════════
        // CompatibilityLlmTool Tests
        // ═══════════════════════════════════════════════════

        [Test]
        public void CompatibilityTool_Properties_AreValid()
        {
            CompatibilityChecker checker = new();
            CompatibilityLlmTool tool = new(checker: checker);

            Assert.AreEqual(expected: "check_compatibility", actual: tool.Name);
            Assert.IsTrue(condition: tool.Description.Contains(value: "compatibility"));
            Assert.IsTrue(condition: tool.ParametersSchema.Contains(value: "ingredients"));
        }

        [Test]
        public void CompatibilityTool_NullChecker_Throws()
        {
            Assert.Throws<System.ArgumentNullException>(() => new CompatibilityLlmTool(checker: null));
        }

        [Test]
        public void CompatibilityTool_EmptyIngredients_ReturnsError()
        {
            CompatibilityChecker checker = new();
            CompatibilityLlmTool tool = new(checker: checker);

            string result = tool.ExecuteAsync(ingredients: new string[0]).Result;
            Assert.IsTrue(condition: result.Contains(value: "\"Success\":false") ||
                                     result.Contains(value: "\"Success\": false"));
        }

        [Test]
        public void CompatibilityTool_SingleIngredient_ReturnsError()
        {
            CompatibilityChecker checker = new();
            CompatibilityLlmTool tool = new(checker: checker);

            string result = tool.ExecuteAsync(ingredients: new[] { "OnlyOne" }).Result;
            Assert.IsTrue(condition: result.Contains(value: "at least 2") || result.Contains(value: "At least 2"));
        }

        [Test]
        public void CompatibilityTool_ValidIngredients_ReturnsResult()
        {
            CompatibilityChecker checker = new();
            checker.AddRule(elementA: "Fire", elementB: "Earth", score: 1.5f, reason: "Lava synergy");
            CompatibilityLlmTool tool = new(checker: checker);

            string result = tool.ExecuteAsync(ingredients: new[] { "Fire", "Earth" }).Result;
            Assert.IsTrue(condition: result.Contains(value: "\"Success\":true") ||
                                     result.Contains(value: "\"Success\": true"));
            Assert.IsTrue(condition: result.Contains(value: "\"IsCompatible\":true") ||
                                     result.Contains(value: "\"IsCompatible\": true"));
        }

        [Test]
        public async Task CompatibilityTool_AIFunction_UsesIngredientsArgumentName()
        {
            CompatibilityChecker checker = new();
            checker.AddRule(elementA: "Fire", elementB: "Earth", score: 1.5f, reason: "Lava synergy");
            CompatibilityLlmTool tool = new(checker: checker);
            AIFunction function = tool.CreateAIFunction();

            object result = await function.InvokeAsync(arguments: new AIFunctionArguments(
                arguments: new Dictionary<string, object>
                {
                    { "ingredients", new[] { "Fire", "Earth" } }
                }), cancellationToken: CancellationToken.None);

            string json = result?.ToString() ?? "";
            Assert.IsTrue(condition: json.Contains(value: "\"Success\":true") ||
                                     json.Contains(value: "\"Success\": true"));
            Assert.IsTrue(condition: json.Contains(value: "\"IsCompatible\":true") ||
                                     json.Contains(value: "\"IsCompatible\": true"));
        }

        [Test]
        public void CompatibilityTool_AIFunctionSchema_DefinesRequiredIngredientsProperty()
        {
            CompatibilityChecker checker = new();
            CompatibilityLlmTool tool = new(checker: checker);
            AIFunction function = tool.CreateAIFunction();

            JObject schema = JObject.Parse(json: function.JsonSchema.ToString());
            JToken ingredientsProperty = schema[propertyName: "properties"]?["ingredients"];
            Assert.IsNotNull(anObject: ingredientsProperty,
                message: "Required field 'ingredients' must also be declared in properties.");
            Assert.AreEqual(expected: "array", actual: ingredientsProperty[key: "type"]?.ToString());

            bool ingredientsIsRequired = false;
            foreach (JToken required in schema[propertyName: "required"] ?? new JArray())
                if (required?.ToString() == "ingredients")
                {
                    ingredientsIsRequired = true;
                    break;
                }

            Assert.IsTrue(condition: ingredientsIsRequired, message: "Tool schema should require ingredients.");
        }

        [Test]
        public void CompatibilityTool_ThreeIngredients_Works()
        {
            CompatibilityChecker checker = new();
            checker.AddGroupRule(score: 0f, reason: "Explosive combo!", "Fire", "Oil", "Gunpowder");
            CompatibilityLlmTool tool = new(checker: checker);

            string result = tool.ExecuteAsync(ingredients: new[] { "Fire", "Oil", "Gunpowder" }).Result;
            Assert.IsTrue(condition: result.Contains(value: "\"IsCompatible\":false") ||
                                     result.Contains(value: "\"IsCompatible\": false"));
        }

        // ═══════════════════════════════════════════════════
        // Test helpers
        // ═══════════════════════════════════════════════════

        private static async Task AssertCheckerAndToolResult(CompatibilityChecker checker,
            string[] ingredients, bool expectedCompatible, float expectedScore, string expectedReason)
        {
            CompatibilityResult result = checker.Check(ingredients: ingredients);
            Assert.AreEqual(expected: expectedCompatible, actual: result.IsCompatible);
            Assert.AreEqual(expected: expectedScore, actual: result.CompatibilityScore);
            Assert.AreEqual(expected: expectedReason, actual: result.Reason);
            Assert.AreEqual(expected: expectedCompatible ? 0 : 1, actual: result.Warnings.Count);

            CompatibilityLlmTool tool = new(checker: checker);
            JObject toolResult = JObject.Parse(json: await tool.ExecuteAsync(ingredients: ingredients));
            Assert.IsTrue(condition: toolResult[propertyName: "Success"].Value<bool>());
            Assert.AreEqual(expected: result.IsCompatible,
                actual: toolResult[propertyName: "IsCompatible"].Value<bool>());
            Assert.AreEqual(expected: result.CompatibilityScore,
                actual: toolResult[propertyName: "Score"].Value<float>());
            Assert.AreEqual(expected: result.Reason, actual: toolResult[propertyName: "Reason"].Value<string>());
            CollectionAssert.AreEqual(expected: result.Warnings,
                actual: toolResult[propertyName: "Warnings"].ToObject<string[]>());
            CollectionAssert.AreEqual(expected: result.Bonuses,
                actual: toolResult[propertyName: "Bonuses"].ToObject<string[]>());
        }

        private sealed class RejectAllValidator : ICompatibilityValidator
        {
            public CompatibilityResult Validate(IReadOnlyList<string> ingredients)
            {
                return new CompatibilityResult
                {
                    IsCompatible = false,
                    CompatibilityScore = 0f,
                    Reason = "Rejected by custom validator"
                };
            }
        }

        private sealed class BonusValidator : ICompatibilityValidator
        {
            public CompatibilityResult Validate(IReadOnlyList<string> ingredients)
            {
                return new CompatibilityResult
                {
                    IsCompatible = true,
                    CompatibilityScore = 1.2f,
                    Bonuses = new List<string> { "Custom bonus applied" }
                };
            }
        }
    }
}
