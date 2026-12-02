using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// Request validation: the protocol limits (1-255 choice options, 1-10 score levels), question and option ids,
    /// and image attachments, each refused with a named reason before anything is sent.
    /// </summary>
    [TestFixture]
    public sealed class DecisionRequestValidationEditModeTests
    {
        [TestCase(arg: 1)]
        [TestCase(arg: 255)]
        public void Choice_WithinOneTo255Options_IsValid(int count)
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick", options: Options(count: count)));

            Assert.IsEmpty(collection: request.Validate());
        }

        [Test]
        public void Choice_WithZeroOptions_IsRefusedAsTooFew()
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick", options: Options(count: 0)));

            AssertSingle(request: request, code: DecisionErrorReasons.TooFewOptions);
        }

        [Test]
        public void Choice_With256Options_IsRefusedAsTooMany()
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick", options: Options(count: 256)));

            AssertSingle(request: request, code: DecisionErrorReasons.TooManyOptions);
        }

        [TestCase(arg: 1)]
        [TestCase(arg: 10)]
        public void Score_WithinOneToTenLevels_IsValid(int count)
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Score(id: "q", instructions: "rate", levels: Levels(count: count)));

            Assert.IsEmpty(collection: request.Validate());
        }

        [TestCase(arg: 0)]
        [TestCase(arg: 11)]
        public void Score_OutsideOneToTenLevels_IsRefused(int count)
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Score(id: "q", instructions: "rate", levels: Levels(count: count)));

            AssertSingle(request: request, code: DecisionErrorReasons.ScoreLevelsOutOfRange);
        }

        [Test]
        public void YesNo_IsAlwaysTwoOptions_YesFirst()
        {
            DecisionQuestion question = DecisionQuestion.YesNo(id: "q", instructions: "hostile?");

            Assert.AreEqual(expected: 2, actual: question.Options.Count);
            Assert.AreEqual(expected: DecisionQuestion.YesOptionId, actual: question.Options[index: 0].Id);
            Assert.AreEqual(expected: DecisionQuestion.NoOptionId, actual: question.Options[index: 1].Id);
            Assert.IsEmpty(collection: new DecisionRequest(state: "s", question).Validate());
        }

        [Test]
        public void Score_OptionIdsAreZeroBasedLevels()
        {
            DecisionQuestion question = DecisionQuestion.Score(id: "q", instructions: "rate", levels: Levels(count: 3));

            Assert.AreEqual(expected: new[] { "0", "1", "2" },
                actual: new[]
                    { question.Options[index: 0].Id, question.Options[index: 1].Id, question.Options[index: 2].Id });
        }

        [Test]
        public void NoQuestions_IsRefused()
        {
            AssertSingle(request: new DecisionRequest(state: "s"), code: DecisionErrorReasons.NoQuestions);
        }

        [Test]
        public void NullRequest_IsRefused()
        {
            IReadOnlyList<DecisionValidationError> errors = DecisionRequestValidator.Validate(request: null);

            Assert.AreEqual(expected: DecisionErrorReasons.RequestMissing, actual: errors[index: 0].Code);
        }

        [Test]
        public void DuplicateQuestionIds_AreRefused()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"),
                DecisionQuestion.YesNo(id: "q", instructions: "b"));

            AssertSingle(request: request, code: DecisionErrorReasons.DuplicateQuestionId);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "has space")]
        [TestCase(arg: "slash/id")]
        public void InvalidQuestionId_IsRefused(string id)
        {
            AssertSingle(request: new DecisionRequest(state: "s", DecisionQuestion.YesNo(id: id, instructions: "a")),
                code: DecisionErrorReasons.InvalidQuestionId);
        }

        [Test]
        public void QuestionId_WithLettersDigitsAndPunctuation_IsValid()
        {
            Assert.IsEmpty(collection: new DecisionRequest(state: "s",
                DecisionQuestion.YesNo(id: "npc_1.mood-2", instructions: "a")).Validate());
        }

        [Test]
        public void DuplicateOptionIds_AreRefused()
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick", "attack", "attack"));

            AssertSingle(request: request, code: DecisionErrorReasons.DuplicateOptionId);
        }

        [Test]
        public void EmptyOptionId_IsRefused()
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick", "attack", " "));

            AssertSingle(request: request, code: DecisionErrorReasons.InvalidOptionId);
        }

        [Test]
        public void TextAttachment_IsRefusedAsAnImage()
        {
            DecisionRequest request = new(state: "s",
                questions: new[] { DecisionQuestion.YesNo(id: "q", instructions: "a") },
                images: new[] { AiAttachment.FromText(fileName: "notes.txt", text: "hello") });

            AssertSingle(request: request, code: DecisionErrorReasons.UnsupportedImage);
        }

        [Test]
        public void InlinePngAttachment_IsAccepted()
        {
            DecisionRequest request = new(state: "s",
                questions: new[] { DecisionQuestion.YesNo(id: "q", instructions: "a") },
                images: new[] { AiAttachment.Image(data: new byte[] { 1, 2, 3 }, mediaType: "image/png") });

            Assert.IsEmpty(collection: request.Validate());
        }

        [Test]
        public void InvalidResult_CarriesTheFirstReasonAsInvalidRequest()
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick", options: Options(count: 256)));

            DecisionResult result = DecisionResult.Invalid(errors: request.Validate(), backend: "test");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.TooManyOptions, actual: result.ErrorReason);
        }

        private static void AssertSingle(DecisionRequest request, string code)
        {
            IReadOnlyList<DecisionValidationError> errors = request.Validate();
            Assert.AreEqual(expected: 1, actual: errors.Count,
                message: "errors: " + string.Join(separator: "; ", values: Messages(errors: errors)));
            Assert.AreEqual(expected: code, actual: errors[index: 0].Code);
        }

        private static IEnumerable<string> Messages(IReadOnlyList<DecisionValidationError> errors)
        {
            foreach (DecisionValidationError error in errors) yield return error.Code + ": " + error.Message;
        }

        internal static DecisionOption[] Options(int count)
        {
            DecisionOption[] options = new DecisionOption[count];
            for (int i = 0; i < count; i++) options[i] = new DecisionOption(id: "o" + i);

            return options;
        }

        internal static string[] Levels(int count)
        {
            string[] levels = new string[count];
            for (int i = 0; i < count; i++) levels[i] = "level " + i;

            return levels;
        }
    }
}
