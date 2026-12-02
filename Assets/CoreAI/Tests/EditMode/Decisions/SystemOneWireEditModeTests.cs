using System;
using CoreAI.Ai;
using CoreAI.Decisions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The System One wire against fixtures written from the documented shapes: request body per dialect, URLs,
    /// and response parsing into renormalised, calibrated answers, with the failure twins.
    /// </summary>
    [TestFixture]
    public sealed class SystemOneWireEditModeTests
    {
        private const double Tolerance = 1e-6;

        [Test]
        public void Request_HasModelStateAndTypedQuestions()
        {
            JObject body = Build(request: DecisionFixtures.NpcRequest(), model: "jev-1.14",
                dialect: SystemOneDialect.TypeSafe());

            Assert.AreEqual(expected: "jev-1.14", actual: (string)body[propertyName: "model"]);
            Assert.AreEqual(expected: "A goblin with 3 hp faces the player.",
                actual: (string)body[propertyName: "state"]);
            JObject questions = (JObject)body[propertyName: "questions"];
            Assert.AreEqual(expected: new[] { "hostile", "action", "danger" }, actual: PropertyNames(obj: questions));

            JObject hostile = (JObject)questions[propertyName: "hostile"];
            Assert.AreEqual(expected: "noul", actual: (string)hostile[propertyName: "type"]);
            Assert.AreEqual(expected: "Is the player hostile?", actual: (string)hostile[propertyName: "instructions"]);
            Assert.AreEqual(expected: "the player attacks",
                actual: (string)hostile[propertyName: "criteria"][key: "true"]);
            Assert.AreEqual(expected: "the player trades",
                actual: (string)hostile[propertyName: "criteria"][key: "false"]);

            JObject action = (JObject)questions[propertyName: "action"];
            Assert.AreEqual(expected: "choice", actual: (string)action[propertyName: "type"]);
            Assert.AreEqual(expected: "Hit the player.",
                actual: (string)action[propertyName: "criteria"][key: "attack"]);
            Assert.AreEqual(expected: JTokenType.Null, actual: action[propertyName: "criteria"][key: "flee"].Type,
                message: "an option without description is null");
            Assert.AreEqual(expected: new[] { "attack", "flee", "trade" },
                actual: PropertyNames(obj: (JObject)action[propertyName: "criteria"]));

            JObject danger = (JObject)questions[propertyName: "danger"];
            Assert.AreEqual(expected: "score", actual: (string)danger[propertyName: "type"]);
            Assert.AreEqual(expected: new[] { "safe", "wary", "risky", "deadly" },
                actual: ((JArray)danger[propertyName: "criteria"]).ToObject<string[]>());

            Assert.IsNull(anObject: body[propertyName: "assets"]);
            Assert.IsNull(anObject: body[propertyName: "files"]);
            Assert.IsNull(anObject: body[propertyName: "images"]);
        }

        [Test]
        public void Request_WithoutModelOrDescriptions_OmitsThem()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: ""));

            JObject body = Build(request: request, model: "", dialect: SystemOneDialect.LlamaCpp());

            Assert.IsNull(anObject: body[propertyName: "model"],
                message: "llama.cpp ignores model; an empty one is not sent");
            Assert.IsNull(anObject: body[propertyName: "questions"][key: "q"][key: "criteria"]);
            Assert.IsNull(anObject: body[propertyName: "questions"][key: "q"][key: "instructions"]);
        }

        [Test]
        public void Request_AssetsDialect_KeysEveryImageAndReferencesItInTheState()
        {
            DecisionRequest request = WithImages(AiAttachment.Image(data: new byte[] { 1, 2 }, mediaType: "image/png"),
                AiAttachment.Image(data: new byte[] { 3 }, mediaType: "image/jpeg"));

            JObject body = Build(request: request, model: "m", dialect: SystemOneDialect.TypeSafe());

            JObject assets = (JObject)body[propertyName: "assets"];
            Assert.AreEqual(expected: "png", actual: (string)assets[propertyName: "image_1"][key: "format"]);
            Assert.AreEqual(expected: "image", actual: (string)assets[propertyName: "image_1"][key: "type"]);
            Assert.AreEqual(expected: Convert.ToBase64String(inArray: new byte[] { 1, 2 }),
                actual: (string)assets[propertyName: "image_1"][key: "data_base64"]);
            Assert.AreEqual(expected: "jpg", actual: (string)assets[propertyName: "image_2"][key: "format"]);
            StringAssert.Contains(expected: "image_1", actual: (string)body[propertyName: "state"]);
            StringAssert.Contains(expected: "image_2", actual: (string)body[propertyName: "state"]);
        }

        [Test]
        public void Request_AssetsDialect_RefusesWebp_ButOllamaTakesIt()
        {
            DecisionRequest request = WithImages(AiAttachment.Image(data: new byte[] { 9 }, mediaType: "image/webp"));

            JObject refused = SystemOneWire.BuildRequestBody(request: request, model: "m",
                dialect: SystemOneDialect.TypeSafe(),
                error: out DecisionValidationError error);
            JObject ollama = Build(request: request, model: "m", dialect: SystemOneDialect.Ollama());

            Assert.IsNull(anObject: refused);
            Assert.AreEqual(expected: DecisionErrorReasons.UnsupportedImageFormat, actual: error.Code);
            Assert.AreEqual(expected: Convert.ToBase64String(inArray: new byte[] { 9 }),
                actual: (string)ollama[propertyName: "images"][key: 0],
                message: "Ollama takes raw base64, no data: prefix");
        }

        [Test]
        public void Request_LlamaCppDialect_SendsDataUrlFiles()
        {
            DecisionRequest request = WithImages(AiAttachment.Image(data: new byte[] { 1 }, mediaType: "image/png"));

            JObject body = Build(request: request, model: "m", dialect: SystemOneDialect.LlamaCpp());

            Assert.AreEqual(expected: "data:image/png;base64," + Convert.ToBase64String(inArray: new byte[] { 1 }),
                actual: (string)body[propertyName: "files"][key: 0]);
            Assert.AreEqual(expected: "s", actual: (string)body[propertyName: "state"],
                message: "data-URL files need no reference in the state");
        }

        [TestCase(arg1: "http://127.0.0.1:8080/v1", arg2: "http://127.0.0.1:8080/v1/systemone")]
        [TestCase(arg1: "http://127.0.0.1:8080/v1/", arg2: "http://127.0.0.1:8080/v1/systemone")]
        [TestCase(arg1: "http://127.0.0.1:8080", arg2: "http://127.0.0.1:8080/v1/systemone")]
        [TestCase(arg1: "https://api.typesafe.ai/v1", arg2: "https://api.typesafe.ai/v1/systemone")]
        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: "https://openrouter.ai/api/v1/systemone")]
        public void Url_AppendsTheRouteLikeChat(string baseUrl, string expected)
        {
            Assert.AreEqual(expected: expected, actual: SystemOneWire.BuildUrl(baseUrl: baseUrl));
        }

        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: "https://openrouter.ai/api/alpha/decisions")]
        [TestCase(arg1: "https://openrouter.ai", arg2: "https://openrouter.ai/api/alpha/decisions")]
        public void Url_OpenRouterAlpha(string baseUrl, string expected)
        {
            Assert.AreEqual(expected: expected, actual: DecisionUrls.OpenRouterAlphaDecisions(baseUrl: baseUrl));
        }

        [TestCase(arg1: "https://api.typesafe.ai/v1", arg2: "typesafe")]
        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: "openrouter")]
        [TestCase(arg1: "http://localhost:11434/v1", arg2: "ollama")]
        [TestCase(arg1: "http://localhost:1234/v1", arg2: "lmstudio")]
        [TestCase(arg1: "http://127.0.0.1:8080/v1", arg2: "llama.cpp")]
        public void Dialect_IsPickedFromTheBaseUrl(string baseUrl, string expected)
        {
            Assert.AreEqual(expected: expected, actual: SystemOneDialect.ForBaseUrl(baseUrl: baseUrl).Name);
        }

        [Test]
        public void Response_TypeSafeFixture_GivesRenormalisedCalibratedAnswers()
        {
            DecisionRequest request = DecisionFixtures.NpcRequest();
            request.ConsumerId = "npc-brain";

            DecisionResult result =
                SystemOneWire.ParseResponse(json: DecisionFixtures.TypeSafeResponse, request: request,
                    backend: "systemone");

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.IsTrue(condition: result.Calibrated);
            Assert.AreEqual(expected: "jev-1.14-20261001", actual: result.Model);
            Assert.AreEqual(expected: 3, actual: result.Answers.Count);

            DecisionAnswer hostile = result.Find(questionId: "hostile");
            Assert.IsTrue(condition: hostile.IsYes);
            Assert.AreEqual(expected: 0.82, actual: hostile.Probabilities[index: 0], delta: Tolerance);
            Assert.AreEqual(expected: 0.18, actual: hostile.Probabilities[index: 1], delta: Tolerance);
            Assert.AreEqual(expected: 0.82, actual: hostile.Confidence, delta: Tolerance,
                message: "noul has no confidence field: max(p, 1-p)");

            DecisionAnswer action = result.Find(questionId: "action");
            Assert.AreEqual(expected: "flee", actual: action.ChosenOptionId);
            Assert.AreEqual(expected: 1, actual: action.ChosenIndex);
            Assert.AreEqual(expected: 0.71, actual: action.Confidence, delta: Tolerance);
            Assert.AreEqual(expected: 0.79, actual: action.ProbabilityOf(optionId: "flee"), delta: Tolerance);

            DecisionAnswer danger = result.Find(questionId: "danger");
            Assert.AreEqual(expected: 3, actual: danger.ChosenIndex, message: "the most likely level");
            Assert.AreEqual(expected: 2.4, actual: danger.ExpectedScore.Value, delta: Tolerance);

            foreach (DecisionAnswer answer in result.Answers)
            {
                Assert.AreEqual(expected: 1d, actual: Sum(answer: answer), delta: Tolerance,
                    message: answer.QuestionId);
                Assert.IsTrue(condition: answer.Calibrated, message: answer.QuestionId);
            }

            Assert.AreEqual(expected: 174, actual: result.Usage.PromptTokens);
            Assert.AreEqual(expected: 3, actual: result.Usage.CompletionTokens);
            Assert.AreEqual(expected: 177, actual: result.Usage.TotalTokens);
            Assert.AreEqual(expected: "npc-brain", actual: result.Usage.RoleId);
            Assert.IsTrue(condition: result.Usage.Success);
        }

        [Test]
        public void Response_OllamaFixture_RenormalisesAServerSumBelowOne()
        {
            DecisionRequest request = new(state: "checkout returns 500",
                DecisionQuestion.Choice(id: "label", instructions: "", "billing", "bug", "account"));

            DecisionResult result = SystemOneWire.ParseResponse(json: DecisionFixtures.OllamaResponse, request: request,
                backend: "systemone");

            DecisionAnswer label = result.Find(questionId: "label");
            Assert.AreEqual(expected: 1d, actual: Sum(answer: label), delta: Tolerance);
            Assert.AreEqual(expected: 0.9781 / 0.9999, actual: label.ProbabilityOf(optionId: "bug"), delta: Tolerance);
            Assert.AreEqual(expected: "bug", actual: label.ChosenOptionId);
        }

        [Test]
        public void Response_LlamaCppFixture_ParsesAllThreeTypes()
        {
            DecisionRequest request = new(state: "I was charged twice.",
                DecisionQuestion.Choice(id: "route", instructions: "", "billing", "shipping", "technical"),
                DecisionQuestion.YesNo(id: "refund", instructions: "Refund?"),
                DecisionQuestion.Score(id: "urgency", instructions: "",
                    levels: new[] { "can wait", "this week", "today", "right now" }));

            DecisionResult result =
                SystemOneWire.ParseResponse(json: DecisionFixtures.LlamaCppResponse, request: request,
                    backend: "systemone");

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: "billing", actual: result.Find(questionId: "route").ChosenOptionId);
            Assert.AreEqual(expected: 0.6328, actual: result.Find(questionId: "refund").ProbabilityOf(optionId: "yes"),
                delta: Tolerance);
            Assert.AreEqual(expected: 2, actual: result.Find(questionId: "urgency").ChosenIndex);
            Assert.AreEqual(expected: 1.7, actual: result.Find(questionId: "urgency").ExpectedScore.Value,
                delta: Tolerance);
            Assert.AreEqual(expected: 0, actual: result.Usage.CompletionTokens);
        }

        [Test]
        public void Response_NoulWithConfidence_UsesTheServerValue()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"));

            DecisionResult result = SystemOneWire.ParseResponse(
                json: "{\"answers\":{\"q\":{\"type\":\"noul\",\"noul\":0.3,\"confidence\":0.55}}}", request: request,
                backend: "openrouter");

            DecisionAnswer answer = result.Find(questionId: "q");
            Assert.IsFalse(condition: answer.IsYes);
            Assert.AreEqual(expected: 0.55, actual: answer.Confidence, delta: Tolerance);
        }

        [Test]
        public void Response_Refusal_IsPerQuestion_AndTheRestIsStillAnswered()
        {
            DecisionRequest request = new(state: "s",
                DecisionQuestion.Choice(id: "team", instructions: "", "account", "frontend", "payments"),
                DecisionQuestion.YesNo(id: "unsafe", instructions: "a"));

            DecisionResult result = SystemOneWire.ParseResponse(json: DecisionFixtures.OpenRouterRefusalResponse,
                request: request,
                backend: "openrouter");

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "payments", actual: result.Find(questionId: "team").ChosenOptionId);
            Assert.IsTrue(condition: result.Find(questionId: "unsafe").Refused);
            Assert.AreEqual(expected: -1, actual: result.Find(questionId: "unsafe").ChosenIndex);
            Assert.IsFalse(condition: result.Calibrated, message: "a refused answer has no calibrated distribution");
            Assert.AreEqual(expected: 40, actual: result.Usage.CacheReadTokens);
        }

        [Test]
        public void Response_MissingAnswer_IsEmptyResponse()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"),
                DecisionQuestion.YesNo(id: "other", instructions: "b"));

            DecisionResult result = SystemOneWire.ParseResponse(
                json: "{\"answers\":{\"q\":{\"type\":\"noul\",\"noul\":0.3}}}", request: request, backend: "systemone");

            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.MissingAnswer, actual: result.ErrorReason);
            StringAssert.Contains(expected: "other", actual: result.Error);
        }

        [Test]
        public void Response_TypeMismatch_IsMalformed()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"));

            DecisionResult result = SystemOneWire.ParseResponse(
                json: "{\"answers\":{\"q\":{\"type\":\"choice\",\"choice\":\"yes\"}}}", request: request,
                backend: "systemone");

            Assert.AreEqual(expected: DecisionErrorReasons.MalformedResponse, actual: result.ErrorReason);
        }

        [TestCase(arg: "not json")]
        [TestCase(arg: "[1,2]")]
        [TestCase(arg: "{\"model\":\"m\"}")]
        [TestCase(arg: "{\"answers\":{\"q\":{\"type\":\"noul\"}}}")]
        public void Response_WithoutUsableAnswers_IsMalformed(string body)
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "q", instructions: "a"));

            DecisionResult result = SystemOneWire.ParseResponse(json: body, request: request, backend: "systemone");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: DecisionErrorReasons.MalformedResponse, actual: result.ErrorReason);
        }

        [Test]
        public void Response_ChoiceWithoutProbabilities_IsOneHotAndUncalibrated()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.Choice(id: "q", instructions: "", "a", "b"));

            DecisionResult result = SystemOneWire.ParseResponse(
                json: "{\"answers\":{\"q\":{\"type\":\"choice\",\"choice\":\"b\"}}}", request: request,
                backend: "systemone");

            DecisionAnswer answer = result.Find(questionId: "q");
            Assert.AreEqual(expected: new[] { 0d, 1d }, actual: answer.Probabilities);
            Assert.IsFalse(condition: answer.Calibrated,
                message: "a distribution the server never sent is not calibrated");
        }

        [Test]
        public void Response_ProbabilitiesAsAlignedArray_AreAccepted()
        {
            DecisionRequest request = new(state: "s", DecisionQuestion.Choice(id: "q", instructions: "", "a", "b"));

            DecisionResult result = SystemOneWire.ParseResponse(
                json: "{\"answers\":{\"q\":{\"type\":\"choice\",\"probabilities\":[0.2,0.6]}}}", request: request,
                backend: "systemone");

            DecisionAnswer answer = result.Find(questionId: "q");
            Assert.AreEqual(expected: "b", actual: answer.ChosenOptionId);
            Assert.AreEqual(expected: 0.75, actual: answer.ProbabilityOf(optionId: "b"), delta: Tolerance);
            Assert.AreEqual(expected: 0.75, actual: answer.Confidence, delta: Tolerance,
                message: "without confidence the top probability stands in");
            Assert.IsTrue(condition: answer.Calibrated);
        }

        private static JObject Build(DecisionRequest request, string model, SystemOneDialect dialect)
        {
            JObject body = SystemOneWire.BuildRequestBody(request: request, model: model, dialect: dialect,
                error: out DecisionValidationError error);
            Assert.IsNull(anObject: error, message: error?.Message);
            return body;
        }

        private static DecisionRequest WithImages(params AiAttachment[] images)
        {
            return new DecisionRequest(state: "s",
                questions: new[] { DecisionQuestion.YesNo(id: "q", instructions: "a") }, images: images);
        }

        private static string[] PropertyNames(JObject obj)
        {
            System.Collections.Generic.List<string> names = new();
            foreach (JProperty property in obj.Properties()) names.Add(item: property.Name);

            return names.ToArray();
        }

        private static double Sum(DecisionAnswer answer)
        {
            double sum = 0d;
            foreach (double p in answer.Probabilities) sum += p;

            return sum;
        }
    }
}
