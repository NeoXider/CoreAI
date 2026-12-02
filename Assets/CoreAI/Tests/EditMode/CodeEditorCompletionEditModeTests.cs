using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using CoreAI.CodeEditing;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Engine-free contracts of the Lua editor's completion, signature hints, snippets and incremental highlighting,
    /// against a small hand-built API catalog (the Roblox-built catalog has its own fixture on the Mods side).
    /// </summary>
    public sealed class CodeEditorCompletionEditModeTests
    {
        private sealed class LuaProfile : ICodeLanguageProfile, ICodeCompletionProvider, ICodeSignatureProvider
        {
            public LuaProfile(CodeApiCatalog catalog, CodeSnippetTable snippets = null)
            {
                Provider = new LuaCompletionProvider(catalog: catalog, snippets: snippets);
            }

            public LuaCompletionProvider Provider { get; }
            public string LanguageId => "lua";
            public string DisplayName => "Lua";
            public string LineCommentToken => "--";
            public IReadOnlyList<string> CompletionWords => Array.Empty<string>();

            public string[] HighlightLines(string[] lines)
            {
                return lines;
            }

            public CodeEnterPlan PlanEnter(string text, int selectionStart, int selectionEnd)
            {
                return default;
            }

            public void Collect(CodeCompletionRequest request, CodeCompletionCollector collector)
            {
                Provider.Collect(request: request, collector: collector);
            }

            public bool TryGetSignature(string text, int caret, out CodeSignatureHint hint)
            {
                return Provider.TryGetSignature(text: text, caret: caret, hint: out hint);
            }
        }

        private static CodeApiMember Property(string name, string type, string owner, bool unavailable = false)
        {
            return new CodeApiMember(name: name, kind: CodeApiMemberKind.Property, valueType: type, owner: owner,
                unavailable: unavailable);
        }

        private static CodeApiMember Method(string name, string parameters, string returns, string owner,
            bool unavailable = false)
        {
            return new CodeApiMember(name: name, kind: CodeApiMemberKind.Method, parameters: parameters,
                valueType: returns, owner: owner, unavailable: unavailable);
        }

        private static CodeApiMember Event(string name, string parameters, string owner)
        {
            return new CodeApiMember(name: name, kind: CodeApiMemberKind.Event, parameters: parameters, owner: owner);
        }

        private static CodeApiMember Static(string name, CodeApiMemberKind kind, string parameters, string returns,
            string owner, string summary = null)
        {
            return new CodeApiMember(name: name, kind: kind, isStatic: true, parameters: parameters, valueType: returns,
                owner: owner, summary: summary);
        }

        private static void Type(CodeApiCatalog catalog, string name, string baseName, CodeApiTypeKind kind,
            bool creatable = false, bool service = false, bool unavailable = false, params CodeApiMember[] members)
        {
            catalog.AddType(type: new CodeApiType(name: name, kind: kind, baseName: baseName, members: () => members,
                creatable: creatable, service: service, unavailable: unavailable));
        }

        /// <summary>A Roblox-shaped catalog: the classes, datatypes and libraries the cases below touch.</summary>
        internal static CodeApiCatalog BuildCatalog()
        {
            CodeApiCatalog catalog = new();
            catalog.ReceiverTypedMethods.Add(item: "Clone");
            const CodeApiTypeKind cls = CodeApiTypeKind.Class;
            Type(catalog: catalog, name: "Object", baseName: null, kind: cls);
            Type(catalog: catalog, name: "Instance", baseName: "Object", kind: cls,
                members: new[]
                {
                    Property(name: "Name", type: "string", owner: "Instance"),
                    Property(name: "Parent", type: "Instance", owner: "Instance"),
                    Method(name: "FindFirstChild", parameters: "name: string, recursive: boolean = false",
                        returns: "Instance", owner: "Instance"),
                    Method(name: "Clone", parameters: "", returns: "Instance", owner: "Instance"),
                    Method(name: "GetChildren", parameters: "", returns: "{Instance}", owner: "Instance"),
                    Method(name: "GetDebugId", parameters: "", returns: "string", owner: "Instance",
                        unavailable: true),
                    Method(name: "IsA", parameters: "className: string", returns: "boolean", owner: "Instance"),
                    Event(name: "ChildAdded", parameters: "child: Instance", owner: "Instance"),
                    Static(name: "new", kind: CodeApiMemberKind.Constructor, parameters: "className: string, parent: Instance?",
                        returns: "", owner: "Instance", summary: "Returns an Instance of the specified class.")
                });
            Type(catalog: catalog, name: "PVInstance", baseName: "Instance", kind: cls);
            Type(catalog: catalog, name: "Model", baseName: "PVInstance", kind: cls, creatable: true);
            Type(catalog: catalog, name: "Workspace", baseName: "Model", kind: cls, service: true,
                members: new[]
                {
                    Property(name: "Gravity", type: "number", owner: "Workspace"),
                    Property(name: "CurrentCamera", type: "Camera", owner: "Workspace"),
                    Method(name: "Raycast", parameters: "origin: Vector3, direction: Vector3", returns: "RaycastResult",
                        owner: "Workspace"),
                    Property(name: "AirDensity", type: "number", owner: "Workspace", unavailable: true)
                });
            Type(catalog: catalog, name: "Camera", baseName: "PVInstance", kind: cls,
                members: new[] { Property(name: "FieldOfView", type: "number", owner: "Camera") });
            Type(catalog: catalog, name: "BasePart", baseName: "PVInstance", kind: cls,
                members: new[]
                {
                    Property(name: "Position", type: "Vector3", owner: "BasePart"),
                    Property(name: "Anchored", type: "boolean", owner: "BasePart"),
                    Property(name: "Material", type: "Enum.Material", owner: "BasePart"),
                    Property(name: "Color", type: "Color3", owner: "BasePart"),
                    Event(name: "Touched", parameters: "otherPart: BasePart", owner: "BasePart"),
                    Method(name: "GetMass", parameters: "", returns: "number", owner: "BasePart")
                });
            Type(catalog: catalog, name: "Part", baseName: "BasePart", kind: cls, creatable: true,
                members: new[] { Property(name: "Shape", type: "Enum.PartType", owner: "Part") });
            Type(catalog: catalog, name: "Beam", baseName: "Instance", kind: cls, creatable: true, unavailable: true);
            Type(catalog: catalog, name: "ServiceProvider", baseName: "Instance", kind: cls,
                members: new[]
                {
                    Method(name: "GetService", parameters: "className: string", returns: "Instance",
                        owner: "ServiceProvider")
                });
            Type(catalog: catalog, name: "DataModel", baseName: "ServiceProvider", kind: cls,
                members: new[] { Property(name: "Workspace", type: "Workspace", owner: "DataModel") });
            Type(catalog: catalog, name: "Players", baseName: "Instance", kind: cls, service: true,
                members: new[]
                {
                    Property(name: "LocalPlayer", type: "Player", owner: "Players"),
                    Event(name: "PlayerAdded", parameters: "player: Player", owner: "Players")
                });
            Type(catalog: catalog, name: "Player", baseName: "Instance", kind: cls,
                members: new[] { Property(name: "UserId", type: "number", owner: "Player") });
            Type(catalog: catalog, name: "Lighting", baseName: "Instance", kind: cls, service: true);
            Type(catalog: catalog, name: "BadgeService", baseName: "Instance", kind: cls, service: true,
                unavailable: true);
            const CodeApiTypeKind data = CodeApiTypeKind.Datatype;
            Type(catalog: catalog, name: "Vector3", baseName: null, kind: data,
                members: new[]
                {
                    Static(name: "new", kind: CodeApiMemberKind.Constructor, parameters: "x: number = 0, y: number = 0, z: number = 0",
                        returns: "", owner: "Vector3", summary: "Returns a new Vector3."),
                    Static(name: "zero", kind: CodeApiMemberKind.Constant, parameters: null, returns: "Vector3",
                        owner: "Vector3"),
                    Property(name: "X", type: "number", owner: "Vector3"),
                    Property(name: "Magnitude", type: "number", owner: "Vector3"),
                    Method(name: "Lerp", parameters: "goal: Vector3, alpha: number", returns: "Vector3",
                        owner: "Vector3")
                });
            Type(catalog: catalog, name: "CFrame", baseName: null, kind: data,
                members: new[]
                {
                    Static(name: "new", kind: CodeApiMemberKind.Constructor, parameters: "", returns: "",
                        owner: "CFrame"),
                    Static(name: "new", kind: CodeApiMemberKind.Constructor, parameters: "pos: Vector3",
                        returns: "", owner: "CFrame"),
                    Static(name: "new", kind: CodeApiMemberKind.Constructor, parameters: "x: number, y: number, z: number",
                        returns: "", owner: "CFrame"),
                    Property(name: "Position", type: "Vector3", owner: "CFrame")
                });
            Type(catalog: catalog, name: "Color3", baseName: null, kind: data,
                members: new[]
                {
                    Static(name: "fromRGB", kind: CodeApiMemberKind.Constructor,
                        parameters: "red: number = 0, green: number = 0, blue: number = 0", returns: "",
                        owner: "Color3"),
                    Property(name: "R", type: "number", owner: "Color3")
                });
            Type(catalog: catalog, name: "RBXScriptSignal", baseName: null, kind: data,
                members: new[]
                {
                    Method(name: "Connect", parameters: "func: function", returns: "RBXScriptConnection",
                        owner: "RBXScriptSignal"),
                    Method(name: "Wait", parameters: "", returns: "Variant", owner: "RBXScriptSignal")
                });
            Type(catalog: catalog, name: "EnumItem", baseName: null, kind: data,
                members: new[]
                {
                    Property(name: "Name", type: "string", owner: "EnumItem"),
                    Property(name: "Value", type: "number", owner: "EnumItem")
                });
            Type(catalog: catalog, name: "Enum", baseName: null, kind: data,
                members: new[] { Method(name: "GetEnumItems", parameters: "", returns: "{EnumItem}", owner: "Enum") });
            const CodeApiTypeKind lib = CodeApiTypeKind.Library;
            Type(catalog: catalog, name: "string", baseName: null, kind: lib,
                members: new[]
                {
                    Static(name: "format", kind: CodeApiMemberKind.Function, parameters: "formatstring: string, ...: any",
                        returns: "string", owner: "string"),
                    Static(name: "upper", kind: CodeApiMemberKind.Function, parameters: "s: string", returns: "string",
                        owner: "string")
                });
            Type(catalog: catalog, name: "task", baseName: null, kind: lib,
                members: new[]
                {
                    Static(name: "wait", kind: CodeApiMemberKind.Function, parameters: "duration: number = 0",
                        returns: "number", owner: "task"),
                    Static(name: "spawn", kind: CodeApiMemberKind.Function,
                        parameters: "functionOrThread: function | thread, ...: Variant", returns: "thread",
                        owner: "task"),
                    Static(name: "delay", kind: CodeApiMemberKind.Function,
                        parameters: "duration: number, functionOrThread: function | thread, ...: Variant",
                        returns: "thread", owner: "task"),
                    Static(name: "defer", kind: CodeApiMemberKind.Function,
                        parameters: "functionOrThread: function | thread, ...: Variant", returns: "thread",
                        owner: "task")
                });
            catalog.AddGlobal(global: new CodeApiGlobal(name: "print", kind: CodeApiGlobalKind.Function,
                parameters: "params: Tuple", summary: "Prints all provided values to the output."));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "printidentity", kind: CodeApiGlobalKind.Function,
                parameters: "prefix: string", unavailable: true));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "pairs", kind: CodeApiGlobalKind.Function,
                parameters: "t: table"));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "pcall", kind: CodeApiGlobalKind.Function,
                parameters: "func: function, ...: Tuple"));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "game", kind: CodeApiGlobalKind.Value,
                typeName: "DataModel"));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "workspace", kind: CodeApiGlobalKind.Value,
                typeName: "Workspace"));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "Enum", kind: CodeApiGlobalKind.EnumRoot));
            foreach (string table in new[] { "Vector3", "CFrame", "Color3", "Instance", "string", "task" })
                catalog.AddGlobal(global: new CodeApiGlobal(name: table, kind: CodeApiGlobalKind.Table,
                    typeName: table));
            catalog.SetEnums(names: () => new[] { "Material", "PartType" },
                items: name => name == "Material" ? new[] { "Neon", "Plastic", "Wood" } : new[] { "Ball", "Block" });
            catalog.AddStringArgumentRule(rule: new CodeApiStringArgumentRule(ownerType: "ServiceProvider",
                member: "GetService", staticOwner: false, accepts: type => type.IsService,
                kind: CodeCompletionKind.Service, checksArgument: true));
            catalog.AddStringArgumentRule(rule: new CodeApiStringArgumentRule(ownerType: "Instance", member: "new",
                staticOwner: true, accepts: type => type.IsCreatable, checksArgument: true));
            catalog.AddStringArgumentRule(rule: new CodeApiStringArgumentRule(ownerType: "Instance", member: "IsA",
                staticOwner: false, accepts: _ => true, returnsNamedType: false));
            return catalog;
        }

        private static CodeCompletionEngine Engine(CodeSnippetTable snippets = null)
        {
            return new CodeCompletionEngine { Profile = new LuaProfile(catalog: BuildCatalog(), snippets: snippets) };
        }

        private static CodeCompletionResult At(CodeCompletionEngine engine, string textWithCaret, bool explicitMode = false)
        {
            int caret = textWithCaret.IndexOf(value: '|');
            Assert.GreaterOrEqual(arg1: caret, arg2: 0, message: "Mark the caret with '|'.");
            string text = textWithCaret.Remove(startIndex: caret, count: 1);
            return engine.GetCompletions(text: text, caret: caret, explicitMode: explicitMode);
        }

        private static List<string> Labels(CodeCompletionResult result)
        {
            return result.Entries.Select(entry => entry.Label).ToList();
        }

        private static CodeCompletionItem Entry(CodeCompletionResult result, string label)
        {
            CodeCompletionItem entry = result.Entries.FirstOrDefault(item => item.Label == label);
            Assert.IsNotNull(anObject: entry, message: label + " missing from: " + string.Join(separator: ", ",
                values: Labels(result: result)));
            return entry;
        }

        [Test]
        public void TypingPr_ShowsPrintFirst_AndAsYouTypeNeedsOneCharacter()
        {
            CodeCompletionEngine engine = Engine();
            CodeCompletionResult result = At(engine: engine, textWithCaret: "pr|");
            Assert.AreEqual(expected: CodeCompletionContextKind.Identifier, actual: result.Context);
            Assert.AreEqual(expected: "print", actual: result.Entries[index: 0].Label);
            Assert.AreEqual(expected: CodeCompletionKind.Function, actual: result.Entries[index: 0].Kind);
            StringAssert.Contains(expected: "params: Tuple", actual: result.Entries[index: 0].Detail);
            Assert.AreEqual(expected: "Prints all provided values to the output.",
                actual: result.Entries[index: 0].Documentation);
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "p|").HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "|").HasItems,
                message: "Nothing typed opens nothing as you type.");
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "|", explicitMode: true).HasItems,
                message: "Ctrl+Space forces the list.");
        }

        [Test]
        public void Ranking_ExactCaseThenIgnoreCaseThenCamelHumpThenSubsequence_RecencyOnTies()
        {
            CodeApiCatalog catalog = new();
            foreach (string name in new[] { "GetService", "getStuff", "gsub", "goodSize", "GraySquare", "Gs" })
                catalog.AddGlobal(global: new CodeApiGlobal(name: name, kind: CodeApiGlobalKind.Function));
            CodeCompletionEngine engine = new() { Profile = new LuaProfile(catalog: catalog) };
            engine.Options.IncludeKeywords = false;
            List<string> labels = Labels(result: At(engine: engine, textWithCaret: "gs|"));
            Assert.AreEqual(expected: "gsub", actual: labels[index: 0], message: string.Join(separator: ", ", values: labels));
            Assert.AreEqual(expected: "Gs", actual: labels[index: 1], message: "Case-insensitive prefix comes second.");
            CollectionAssert.IsSubsetOf(subset: new[] { "GetService", "GraySquare", "goodSize" }, superset: labels);
            Assert.Less(arg1: labels.IndexOf(item: "GetService"), arg2: labels.IndexOf(item: "getStuff"),
                message: "Camel humps (G-S) rank above a scattered subsequence.");
            Assert.AreEqual(expected: CodeCompletionMatcher.CamelHump,
                actual: CodeCompletionMatcher.Match(candidate: "GetService", query: "gs", gaps: out _));
            Assert.AreEqual(expected: CodeCompletionMatcher.Subsequence,
                actual: CodeCompletionMatcher.Match(candidate: "getStuff", query: "gsf", gaps: out _));
            Assert.AreEqual(expected: CodeCompletionMatcher.NoMatch,
                actual: CodeCompletionMatcher.Match(candidate: "print", query: "x", gaps: out _));

            List<string> before = Labels(result: At(engine: engine, textWithCaret: "G|"));
            Assert.AreEqual(expected: "GetService", actual: before[index: 0], message: "Alphabetical on a tie.");
            engine.NoteAccepted(item: new CodeCompletionItem(label: "GraySquare", kind: CodeCompletionKind.Function));
            List<string> after = Labels(result: At(engine: engine, textWithCaret: "G|"));
            Assert.AreEqual(expected: "GraySquare", actual: after[index: 0], message: "The recent pick wins the tie.");
            Assert.AreEqual(expected: "gsub", actual: Labels(result: At(engine: engine, textWithCaret: "gs|"))[index: 0],
                message: "Recency never lifts a worse match tier.");
        }

        [Test]
        public void Context_NoListInsideStringsCommentsAndNumbers()
        {
            CodeCompletionEngine engine = Engine();
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "local s = \"pr|\"").HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "local s = 'pr|").HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "-- pr|").HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "--[[ block\n pr|").HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "local s = [==[\n pr|").HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "local n = 1.|").HasItems);
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "--[[ closed ]] pr|").HasItems);
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "local s = \"a\\\"b\" pr|").HasItems,
                message: "An escaped quote does not end the string early.");
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "local s = \"x\\\n pr|").HasItems,
                message: "A backslash-newline continues the string on the next line.");
        }

        [Test]
        public void MemberContext_DotListsPropertiesAndEvents_ColonListsMethods()
        {
            CodeCompletionEngine engine = Engine();
            CodeCompletionResult dot = At(engine: engine, textWithCaret: "workspace.|");
            Assert.AreEqual(expected: CodeCompletionContextKind.Member, actual: dot.Context);
            CollectionAssert.IsSubsetOf(subset: new[] { "Gravity", "CurrentCamera", "Name", "Parent", "ChildAdded" },
                superset: Labels(result: dot));
            CollectionAssert.DoesNotContain(collection: Labels(result: dot), actual: "Raycast");
            Assert.AreEqual(expected: CodeCompletionKind.Event, actual: Entry(result: dot, label: "ChildAdded").Kind);
            Assert.IsTrue(condition: Entry(result: dot, label: "AirDensity").IsUnavailable,
                message: "A loud stub is listed and marked, never hidden.");
            CodeCompletionResult colon = At(engine: engine, textWithCaret: "workspace:|");
            Assert.AreEqual(expected: CodeCompletionContextKind.Method, actual: colon.Context);
            CollectionAssert.IsSubsetOf(subset: new[] { "Raycast", "FindFirstChild", "Clone" },
                superset: Labels(result: colon));
            CollectionAssert.DoesNotContain(collection: Labels(result: colon), actual: "Gravity");
            Assert.AreEqual(expected: "(name: string, recursive: boolean = false): Instance",
                actual: Entry(result: colon, label: "FindFirstChild").Detail);
            Assert.IsTrue(condition: Entry(result: colon, label: "GetDebugId").IsUnavailable);
            Assert.AreEqual(expected: CodeCompletionItem.UnavailableNote,
                actual: Entry(result: colon, label: "GetDebugId").Documentation);
            Assert.AreEqual(expected: "FindFirstChild",
                actual: At(engine: engine, textWithCaret: "workspace:ffc|").Entries[index: 0].Label,
                message: "Camel humps work in member lists too.");
        }

        [Test]
        public void ReceiverInference_CoversServicesInstancesDatatypesEventsAndLocals()
        {
            LuaCompletionProvider provider = new LuaProfile(catalog: BuildCatalog()).Provider;
            (string Source, string Expected)[] cases =
            {
                ("workspace.", "Instance:Workspace"),
                ("game.", "Instance:DataModel"),
                ("game:GetService(\"Players\").", "Instance:Players"),
                ("game:GetService('Players').LocalPlayer.", "Instance:Player"),
                ("local players = game:GetService(\"Players\")\nplayers.", "Instance:Players"),
                ("local p = Instance.new(\"Part\")\np.", "Instance:Part"),
                ("local p = Instance.new(\"Part\", workspace)\np.Position.", "Instance:Vector3"),
                ("local c = workspace.CurrentCamera\nc.", "Instance:Camera"),
                ("workspace.Baseplate.", "Instance:Instance"),
                ("game.Players.", "Instance:Players"),
                ("game.Players.LocalPlayer.", "Instance:Player"),
                ("Vector3.", "Table:Vector3"),
                ("Vector3.new(1, 2, 3).", "Instance:Vector3"),
                ("local v = Vector3.new(1, 2, 3)\nv:Lerp(v, 0.5).", "Instance:Vector3"),
                ("CFrame.new(1, 2, 3).Position.", "Instance:Vector3"),
                ("Color3.fromRGB(255, 0, 0).", "Instance:Color3"),
                ("Enum.", "EnumRoot"),
                ("Enum.Material.", "Enum:Material"),
                ("Enum.Material.Plastic.", "EnumItem:Material"),
                ("local p = Instance.new(\"Part\")\np.Material.", "EnumItem:Material"),
                ("local p = Instance.new(\"Part\")\np.Touched:", "Instance:RBXScriptSignal"),
                ("local p = Instance.new(\"Part\")\np.Touched:Connect(function(hit)\n    hit.", "Instance:BasePart"),
                ("game:GetService(\"Players\").PlayerAdded:Connect(function(player)\n    player.", "Instance:Player"),
                ("local p = Instance.new(\"Part\")\np:Clone().", "Instance:Part"),
                ("local cam: Camera = nil\ncam.", "Instance:Camera"),
                ("local s = \"text\"\ns:", "Instance:string"),
                ("string.", "Table:string"),
                ("task.", "Table:task"),
                ("local x = 1 + y\nx.", "Unknown"),
                ("unknownThing.", "Unknown")
            };
            foreach ((string source, string expected) in cases)
                Assert.AreEqual(expected: expected,
                    actual: provider.InferBefore(text: source, caret: source.Length).ToString(), message: source);
        }

        [Test]
        public void ServiceAndClassNameStrings_AreCompletedWithAvailabilityMarked()
        {
            CodeCompletionEngine engine = Engine();
            CodeCompletionResult services = At(engine: engine, textWithCaret: "local s = game:GetService(\"|\")");
            Assert.AreEqual(expected: CodeCompletionContextKind.StringArgument, actual: services.Context);
            CollectionAssert.IsSubsetOf(subset: new[] { "Players", "Workspace", "Lighting", "BadgeService" },
                superset: Labels(result: services));
            CollectionAssert.DoesNotContain(collection: Labels(result: services), actual: "Part");
            Assert.IsTrue(condition: Entry(result: services, label: "BadgeService").IsUnavailable);
            Assert.AreEqual(expected: CodeCompletionKind.Service, actual: Entry(result: services, label: "Players").Kind);
            CodeCompletionResult filtered = At(engine: engine, textWithCaret: "game:GetService('Pl|')");
            Assert.AreEqual(expected: "Players", actual: filtered.Entries[index: 0].Label);
            Assert.AreEqual(expected: "Pl", actual: filtered.Prefix);
            CodeCompletionResult classes = At(engine: engine, textWithCaret: "Instance.new(\"|");
            CollectionAssert.IsSubsetOf(subset: new[] { "Part", "Model", "Beam" }, superset: Labels(result: classes));
            CollectionAssert.DoesNotContain(collection: Labels(result: classes), actual: "Players");
            Assert.IsTrue(condition: Entry(result: classes, label: "Beam").IsUnavailable);
            Assert.IsFalse(condition: Entry(result: classes, label: "Part").IsUnavailable);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "print(\"|\")").HasItems,
                message: "Strings outside a known argument rule stay plain text.");
        }

        [Test]
        public void EnumNamesAndItems_AreCompleted()
        {
            CodeCompletionEngine engine = Engine();
            CollectionAssert.AreEquivalent(expected: new[] { "Material", "PartType" },
                actual: Labels(result: At(engine: engine, textWithCaret: "Enum.|")));
            CollectionAssert.AreEqual(expected: new[] { "Neon", "Plastic", "Wood" },
                actual: Labels(result: At(engine: engine, textWithCaret: "part.Material = Enum.Material.|")));
            CollectionAssert.AreEqual(expected: new[] { "Plastic" },
                actual: Labels(result: At(engine: engine, textWithCaret: "Enum.Material.Pl|")));
            CollectionAssert.IsSubsetOf(subset: new[] { "Name", "Value" },
                superset: Labels(result: At(engine: engine, textWithCaret: "Enum.Material.Plastic.|")));
        }

        [Test]
        public void StandardLibraryAndTaskMembers_AreCompleted()
        {
            CodeCompletionEngine engine = Engine();
            CollectionAssert.AreEquivalent(expected: new[] { "wait", "spawn", "delay", "defer" },
                actual: Labels(result: At(engine: engine, textWithCaret: "task.|")));
            CollectionAssert.AreEquivalent(expected: new[] { "format", "upper" },
                actual: Labels(result: At(engine: engine, textWithCaret: "string.|")));
            CodeCompletionResult methods = At(engine: engine, textWithCaret: "local s = \"a\"\ns:|");
            Assert.AreEqual(expected: "(): string", actual: Entry(result: methods, label: "upper").Detail,
                message: "A string method drops the self parameter.");
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "string:|").HasItems);
        }

        [Test]
        public void DocumentIdentifiersAndFields_AreSuggested()
        {
            CodeCompletionEngine engine = Engine();
            const string source = "local function spawnEnemy(level)\nend\nlocal state = {}\nstate.health = 10\n" +
                                  "state.hunger = 2\nfunction state:reset() end\n";
            CodeCompletionResult words = At(engine: engine, textWithCaret: source + "spa|");
            Assert.AreEqual(expected: "spawnEnemy", actual: words.Entries[index: 0].Label);
            CollectionAssert.DoesNotContain(collection: Labels(result: words), actual: "spa",
                message: "The word being typed is not its own suggestion.");
            CollectionAssert.AreEquivalent(expected: new[] { "health", "hunger" },
                actual: Labels(result: At(engine: engine, textWithCaret: source + "state.h|")));
            Assert.AreEqual(expected: "reset", actual: At(engine: engine, textWithCaret: source + "state:|")
                .Entries[index: 0].Label);
            CollectionAssert.DoesNotContain(collection: Labels(result: At(engine: engine,
                textWithCaret: "-- commentWord\nlocal s = \"stringWord\"\ncom|")), actual: "commentWord");
        }

        [Test]
        public void SignatureHint_TracksTheActiveParameterAndOverloads()
        {
            CodeCompletionEngine engine = Engine();
            Assert.IsTrue(condition: engine.TryGetSignature(text: "workspace:FindFirstChild(\"x\", ",
                caret: "workspace:FindFirstChild(\"x\", ".Length, hint: out CodeSignatureHint hint));
            Assert.AreEqual(expected: "FindFirstChild(name: string, recursive: boolean = false): Instance",
                actual: hint.Label);
            Assert.AreEqual(expected: 1, actual: hint.ActiveParameter);
            Assert.AreEqual(expected: "recursive: boolean = false", actual: hint.ActiveParameterText);
            StringAssert.Contains(expected: "<b><color=#E5C07B>recursive: boolean = false</color></b>",
                actual: hint.ToRichText(emphasisHex: "E5C07B"));

            Assert.IsTrue(condition: engine.TryGetSignature(text: "print(1, 2, 3", caret: 13, hint: out hint));
            Assert.AreEqual(expected: 0, actual: hint.ActiveParameter, message: "A variadic parameter stays active.");
            Assert.IsTrue(condition: engine.TryGetSignature(text: "local v = Vector3.new(1, ", caret: 25,
                hint: out hint));
            Assert.AreEqual(expected: "new(x: number = 0, y: number = 0, z: number = 0): Vector3", actual: hint.Label);
            Assert.AreEqual(expected: 1, actual: hint.ActiveParameter);
            Assert.IsTrue(condition: engine.TryGetSignature(text: "CFrame.new(1, 2, ", caret: 17, hint: out hint));
            Assert.AreEqual(expected: 3, actual: hint.OverloadCount);
            Assert.AreEqual(expected: "new(x: number, y: number, z: number): CFrame", actual: hint.Label);
            Assert.IsTrue(condition: engine.TryGetSignature(text: "task.delay(2, function() print(\"a\") end, ",
                caret: 42, hint: out hint));
            Assert.AreEqual(expected: "delay", actual: hint.Label.Substring(startIndex: 0, length: 5));
            Assert.AreEqual(expected: 2, actual: hint.ActiveParameter, message: "Nested calls are skipped.");
            Assert.IsTrue(condition: engine.TryGetSignature(text: "game:GetService(\"Pl", caret: 19, hint: out hint),
                message: "The hint stays while the caret is inside a string argument.");
            Assert.IsFalse(condition: engine.TryGetSignature(text: "print(1)", caret: 8, hint: out _));
            Assert.IsFalse(condition: engine.TryGetSignature(text: "local function f(a, ", caret: 20, hint: out _),
                message: "A function definition's parameter list is not a call.");
            Assert.IsFalse(condition: engine.TryGetSignature(text: "-- print(", caret: 9, hint: out _));
            engine.Options.SignatureHelp = false;
            Assert.IsFalse(condition: engine.TryGetSignature(text: "print(", caret: 6, hint: out _));
        }

        [Test]
        public void SignatureHint_StaysOutOfFunctionBodiesPassedAsArguments()
        {
            CodeCompletionEngine engine = Engine();
            const string body = "game:GetService(\"Players\").PlayerAdded:Connect(function(player)\n    print(player)\n    ";
            Assert.IsFalse(condition: engine.TryGetSignature(text: body, caret: body.Length, hint: out _),
                message: "The Connect hint must not hang over the handler's body.");
            string inner = body + "print(";
            Assert.IsTrue(condition: engine.TryGetSignature(text: inner, caret: inner.Length, hint: out CodeSignatureHint hint));
            StringAssert.StartsWith(expected: "print(", actual: hint.Label);
            const string after = "task.delay(2, function() local a, b = 1, 2 end, ";
            Assert.IsTrue(condition: engine.TryGetSignature(text: after, caret: after.Length, hint: out hint));
            Assert.AreEqual(expected: 2, actual: hint.ActiveParameter,
                message: "Commas inside the closed body do not count as arguments.");
            const string repeatBody = "pcall(function()\n    repeat\n        x = 1\n    until x\n    ";
            Assert.IsFalse(condition: engine.TryGetSignature(text: repeatBody, caret: repeatBody.Length, hint: out _));
        }

        [Test]
        public void LineBreaksInsideLiterals_AreNotCode()
        {
            LuaCodeHighlighter highlighter = new();
            Assert.IsFalse(condition: highlighter.IsCodeAt(text: "--[[\n(", caret: 5), message: "Block comment.");
            Assert.IsFalse(condition: highlighter.IsCodeAt(text: "local s = [[\n\"", caret: 13), message: "Long string.");
            Assert.IsFalse(condition: highlighter.IsCodeAt(text: "local s = \"a\\\n", caret: 14),
                message: "A continued short string.");
            Assert.IsTrue(condition: highlighter.IsCodeAt(text: "--[[ ]]\n(", caret: 8));
            CodeCompletionEngine engine = Engine();
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "--[[\n|", explicitMode: true).HasItems);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "local s = [[\n|", explicitMode: true).HasItems);
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "-- note\n|", explicitMode: true).HasItems);
        }

        [Test]
        public void LuauSoftKeywords_AreKeywordsOnlyInTheirStatementShape()
        {
            List<LuaLexToken> tokens = LuaCodeLexer.Lex(text: "type Point = number\nexport type T = {}\nlocal k = type(x)\n" +
                                                              "e.type = 1\nfor i = 1, 2 do continue end\ncontinue = 3");
            string source = "type Point = number\nexport type T = {}\nlocal k = type(x)\ne.type = 1\n" +
                            "for i = 1, 2 do continue end\ncontinue = 3";
            List<string> keywords = tokens.Where(token => token.Kind == LuaLexKind.Keyword)
                .Select(token => source.Substring(startIndex: token.Start, length: token.Length)).ToList();
            CollectionAssert.AreEqual(
                expected: new[] { "type", "export", "type", "local", "for", "do", "continue", "end" }, actual: keywords);
            CodeApiCatalog catalog = BuildCatalog();
            catalog.AddGlobal(global: new CodeApiGlobal(name: "type", kind: CodeApiGlobalKind.Function,
                parameters: "value: any", returnType: "string"));
            CodeCompletionEngine engine = new() { Profile = new LuaProfile(catalog: catalog) };
            Assert.IsTrue(condition: engine.TryGetSignature(text: "if type(", caret: 8, hint: out CodeSignatureHint hint),
                message: "type(...) is the builtin call, so it gets its hint.");
            Assert.AreEqual(expected: "type(value: any): string", actual: hint.Label);
            CollectionAssert.Contains(collection: Labels(result: At(engine: engine,
                textWithCaret: "local e = {}\ne.type = 1\ne.ty|")), actual: "type");
        }

        [Test]
        public void TypeAnnotation_OffersTypeNames()
        {
            CodeCompletionEngine engine = Engine();
            CodeCompletionResult result = At(engine: engine, textWithCaret: "local cam: Ca|");
            Assert.AreEqual(expected: CodeCompletionContextKind.TypeName, actual: result.Context);
            CollectionAssert.Contains(collection: Labels(result: result), actual: "Camera");
            CollectionAssert.Contains(collection: Labels(result: At(engine: engine, textWithCaret: "local n: num|")),
                actual: "number");
            Assert.AreEqual(expected: CodeCompletionContextKind.Method,
                actual: At(engine: engine, textWithCaret: "workspace:|").Context);
        }

        [Test]
        public void CatalogEditedInPlace_AndInvalidatedDocument_RefreshTheirRows()
        {
            CodeApiCatalog catalog = BuildCatalog();
            LuaProfile profile = new(catalog: catalog);
            CodeCompletionEngine engine = new() { Profile = profile };
            const string source = "local spawnEnemy = 1\nsp";
            Assert.IsFalse(condition: engine.GetCompletions(text: source, caret: source.Length).Items.Contains(value: "spawnPoint"));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "spawnPoint", kind: CodeApiGlobalKind.Function));
            Assert.IsTrue(condition: engine.GetCompletions(text: source, caret: source.Length).Items.Contains(value: "spawnPoint"),
                message: "A global added to the catalog in place shows from the next request.");
            profile.Provider.Document.Invalidate();
            Assert.IsTrue(condition: engine.GetCompletions(text: source, caret: source.Length).Items.Contains(value: "spawnEnemy"),
                message: "An invalidated document is rebuilt before its words are read.");
        }

        [Test]
        public void Snippets_ExpandWithIndentAndSelectTheFirstPlaceholder()
        {
            string expanded = CodeSnippetExpansion.Expand(body: "for ${1:i} = 1, ${2:n} do\n\t$0\nend", indent: "    ",
                caretOffset: out int caret, selectionLength: out int selection);
            Assert.AreEqual(expected: "for i = 1, n do\n        \n    end", actual: expanded);
            Assert.AreEqual(expected: 4, actual: caret);
            Assert.AreEqual(expected: 1, actual: selection);
            string service = CodeSnippetExpansion.Expand(body: "game:GetService(\"$1\")", indent: "",
                caretOffset: out caret, selectionLength: out selection);
            Assert.AreEqual(expected: "game:GetService(\"\")", actual: service);
            Assert.AreEqual(expected: 17, actual: caret);
            Assert.AreEqual(expected: 0, actual: selection);
            Assert.AreEqual(expected: "cost $1", actual: CodeSnippetExpansion.Expand(body: "cost \\$1", indent: "",
                caretOffset: out caret, selectionLength: out _), message: "An escaped dollar is literal text.");
            Assert.AreEqual(expected: -1, actual: caret);

            CodeSnippetTable table = new(snippets: new[]
                { new CodeSnippet(prefix: "fori", body: "for ${1:i} = 1, ${2:n} do\n\t$0\nend") });
            CodeCompletionEngine engine = Engine(snippets: table);
            CodeCompletionItem fori = Entry(result: At(engine: engine, textWithCaret: "    fori|"), label: "fori");
            Assert.AreEqual(expected: CodeCompletionKind.Snippet, actual: fori.Kind);
            Assert.AreEqual(expected: "for i = 1, n do\n        \n    end", actual: fori.InsertText);
            Assert.AreEqual(expected: "for i = 1, n do end", actual: fori.Detail);
            Assert.AreEqual(expected: 4, actual: fori.CaretOffset);
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "fori|").PrefixIsCompleteWord,
                message: "Enter accepts a snippet whose trigger is typed in full.");
        }

        [Test]
        public void SnippetTable_IsEditableAtRuntime_OffOnOff()
        {
            CodeSnippetTable table = new();
            CodeCompletionEngine engine = Engine(snippets: table);
            Assert.IsFalse(condition: Labels(result: At(engine: engine, textWithCaret: "touch|")).Contains(item: "touched"));
            table.Add(snippet: new CodeSnippet(prefix: "touched", body: "${1:part}.Touched:Connect(function(${2:hit})\n\t$0\nend)"));
            Assert.IsTrue(condition: Labels(result: At(engine: engine, textWithCaret: "touch|")).Contains(item: "touched"));
            Assert.IsTrue(condition: table.Remove(prefix: "touched"));
            Assert.IsFalse(condition: Labels(result: At(engine: engine, textWithCaret: "touch|")).Contains(item: "touched"));
        }

        [Test]
        public void Options_AreReadPerRequest_OffOnOff()
        {
            CodeCompletionEngine engine = Engine();
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "pr|").HasItems);
            engine.Options.Enabled = false;
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "pr|", explicitMode: true).HasItems);
            engine.Options.Enabled = true;
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "pr|").HasItems);

            engine.Options.AsYouType = false;
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "pr|").HasItems, message: "Manual mode.");
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "pr|", explicitMode: true).HasItems);
            engine.Options.AsYouType = true;
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "pr|").HasItems);

            engine.Options.MinimumPrefixLength = 3;
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "pr|").HasItems);
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "pri|").HasItems);
            engine.Options.MinimumPrefixLength = 1;

            engine.Options.IncludeApi = false;
            Assert.IsFalse(condition: Labels(result: At(engine: engine, textWithCaret: "pr|")).Contains(item: "print"));
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "workspace.|").HasItems);
            engine.Options.IncludeApi = true;
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "workspace.|").HasItems);

            engine.Options.IncludeKeywords = false;
            Assert.IsFalse(condition: Labels(result: At(engine: engine, textWithCaret: "loc|")).Contains(item: "local"));
            engine.Options.IncludeKeywords = true;
            Assert.IsTrue(condition: Labels(result: At(engine: engine, textWithCaret: "loc|")).Contains(item: "local"));

            const string source = "local spawnEnemy = 1\nspa|";
            engine.Options.IncludeDocumentWords = false;
            Assert.IsFalse(condition: Labels(result: At(engine: engine, textWithCaret: source)).Contains(item: "spawnEnemy"));
            engine.Options.IncludeDocumentWords = true;
            Assert.IsTrue(condition: Labels(result: At(engine: engine, textWithCaret: source)).Contains(item: "spawnEnemy"));

            engine.Options.ShowUnavailableApi = false;
            Assert.IsFalse(condition: Labels(result: At(engine: engine, textWithCaret: "workspace.|")).Contains(item: "AirDensity"));
            engine.Options.ShowUnavailableApi = true;
            Assert.IsTrue(condition: Labels(result: At(engine: engine, textWithCaret: "workspace.|")).Contains(item: "AirDensity"));

            engine.Options = new CodeCompletionOptions { MaxItems = 2 };
            Assert.AreEqual(expected: 2, actual: At(engine: engine, textWithCaret: "workspace.|").Entries.Count);
            engine.Options = null;
            Assert.AreEqual(expected: CodeCompletionOptions.DefaultMaxItems, actual: engine.Options.MaxItems);
        }

        [Test]
        public void CatalogIsReplaceableAtRuntime_AndAProviderlessProfileKeepsWordCompletion()
        {
            LuaProfile profile = new(catalog: BuildCatalog());
            CodeCompletionEngine engine = new() { Profile = profile };
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "workspace.|").HasItems);
            profile.Provider.Catalog = null;
            Assert.IsFalse(condition: At(engine: engine, textWithCaret: "workspace.|").HasItems);
            Assert.IsTrue(condition: Labels(result: At(engine: engine, textWithCaret: "loc|")).Contains(item: "local"));
            profile.Provider.Catalog = BuildCatalog();
            Assert.IsTrue(condition: At(engine: engine, textWithCaret: "workspace.|").HasItems);
        }

        [Test]
        public void Highlighter_ColorsKeywordsStringsEscapesNumbersCommentsAndGlobals()
        {
            LuaCodeHighlighter highlighter = new();
            highlighter.SetGlobals(names: new[] { "workspace", "math", "Vector3" });
            IReadOnlyList<string> lines = highlighter.HighlightDocument(text:
                "local s = \"a\\n\\\"b\" -- note\n" +
                "local n = 0x1F + 1.5e3\n" +
                "--[==[ block\nstill ]==] local x = math.pi\n" +
                "local t = [[long\nstring]] print(workspace, Vector3.new(1))\n" +
                "if type(x) == 'number' then end");
            StringAssert.Contains(expected: "<color=#61AFEF>local</color>", actual: lines[index: 0]);
            StringAssert.Contains(expected: "<color=#98C379>\"a</color><color=#56B6C2>\\n</color>", actual: lines[index: 0]);
            StringAssert.Contains(expected: "<color=#56B6C2>\\\"</color><color=#98C379>b\"</color>", actual: lines[index: 0]);
            StringAssert.Contains(expected: "<color=#8A929E>-- note</color>", actual: lines[index: 0]);
            StringAssert.Contains(expected: "<color=#D19A66>0x1F</color>", actual: lines[index: 1]);
            StringAssert.Contains(expected: "<color=#D19A66>1.5e3</color>", actual: lines[index: 1]);
            Assert.AreEqual(expected: "<color=#8A929E>--[==[ block</color>", actual: lines[index: 2]);
            StringAssert.StartsWith(expected: "<color=#8A929E>still ]==]</color>", actual: lines[index: 3]);
            StringAssert.Contains(expected: "<color=#56B6C2>math</color>", actual: lines[index: 3]);
            Assert.IsFalse(condition: lines[index: 3].Contains(value: "<color=#56B6C2>pi</color>"),
                message: "A member name is not a global.");
            Assert.AreEqual(expected: "<color=#61AFEF>local</color> t = <color=#98C379>[[long</color>",
                actual: lines[index: 4]);
            StringAssert.Contains(expected: "<color=#E5C07B>print</color>", actual: lines[index: 5]);
            StringAssert.Contains(expected: "<color=#56B6C2>workspace</color>", actual: lines[index: 5]);
            StringAssert.Contains(expected: "<color=#E5C07B>new</color>", actual: lines[index: 5]);
            StringAssert.Contains(expected: "<color=#E5C07B>type</color>", actual: lines[index: 6],
                message: "type(...) is the builtin call, not the Luau keyword.");
            StringAssert.Contains(expected: "<color=#61AFEF>then</color>", actual: lines[index: 6]);
            Assert.AreEqual(expected: "<color=#98C379>\"<​color=red>\"</color>",
                actual: highlighter.HighlightDocument(text: "\"<color=red>\"")[index: 0],
                message: "Source markup can never form a rich-text tag.");
        }

        [Test]
        public void Highlighter_RelexesOnlyChangedLinesUntilTheStateSettles()
        {
            StringBuilder builder = new();
            for (int line = 0; line < 400; line++) builder.Append(value: "local value").Append(value: line).Append(value: " = ").Append(value: line).Append(value: '\n');
            string text = builder.ToString();
            LuaCodeHighlighter highlighter = new();
            highlighter.Update(text: text);
            Assert.AreEqual(expected: 401, actual: highlighter.LastRelexedLines);
            string typed = text.Insert(startIndex: text.IndexOf(value: "value200", comparisonType: StringComparison.Ordinal), value: "x");
            highlighter.Update(text: typed);
            Assert.AreEqual(expected: 1, actual: highlighter.LastRelexedLines, message: "One edited line, one lexed line.");
            string inserted = typed.Insert(startIndex: typed.IndexOf(value: "local value300", comparisonType: StringComparison.Ordinal),
                value: "print(1)\n");
            highlighter.Update(text: inserted);
            Assert.AreEqual(expected: 1, actual: highlighter.LastRelexedLines, message: "An inserted line shifts the rest.");
            string opened = inserted.Insert(startIndex: inserted.IndexOf(value: "local value100", comparisonType: StringComparison.Ordinal),
                value: "--[[ ");
            highlighter.Update(text: opened);
            Assert.GreaterOrEqual(arg1: highlighter.LastRelexedLines, arg2: 300,
                message: "An open block comment recolours the rest.");
            StringAssert.StartsWith(expected: "<color=#8A929E>", actual: highlighter.HighlightDocument(text: opened)[index: 350]);
            string closed = opened.Insert(startIndex: opened.IndexOf(value: "local value102", comparisonType: StringComparison.Ordinal),
                value: "]] ");
            highlighter.Update(text: closed);
            Assert.GreaterOrEqual(arg1: highlighter.LastRelexedLines, arg2: 298);
            IReadOnlyList<string> incremental = highlighter.HighlightDocument(text: closed);
            LuaCodeHighlighter fresh = new();
            CollectionAssert.AreEqual(expected: fresh.HighlightDocument(text: closed), actual: incremental,
                message: "Incremental markup equals a fresh highlight of the same text.");
            CollectionAssert.AreEqual(expected: fresh.HighlightDocument(text: closed),
                actual: highlighter.HighlightLines(lines: closed.Split(separator: '\n')));
            highlighter.Update(text: closed);
            Assert.AreEqual(expected: 0, actual: highlighter.LastRelexedLines);
        }

        [Test]
        public void Highlighter_RandomEditsMatchAFreshHighlightAndIndex()
        {
            Random random = new(Seed: 20261118);
            const string alphabet = "ab x=\n\n[[]]--\"'\\.:(){}1";
            string text = "local a = [[x\ny]] -- c\nb.c = \"q\\\"\" a:d()\n--[==[ z\n]==] e";
            LuaCodeHighlighter incremental = new();
            for (int step = 0; step < 400; step++)
            {
                int at = random.Next(maxValue: text.Length + 1);
                if (text.Length > 0 && random.Next(maxValue: 3) == 0)
                    text = text.Remove(startIndex: Math.Min(val1: at, val2: text.Length - 1),
                        count: Math.Min(val1: 1 + random.Next(maxValue: 4), val2: text.Length - Math.Min(val1: at, val2: text.Length - 1)));
                else
                    text = text.Insert(startIndex: at, value: alphabet.Substring(startIndex: random.Next(maxValue: alphabet.Length), length: 1) +
                                                     (random.Next(maxValue: 4) == 0 ? "\n" : ""));
                LuaCodeHighlighter fresh = new();
                CollectionAssert.AreEqual(expected: fresh.HighlightDocument(text: text),
                    actual: incremental.HighlightDocument(text: text), message: "step " + step + ": " + text);
                CollectionAssert.AreEquivalent(expected: fresh.WordCounts, actual: incremental.WordCounts,
                    message: "step " + step);
            }
        }

        [Test]
        public void Highlighter_DocumentIndexFollowsEdits()
        {
            LuaCodeHighlighter highlighter = new();
            highlighter.Update(text: "local alpha = 1\nalpha.speed = 2\n");
            Assert.AreEqual(expected: 2, actual: highlighter.WordCounts[key: "alpha"]);
            Assert.AreEqual(expected: 1, actual: highlighter.FieldsOf(receiver: "alpha", method: false)[key: "speed"]);
            highlighter.Update(text: "local beta = 1\n");
            Assert.IsFalse(condition: highlighter.WordCounts.ContainsKey(key: "alpha"));
            Assert.AreEqual(expected: 0, actual: highlighter.FieldsOf(receiver: "alpha", method: false).Count);
            Assert.IsTrue(condition: highlighter.IsCodeAt(text: "x = \"ab\" y", caret: 10));
            Assert.IsFalse(condition: highlighter.IsCodeAt(text: "x = \"ab\" y", caret: 6));
            Assert.IsFalse(condition: highlighter.IsCodeAt(text: "x = 1 -- c", caret: 10));
        }

        [Test]
        public void PerKeystrokeWork_OnA3000LineMod_StaysWithinTheBudget()
        {
            StringBuilder builder = new();
            string[] templates =
            {
                "local part{0} = Instance.new(\"Part\")",
                "part{0}.Position = Vector3.new({0}, 2, 3) -- place it",
                "part{0}.Touched:Connect(function(hit) print(\"touched\", hit.Name) end)",
                "local label{0} = string.format(\"%d items\", {0})",
                "if part{0}.Anchored then task.wait(0.1) end"
            };
            for (int line = 0; line < 3000; line++)
                builder.AppendFormat(format: templates[line % templates.Length], arg0: line).Append(value: '\n');
            string text = builder.ToString();
            LuaProfile profile = new(catalog: BuildCatalog());
            CodeCompletionEngine engine = new() { Profile = profile };
            LuaCodeHighlighter highlighter = profile.Provider.Document;
            highlighter.HighlightDocument(text: text);
            int caret = text.IndexOf(value: "local label1503", comparisonType: StringComparison.Ordinal);
            const string typed = "workspace.Gra";
            List<double> highlightMs = new();
            List<double> completionMs = new();
            List<double> signatureMs = new();
            List<double> totalMs = new();
            int maximumRelexed = 0;
            // WHY: "part12" on a fresh line matches 3000 identifiers of the file (part0..part2999) as a prefix: the
            // worst case for document words; "workspace.Gra" walks identifier, member and filtered member contexts.
            string[] sequences = { typed, "part12" };
            for (int round = 0; round < 4; round++)
                foreach (string sequence in sequences)
                {
                    string current = sequence == typed ? text : text.Insert(startIndex: caret, value: "\n");
                    for (int index = 0; index < sequence.Length; index++)
                    {
                        current = current.Insert(startIndex: caret + index, value: sequence[index: index].ToString());
                        Stopwatch watch = Stopwatch.StartNew();
                        highlighter.HighlightDocument(text: current);
                        double highlight = watch.Elapsed.TotalMilliseconds;
                        maximumRelexed = Math.Max(val1: maximumRelexed, val2: highlighter.LastRelexedLines);
                        watch.Restart();
                        CodeCompletionResult result = engine.GetCompletions(text: current, caret: caret + index + 1);
                        double completion = watch.Elapsed.TotalMilliseconds;
                        watch.Restart();
                        engine.TryGetSignature(text: current, caret: caret + index + 1, hint: out _);
                        double signature = watch.Elapsed.TotalMilliseconds;
                        Assert.LessOrEqual(arg1: result.Entries.Count, arg2: engine.Options.MaxItems);
                        if (round == 0) continue;
                        highlightMs.Add(item: highlight);
                        completionMs.Add(item: completion);
                        signatureMs.Add(item: signature);
                        totalMs.Add(item: highlight + completion + signature);
                    }
                }

            Assert.AreEqual(expected: "Gravity",
                actual: engine.GetCompletions(text: text.Insert(startIndex: caret, value: typed), caret: caret + typed.Length)
                    .Entries[index: 0].Label);
            double median = Median(values: totalMs);
            TestContext.WriteLine(value: "3000-line mod (" + text.Length + " chars), per keystroke medians: highlight " +
                                         Median(values: highlightMs).ToString(format: "0.000") + " ms, completion " +
                                         Median(values: completionMs).ToString(format: "0.000") + " ms, signature " +
                                         Median(values: signatureMs).ToString(format: "0.000") + " ms, total " +
                                         median.ToString(format: "0.000") + " ms (worst " +
                                         totalMs.Max().ToString(format: "0.000") + " ms); lines relexed <= " +
                                         maximumRelexed);
            Assert.LessOrEqual(arg1: maximumRelexed, arg2: 2, message: "Typing inside one line relexes that line only.");
            // WHY: the budget is about 2 ms on desktop; the bound is looser so a slow CI machine does not flake, while
            // a return to whole-document work per keystroke (tens of ms at this size) still fails.
            Assert.Less(arg1: median, arg2: 6.0);
        }

        private static double Median(List<double> values)
        {
            List<double> sorted = new(collection: values);
            sorted.Sort();
            return sorted[index: sorted.Count / 2];
        }
    }
}
