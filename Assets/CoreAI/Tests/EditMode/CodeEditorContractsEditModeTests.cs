using System;
using System.Collections.Generic;
using System.Threading;
using CoreAI.CodeEditing;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    public sealed class CodeEditorContractsEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [Test]
        public void TypedPrefixDoesNotReplaceTheFirstUsefulCompletionWithItself()
        {
            CodeCompletionEngine engine = new() { Profile = new TestProfile() };
            CodeCompletionResult result = engine.GetCompletions(text: "alp", caret: 3, explicitMode: true);
            Assert.AreEqual(expected: "alpha1", actual: result.Items[index: 0]);
            CollectionAssert.DoesNotContain(collection: result.Items, actual: "alp");
            Assert.IsFalse(condition: result.PrefixIsCompleteWord);
        }

        [Test]
        public void EditorNormalizationPreservesWhitespaceInsideLuaStringData()
        {
            const string source = "local text = [=[a\tb\u00a0c]=]\n";
            string normalized = CodeEditorTextUtility.NormalizeEditorText(text: source, caretIndex: source.Length,
                newCaretIndex: out int caret);
            Assert.AreEqual(expected: source, actual: normalized);
            Assert.AreEqual(expected: source.Length, actual: caret);
            Assert.IsFalse(condition: CodeEditorTextUtility.NeedsEditorNormalization(text: source));
            Assert.AreEqual(expected: source,
                actual: CodeEditorTextUtility.NormalizeEditorText(
                    text: source.Replace(oldValue: "\n", newValue: "\r\n")));
        }

        [Test]
        public void ResultFromAnotherModCannotReuseTheSameRunFence()
        {
            CodeRunRequest first = new(documentId: "doc", languageId: "lua", revision: 2, modId: "first",
                code: "return 1", operation: CodeRunOperation.SaveAndRun,
                timeoutMs: 100, maxSteps: 500_000, expectedSource: null, runId: "shared-run");
            CodeRunRequest second = new(documentId: "doc", languageId: "lua", revision: 2, modId: "second",
                code: "return 1", operation: CodeRunOperation.SaveAndRun,
                timeoutMs: 100, maxSteps: 500_000, expectedSource: null, runId: "shared-run");
            CodeRunResult result = new(request: first, status: CodeRunStatus.Success, message: "ok");
            Assert.IsTrue(condition: result.Matches(request: first));
            Assert.IsFalse(condition: result.Matches(request: second));
        }

        [Test]
        public void LegacyRequestDefaultsRemainBoundedAndResultsKeepTheRevisionFence()
        {
            CodeRunRequest request = new(documentId: "document", languageId: "lua", revision: 7, modId: "mod",
                code: "return true");
            Assert.AreEqual(expected: CodeRunOperation.Run, actual: request.Operation);
            Assert.AreEqual(expected: 100, actual: request.TimeoutMs);
            Assert.AreEqual(expected: 500_000, actual: request.MaxSteps);
            Assert.IsNull(anObject: request.ExpectedSource);
            CodeRunResult result = new(request: request, status: CodeRunStatus.Success, message: "ok");
            Assert.IsTrue(condition: result.Matches(request: request));
            Assert.IsFalse(condition: result.Matches(request: new CodeRunRequest(documentId: "document",
                languageId: "lua", revision: 8, modId: "mod", code: request.Code)));
            Assert.IsFalse(condition: result.Matches(request: new CodeRunRequest(documentId: "document",
                languageId: "lua", revision: 7, modId: "mod", code: request.Code)));
        }

        [Test]
        public void RequestRejectsOversizedDocumentsAndUnboundedLimits()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new CodeRunRequest(documentId: "d", languageId: "lua", revision: 0, modId: "m", code: "",
                    timeoutMs: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new CodeRunRequest(documentId: "d", languageId: "lua", revision: 0, modId: "m", code: "",
                    timeoutMs: 1001));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new CodeRunRequest(documentId: "d", languageId: "lua", revision: 0, modId: "m", code: "", maxSteps: 0));
            Assert.Throws<ArgumentException>(() => new CodeRunRequest(documentId: "d", languageId: "lua", revision: 0,
                modId: "m",
                code: new string(c: 'a', count: CodeEditorLimits.MaximumDocumentCharacters + 1)));
        }

        [Test]
        public void PythonStubAlwaysReportsUnsupportedWithoutExecutionOrPersistence()
        {
            PythonCodeInterpreterStub interpreter = new();
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            CodeRunRequest request = new(documentId: "document", languageId: "python", revision: 3, modId: "mod",
                code: "raise Exception()",
                operation: CodeRunOperation.SaveAndRun);
            CodeRunResult result = interpreter.RunAsync(request: request, cancellationToken: cancellation.Token)
                .GetAwaiter().GetResult();
            Assert.AreEqual(expected: CodeRuntimeCapabilities.None, actual: interpreter.Capabilities);
            Assert.AreEqual(expected: CodeRunStatus.Unsupported, actual: result.Status);
            Assert.IsFalse(condition: result.Executed);
            Assert.IsFalse(condition: result.Persisted);
            Assert.IsTrue(condition: result.Matches(request: request));
        }

        [Test]
        public void LanguageDraftsKeepIndependentTextSelectionsAndRevisions()
        {
            CodeEditorDocument document = new(documentId: "doc", initialLua: "local value = 1");
            document.Update(text: "local value = 2", selection: new CodeSelection(caret: 8, anchor: 2));
            long luaRevision = document.Revision;
            document.SelectLanguage(languageId: "python");
            document.Update(text: "value = 9", selection: new CodeSelection(caret: 5, anchor: 1));
            document.SelectLanguage(languageId: "lua");
            Assert.AreEqual(expected: "local value = 2", actual: document.Text);
            Assert.AreEqual(expected: luaRevision, actual: document.Revision);
            Assert.AreEqual(expected: 8, actual: document.Selection.Caret);
            Assert.AreEqual(expected: 2, actual: document.Selection.Anchor);
        }

        [Test]
        public void HistoryCapsCombinedUndoAndRedoOnPushCoalesceAmendUndoAndRedo()
        {
            CodeEditorHistory history = new();
            string large = new(c: 'x', count: CodeEditorLimits.MaximumDocumentCharacters);
            for (int index = 0; index < 40; index++)
                history.Push(text: large, caretIndex: index, timestampMs: index * 1000L, forceNewEntry: true);
            Assert.LessOrEqual(arg1: history.RetainedCharacterCount, arg2: CodeEditorHistory.MaximumRetainedCharacters);
            while (history.CanUndo)
            {
                Assert.IsNotNull(anObject: history.Undo(currentText: large, currentCaret: 3, currentAnchor: 1));
                Assert.LessOrEqual(arg1: history.RetainedCharacterCount,
                    arg2: CodeEditorHistory.MaximumRetainedCharacters);
            }

            while (history.CanRedo)
            {
                Assert.IsNotNull(anObject: history.Redo());
                Assert.LessOrEqual(arg1: history.RetainedCharacterCount,
                    arg2: CodeEditorHistory.MaximumRetainedCharacters);
            }

            history.Push(text: "x", caretIndex: 1, timestampMs: 50_000);
            history.Push(text: large, caretIndex: 5, timestampMs: 50_001);
            Assert.LessOrEqual(arg1: history.RetainedCharacterCount, arg2: CodeEditorHistory.MaximumRetainedCharacters);
            history.AmendTop(text: large, caretIndex: 7);
            Assert.LessOrEqual(arg1: history.RetainedCharacterCount, arg2: CodeEditorHistory.MaximumRetainedCharacters);
            history.Clear();
            Assert.AreEqual(expected: 0, actual: history.RetainedCharacterCount);
            Assert.IsFalse(condition: history.CanUndo);
            Assert.IsFalse(condition: history.CanRedo);
        }

        [Test]
        public void HistoryRoundTripsSelectionAndRejectsOversizedTextBeforeMutation()
        {
            CodeEditorHistory history = new();
            history.Push(text: "first", caretIndex: 3, timestampMs: 0, forceNewEntry: true, anchorIndex: 1);
            history.Push(text: "second", caretIndex: 5, timestampMs: 1, forceNewEntry: true, anchorIndex: 2);
            CodeEditorSnapshot? previous = history.Undo(currentText: "second", currentCaret: 5, currentAnchor: 2);
            Assert.AreEqual(expected: "first", actual: previous.Value.Text);
            Assert.AreEqual(expected: 1, actual: previous.Value.AnchorIndex);
            CodeEditorSnapshot? restored = history.Redo();
            Assert.AreEqual(expected: "second", actual: restored.Value.Text);
            Assert.AreEqual(expected: 2, actual: restored.Value.AnchorIndex);
            long retained = history.RetainedCharacterCount;
            Assert.Throws<ArgumentException>(() => history.AmendTop(
                text: new string(c: 'x', count: CodeEditorLimits.MaximumDocumentCharacters + 1), caretIndex: 0));
            Assert.AreEqual(expected: retained, actual: history.RetainedCharacterCount);
            Assert.AreEqual(expected: "second", actual: history.CurrentText);
        }

        [Test]
        public void CompletionBoundsHugePrefixesAndUsesDeterministicMaximumItems()
        {
            CodeCompletionEngine completion = new() { Profile = new TestProfile() };
            string longIdentifier = new(c: 'a', count: CodeEditorLimits.MaximumDocumentCharacters);
            Assert.IsFalse(condition: completion.GetCompletions(text: longIdentifier, caret: longIdentifier.Length)
                .HasItems);
            completion.Options.MaxItems = 8;
            CodeCompletionResult result = completion.GetCompletions(text: "al", caret: 2);
            Assert.AreEqual(expected: 8, actual: result.Items.Count);
            Assert.AreEqual(expected: 8, actual: result.Entries.Count);
            Assert.AreEqual(expected: "alpha1", actual: result.Items[index: 0]);
            Assert.IsFalse(condition: result.PrefixIsCompleteWord);
            Assert.IsTrue(condition: CodeCompletionEngine.EnterAccepts(result: result, navigated: false));
            Assert.IsTrue(condition: CodeCompletionEngine.EnterAccepts(result: result, navigated: true));
            CodeCompletionResult completeWord = completion.GetCompletions(text: "alpha1", caret: 6);
            Assert.IsTrue(condition: completeWord.PrefixIsCompleteWord);
            Assert.IsFalse(condition: CodeCompletionEngine.EnterAccepts(result: completeWord, navigated: false));
            Assert.IsTrue(condition: CodeCompletionEngine.EnterAccepts(result: completeWord, navigated: true));
        }

        [Test]
        public void DiagnosticsAndOutputAreBoundedAndCopied()
        {
            List<CodeErrorLocation> diagnostics = new();
            for (int index = 0; index < 100; index++)
                diagnostics.Add(item: new CodeErrorLocation(line: index, column: 1, message: "error"));
            CodeRunResult result = new(status: CodeRunStatus.Failed, message: new string(c: 'x', count: 100_000),
                diagnostics: diagnostics);
            diagnostics.Clear();
            Assert.AreEqual(expected: CodeEditorLimits.MaximumDiagnostics, actual: result.Diagnostics.Count);
            Assert.Less(arg1: result.Message.Length, arg2: CodeEditorLimits.MaximumOutputCharacters + 100);
        }

        private sealed class TestProfile : ICodeLanguageProfile
        {
            public string LanguageId => "test";
            public string DisplayName => "test";
            public string LineCommentToken => "#";

            public IReadOnlyList<string> CompletionWords => new[]
                { "alpha9", "alpha8", "alpha7", "alpha6", "alpha5", "alpha4", "alpha3", "alpha2", "alpha1" };

            public string[] HighlightLines(string[] lines)
            {
                return lines;
            }

            public CodeEnterPlan PlanEnter(string text, int selectionStart, int selectionEnd)
            {
                return default;
            }
        }
    }
}
