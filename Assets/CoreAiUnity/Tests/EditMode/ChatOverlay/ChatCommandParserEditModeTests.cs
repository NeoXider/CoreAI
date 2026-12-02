using System.Collections.Generic;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The engine-free slash-command parser: what is a command, what is text for the model, and how arguments
    /// split. Runs in Unity EditMode and in the portable suite.
    /// </summary>
    [TestFixture]
    public sealed class ChatCommandParserEditModeTests
    {
        [Test]
        public void Classify_PlainText_IsTextForTheModel_Trimmed()
        {
            ChatInputKind kind = ChatCommandParser.Classify(text: "  build a tower here  ", prefix: '/',
                invocation: out _, modelText: out string text);

            Assert.AreEqual(expected: ChatInputKind.Text, actual: kind);
            Assert.AreEqual(expected: "build a tower here", actual: text);
        }

        [Test]
        public void Classify_WhitespaceOnly_IsEmpty()
        {
            Assert.AreEqual(expected: ChatInputKind.Empty,
                actual: ChatCommandParser.Classify(text: "   ", prefix: '/', invocation: out _, modelText: out _));
            Assert.AreEqual(expected: ChatInputKind.Empty,
                actual: ChatCommandParser.Classify(text: null, prefix: '/', invocation: out _, modelText: out _));
        }

        [Test]
        public void Classify_SlashLine_IsCommandWithNameAndArguments()
        {
            ChatInputKind kind = ChatCommandParser.Classify(text: "/agent  Agent", prefix: '/',
                invocation: out ChatCommandInvocation invocation, modelText: out string text);

            Assert.AreEqual(expected: ChatInputKind.Command, actual: kind);
            Assert.AreEqual(expected: "", actual: text);
            Assert.AreEqual(expected: "agent", actual: invocation.Name);
            Assert.AreEqual(expected: "Agent", actual: invocation.ArgumentText);
            CollectionAssert.AreEqual(expected: new[] { "Agent" }, actual: invocation.Arguments);
            Assert.AreEqual(expected: "/agent  Agent", actual: invocation.RawText);
        }

        [Test]
        public void Classify_SlashInsideText_IsStillText()
        {
            ChatInputKind kind = ChatCommandParser.Classify(text: "make it 1/2 the size", prefix: '/',
                invocation: out _, modelText: out string text);

            Assert.AreEqual(expected: ChatInputKind.Text, actual: kind);
            Assert.AreEqual(expected: "make it 1/2 the size", actual: text);
        }

        [Test]
        public void Classify_DoubledPrefix_EscapesToTextWithOneSlash()
        {
            ChatInputKind kind = ChatCommandParser.Classify(text: "//help is not a command", prefix: '/',
                invocation: out _, modelText: out string text);

            Assert.AreEqual(expected: ChatInputKind.Text, actual: kind);
            Assert.AreEqual(expected: "/help is not a command", actual: text);
        }

        [Test]
        public void Classify_BarePrefix_IsCommandWithEmptyName()
        {
            ChatInputKind kind = ChatCommandParser.Classify(text: "/", prefix: '/',
                invocation: out ChatCommandInvocation invocation, modelText: out _);

            Assert.AreEqual(expected: ChatInputKind.Command, actual: kind);
            Assert.AreEqual(expected: "", actual: invocation.Name);
            Assert.IsFalse(condition: invocation.HasArguments);
        }

        [Test]
        public void Classify_CustomPrefix_OnlyThatPrefixStartsCommands()
        {
            Assert.AreEqual(expected: ChatInputKind.Command,
                actual: ChatCommandParser.Classify(text: "!fly", prefix: '!', invocation: out _, modelText: out _));
            Assert.AreEqual(expected: ChatInputKind.Text,
                actual: ChatCommandParser.Classify(text: "/fly", prefix: '!', invocation: out _, modelText: out _));
        }

        [Test]
        public void Tokenize_QuotedRun_IsOneArgumentWithoutQuotes()
        {
            IReadOnlyList<string> tokens = ChatCommandParser.Tokenize(argumentText: "say \"hello there\" twice");

            CollectionAssert.AreEqual(expected: new[] { "say", "hello there", "twice" }, actual: tokens);
        }

        [Test]
        public void Tokenize_UnterminatedQuote_RunsToTheEnd()
        {
            IReadOnlyList<string> tokens = ChatCommandParser.Tokenize(argumentText: "name \"Big tower");

            CollectionAssert.AreEqual(expected: new[] { "name", "Big tower" }, actual: tokens);
        }

        [Test]
        public void ArgumentAt_OutOfRange_IsEmpty()
        {
            ChatCommandInvocation invocation = ChatCommandParser.ParseInvocation(trimmedCommandLine: "/time noon");

            Assert.AreEqual(expected: "noon", actual: invocation.ArgumentAt(index: 0));
            Assert.AreEqual(expected: "", actual: invocation.ArgumentAt(index: 1));
            Assert.AreEqual(expected: "", actual: invocation.ArgumentAt(index: -1));
        }

        [Test]
        public void IsCommand_MatchesClassify()
        {
            Assert.IsTrue(condition: ChatCommandParser.IsCommand(text: "/stop"));
            Assert.IsFalse(condition: ChatCommandParser.IsCommand(text: "stop"));
            Assert.IsFalse(condition: ChatCommandParser.IsCommand(text: "//stop"));
        }
    }
}
