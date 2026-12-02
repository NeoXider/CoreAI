using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class AskUserEditModeTests
    {
        private const string Question =
            "{\"header\":\"Mode\",\"question\":\"Which mode?\",\"options\":[{\"label\":\"Solo\"}," +
            "{\"label\":\"Co-op\",\"description\":\"Play with a friend\"}]}";
        private const string Second =
            "{\"header\":\"Map\",\"question\":\"Which map?\",\"options\":[{\"label\":\"Island\"},{\"label\":\"City\"}]}";
        private const string Single = "{\"questions\":[" + Question + "]}";

        [TestCase("{}","questions")]
        [TestCase("{\"questions\":[]}","questions")]
        [TestCase("{\"questions\":[" + Question + "," + Question + "," + Question + "," + Question + "," + Question + "]}","questions")]
        [TestCase("{\"questions\":[{\"header\":\"0123456789012345678901234\"}]}","header")]
        [TestCase("{\"questions\":[{\"header\":\"Mode\",\"question\":42}]}","question")]
        [TestCase("{\"questions\":[{\"header\":\"Mode\",\"question\":\"Choose\",\"multiSelect\":\"true\"}]}","multiSelect")]
        [TestCase("{\"questions\":[{\"header\":\"Mode\",\"question\":\"Choose\",\"options\":[{\"label\":\"Only\"}]}]}","options")]
        [TestCase("{\"questions\":[{\"header\":\"Mode\",\"question\":\"Choose\",\"options\":[{\"label\":\"A\"},{\"label\":\"A\"}]}]}","label")]
        [TestCase("{\"questions\":[{\"header\":\"Mode\",\"question\":\"Choose\",\"options\":[{\"label\":\"A\"},{\"label\":\"B\",\"description\":17}]}]}","description")]
        public async Task InvalidArgumentsReturnFieldErrorWithoutOpening(string arguments, string field)
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            string error = (string)await tool.InvokeJsonAsync(argumentsJson: arguments);
            StringAssert.StartsWith(expected: "Error: ask_user", actual: error);
            StringAssert.Contains(expected: field, actual: error);
            Assert.IsNull(anObject: session.Current);
        }

        [Test]
        public async Task OptionAnswerResumesAndReleasesIdleSuspension()
        {
            AskUserSession session = new();
            LlmRequestProgress progress = new();
            AskUserTool tool = new(session: session, progress: progress);
            int opened = 0;
            int answered = 0;
            int closed = 0;
            session.Opened += _ => opened++;
            session.Answered += _ => answered++;
            session.Closed += _ => closed++;

            Task<object> result = tool.InvokeJsonAsync(argumentsJson: Single);
            AskUserBatch batch = session.Current;

            Assert.IsFalse(condition: result.IsCompleted);
            Assert.IsTrue(condition: progress.IsIdleDeadlineSuspended);
            Assert.AreEqual(expected: "Play with a friend", actual: batch.Questions[0].Options[1].Description);
            Assert.IsFalse(condition: session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Unknown" }));
            Assert.IsTrue(condition: session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Co-op" }));
            Assert.AreEqual(expected: "{\"answers\":[{\"header\":\"Mode\",\"selected\":[\"Co-op\"],\"text\":null}]}",
                actual: await result);
            Assert.AreEqual(expected: (1, 1, 1), actual: (opened, answered, closed));
            Assert.IsFalse(condition: progress.IsIdleDeadlineSuspended);
            Assert.IsNull(anObject: session.Current);
            Assert.IsFalse(condition: session.TrySubmitText(batch: batch, text: "Late"));
        }

        [Test]
        public async Task TwoQuestionsAcceptFreeTextAndMultiSelectInRequestOrder()
        {
            string multi = "{\"questions\":[{\"multiSelect\":true," + Question.Substring(startIndex: 1) + "," + Second + "]}";
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson: multi);
            Assert.IsFalse(condition: result.IsCompleted);
            AskUserBatch batch = session.Current;
            Assert.IsFalse(condition: session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Solo", "Solo" }));
            Assert.IsTrue(condition: session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Co-op", "Solo" }));
            Assert.IsFalse(condition: result.IsCompleted);
            Assert.IsTrue(condition: session.TrySubmitText(batch: batch, text: "  Make a forest  "));
            Assert.AreEqual(
                expected: "{\"answers\":[{\"header\":\"Mode\",\"selected\":[\"Solo\",\"Co-op\"],\"text\":null}," +
                          "{\"header\":\"Map\",\"selected\":[],\"text\":\"Make a forest\"}]}",
                actual: await result);
        }

        [Test]
        public async Task DismissalReturnsDeclinedWithEarlierAnswers()
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson: "{\"questions\":[" + Question + "," + Second + "]}");
            AskUserBatch batch = session.Current;
            Assert.IsTrue(condition: session.TrySelect(batch: batch, questionIndex: 1, labels: new[] { "City" }));
            Assert.IsTrue(condition: session.TryDecline(batch: batch));
            JObject response = JObject.Parse(json: (string)await result);
            Assert.IsTrue(condition: (bool)response["declined"]);
            Assert.AreEqual(expected: "Map", actual: (string)response["answers"][0]["header"]);
        }

        [Test]
        public async Task CancellingTheTurnClosesTheBatchAndPropagatesCancellation()
        {
            AskUserSession session = new();
            LlmRequestProgress progress = new();
            AskUserTool tool = new(session: session, progress: progress);
            using CancellationTokenSource source = new();
            Task<object> result = tool.InvokeJsonAsync(argumentsJson: Single, cancellationToken: source.Token);
            AskUserBatch batch = session.Current;
            source.Cancel();
            try
            {
                await result;
                Assert.Fail(message: "The tool should propagate turn cancellation.");
            }
            catch (OperationCanceledException cancelled)
            {
                Assert.AreEqual(expected: source.Token, actual: cancelled.CancellationToken);
            }
            Assert.IsTrue(condition: batch.IsClosed);
            Assert.IsFalse(condition: batch.Declined);
            Assert.IsNull(anObject: session.Current);
            Assert.IsFalse(condition: progress.IsIdleDeadlineSuspended);
        }

        [Test]
        public async Task AskUserRejectsOversizedTextAndAcceptsTheLimit()
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson: Single);
            AskUserBatch batch = session.Current;
            string accepted = new(c: 'a', count: AskUserSession.MaxTextLength);

            Assert.IsFalse(condition: session.TrySubmitText(batch: batch, text: accepted + "x"));
            StringAssert.Contains(expected: "2000", actual: batch.SubmissionError);
            Assert.AreSame(expected: batch, actual: session.Current);
            Assert.IsFalse(condition: result.IsCompleted);
            Assert.IsTrue(condition: session.TrySubmitText(batch: batch, text: accepted));
            Assert.AreEqual(expected: "", actual: batch.SubmissionError);
            Assert.AreEqual(expected: accepted,
                actual: (string)JObject.Parse(json: (string)await result)["answers"][0]["text"]);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task AskUserOpenedObserversFinishBeforeAReentrantTerminalEvent(bool cancel)
        {
            AskUserSession session = new();
            using CancellationTokenSource source = new();
            List<string> events = new();
            bool accepted = false;
            session.Opened += batch =>
            {
                events.Add(item: "opened-first");
                if (cancel) source.Cancel();
                accepted = session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Solo" });
            };
            session.Opened += _ => events.Add(item: "opened-second");
            session.Answered += _ => events.Add(item: "answered");
            session.Cancelled += _ => events.Add(item: "cancelled");
            session.Closed += _ => events.Add(item: "closed");
            AskUserTool tool = new(session: session);

            Task<object> result = tool.InvokeJsonAsync(argumentsJson: Single, cancellationToken: source.Token);
            try { await result; }
            catch (OperationCanceledException) when (cancel) { }

            Assert.AreEqual(expected: cancel, actual: result.IsCanceled);
            Assert.AreEqual(expected: !cancel, actual: accepted);
            CollectionAssert.AreEqual(expected: new[] { "opened-first", "opened-second",
                cancel ? "cancelled" : "answered", "closed" }, actual: events);
        }

        [Test]
        public async Task AskUserSerializesCompetingSubmissionAndCancellationBehindOpened()
        {
            AskUserSession session = new();
            using CancellationTokenSource source = new();
            using ManualResetEventSlim releaseOpened = new();
            TaskCompletionSource<AskUserBatch> entered = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            List<string> events = new();
            session.Opened += batch =>
            {
                entered.TrySetResult(result: batch);
                releaseOpened.Wait(timeout: TimeSpan.FromSeconds(value: 5));
                events.Add(item: "opened");
            };
            session.Answered += _ => events.Add(item: "answered");
            session.Cancelled += _ => events.Add(item: "cancelled");
            session.Closed += _ => events.Add(item: "closed");
            AskUserTool tool = new(session: session);
            Task<object> turn = Task.Run(function: () =>
                tool.InvokeJsonAsync(argumentsJson: Single, cancellationToken: source.Token));
            bool accepted;
            try
            {
                AskUserBatch batch = await entered.Task;
                await Task.WhenAll(tasks: new[]
                {
                    Task.Run(action: source.Cancel),
                    Task.Run(action: () => session.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Solo" }))
                });
                accepted = batch.GetAnswer(questionIndex: 0) != null;
                Assert.IsEmpty(collection: events);
            }
            finally
            {
                releaseOpened.Set();
            }

            try { await turn; }
            catch (OperationCanceledException) when (!accepted) { }

            Assert.AreEqual(expected: !accepted, actual: turn.IsCanceled);
            CollectionAssert.AreEqual(expected: new[] { "opened", accepted ? "answered" : "cancelled", "closed" },
                actual: events);
        }

        [Test]
        public void RuntimeSwitchChangesToolAvailabilityOnTheNextRequest()
        {
            AskUserSession session = new() { Enabled = false };
            AiTaskRequest first = new();
            AskUserTool.Attach(request: first, session: session);
            Assert.IsNull(anObject: first.RequestTools);

            session.Enabled = true;
            AiTaskRequest second = new();
            AskUserTool.Attach(request: second, session: session);
            Assert.AreEqual(expected: "ask_user", actual: second.RequestTools[0].Name);

            session.Enabled = false;
            AiTaskRequest third = new();
            AskUserTool.Attach(request: third, session: session);
            Assert.IsNull(anObject: third.RequestTools);
        }
    }
}
