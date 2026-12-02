using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.CodeEditing;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The static Lua API check: what it reports (stub classes, services, members, globals, enum typos), what it must
    /// stay silent about (strings, comments, receivers it cannot type), its settings and its cost.
    /// </summary>
    public sealed class LuaApiAvailabilityCheckEditModeTests
    {
        private static CodeApiCatalog Catalog()
        {
            CodeApiCatalog catalog = CodeEditorCompletionEditModeTests.BuildCatalog();
            catalog.AddType(type: new CodeApiType(name: "buffer", kind: CodeApiTypeKind.Library, members: () => new[]
            {
                new CodeApiMember(name: "create", kind: CodeApiMemberKind.Function, isStatic: true,
                    parameters: "size: number", unavailable: true, owner: "buffer")
            }, unavailable: true));
            catalog.AddGlobal(global: new CodeApiGlobal(name: "buffer", kind: CodeApiGlobalKind.Table, typeName: "buffer",
                unavailable: true));
            return catalog;
        }

        private static List<string> Found(CodeApiCheckResult result)
        {
            return result.Issues.Select(issue => issue.Kind + " " + issue.Identity + " @" + issue.Line + ":" + issue.Column)
                .ToList();
        }

        [Test]
        public async Task PacedCheckerReusesItsScannerWithTheCurrentCatalogAndOptions()
        {
            ILuaApiAvailabilityCheck check = new LuaApiAvailabilityChecker(catalog: Catalog());
            LuaApiCheckRequest request = new(memberRefusal: null, maxIssues: 24);
            CodeApiCheckResult first = await check.CheckAsync(source: "return buffer", request: request,
                nextSlice: static _ => default, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 1, actual: first.TotalCount);

            check.Options.Enabled = false;
            CodeApiCheckResult disabled = await check.CheckAsync(source: "return buffer", request: request,
                nextSlice: static _ => default, cancellationToken: CancellationToken.None);
            Assert.AreSame(expected: CodeApiCheckResult.Empty, actual: disabled);

            check.Options.Enabled = true;
            ((LuaApiAvailabilityChecker)check).Catalog = CodeEditorCompletionEditModeTests.BuildCatalog();
            CodeApiCheckResult changed = await check.CheckAsync(source: "return buffer", request: request,
                nextSlice: static _ => default, cancellationToken: CancellationToken.None);
            Assert.AreSame(expected: CodeApiCheckResult.Empty, actual: changed);
            Assert.AreEqual(expected: 1, actual: first.Issues.Count);
        }

        [Test]
        public void ReusedBuffersKeepEarlierFindingsAndSourcePositions()
        {
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            CodeApiCheckResult first = check.Check(source: "--[[\r\nbuffer\r\n]]\r\nlocal b = buffer\r\n");
            CodeApiCheckResult clean = check.Check(source: "local buffer = {}\nreturn buffer");
            CodeApiCheckResult later = check.Check(source: "return buffer");

            Assert.AreSame(expected: CodeApiCheckResult.Empty, actual: clean);
            CollectionAssert.AreEqual(expected: new[] { "NotImplemented buffer @4:11" }, actual: Found(result: first));
            CollectionAssert.AreEqual(expected: new[] { "NotImplemented buffer @1:8" }, actual: Found(result: later));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task StartupCheckYieldsAcrossLargeSourcesAndStopsRetainingRowsAtTheLimit(bool singleLine)
        {
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            StringBuilder source = new();
            for (int index = 0; index < 5000; index++)
                source.Append(value: singleLine ? "print(buffer);" : "print(buffer)\n");
            int yields = 0;
            CodeApiCheckResult result = await check.CheckAsync(source: source.ToString(),
                request: new LuaApiCheckRequest(memberRefusal: null, maxIssues: 24), nextSlice: _ =>
                {
                    yields++;
                    return default;
                }, cancellationToken: CancellationToken.None);

            Assert.Greater(arg1: yields, arg2: 0);
            Assert.AreEqual(expected: 5000, actual: result.TotalCount);
            int retained = singleLine ? 1 : 24;
            Assert.AreEqual(expected: retained, actual: result.Issues.Count);
            Assert.AreEqual(expected: retained, actual: result.Issues[retained - 1].Line);
        }

        [Test]
        public void EveryReportedKind_HasItsIdentityLineAndColumn()
        {
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            const string source = "local beam = Instance.new(\"Beam\")\n" +
                                  "local badges = game:GetService(\"BadgeService\")\n" +
                                  "local nope = game:GetService(\"NoSuchService\")\n" +
                                  "local wrong = Instance.new(\"Workspace\")\n" +
                                  "local density = workspace.AirDensity\n" +
                                  "local part = Instance.new(\"Part\")\n" +
                                  "print(part:GetDebugId())\n" +
                                  "printidentity(\"x\")\n" +
                                  "local a = Enum.Materail\n" +
                                  "local b = Enum.Material.Plastik\n" +
                                  "local c = buffer.create(4)\n";
            CollectionAssert.AreEqual(expected: new[]
            {
                "NotImplemented Beam @1:27",
                "NotImplemented BadgeService @2:32",
                "UnknownService NoSuchService @3:30",
                "UnknownClass Workspace @4:28",
                "NotImplemented Workspace.AirDensity @5:27",
                "NotImplemented Part:GetDebugId @7:12",
                "NotImplemented printidentity @8:1",
                "UnknownEnum Enum.Materail @9:16",
                "UnknownEnumItem Enum.Material.Plastik @10:25",
                "NotImplemented buffer @11:11"
            }, actual: Found(result: check.Check(source: source)));
        }

        [Test]
        public void StringsCommentsAndWorkingApi_AreSilent()
        {
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            const string source = "-- Instance.new(\"Beam\") and workspace.AirDensity\n" +
                                  "--[[ printidentity()\n game:GetService(\"BadgeService\") ]]\n" +
                                  "local s = \"workspace.AirDensity printidentity buffer\"\n" +
                                  "local long = [[Enum.Materail]]\n" +
                                  "local p = Instance.new(\"Part\")\n" +
                                  "p.Anchored = true\n" +
                                  "p.Position = Vector3.new(1, 2, 3)\n" +
                                  "p.Material = Enum.Material.Plastic\n" +
                                  "workspace.Gravity = 10\n" +
                                  "game:GetService(\"Players\").PlayerAdded:Connect(function(player) print(player.UserId) end)\n";
            CodeApiCheckResult result = check.Check(source: source);
            Assert.IsFalse(condition: result.HasIssues, message: string.Join(separator: "; ", values: Found(result: result)));
        }

        [Test]
        public void ReceiversTheInferenceIsNotSureAbout_AreSilent()
        {
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            string[] silent =
            {
                "local t = getSomething()\nprint(t.AirDensity)",
                "local function f(part) return part:GetDebugId() end",
                "local a = Instance.new(\"Part\")\na = makeThing()\nprint(a:GetDebugId())",
                "for _, child in ipairs(list) do child:GetDebugId() end",
                "local workspace = {}\nprint(workspace.AirDensity)",
                "local x, y = Instance.new(\"Part\"), 1\nprint(x:GetDebugId())",
                "local q = Instance.new(\"Part\")\nq.Unknownish = 1\nprint(q.SomeChild)"
            };
            foreach (string source in silent)
                Assert.IsFalse(condition: check.Check(source: source).HasIssues, message: source);
            CodeApiCheckResult handler = check.Check(
                source: "workspace.ChildAdded:Connect(function(child)\n    print(child:GetDebugId())\nend)");
            CollectionAssert.AreEqual(expected: new[] { "NotImplemented Instance:GetDebugId @2:17" },
                actual: Found(result: handler), message: "A handler parameter typed by its event is sure.");
            CodeApiCheckResult agreed = check.Check(source:
                "local function a() local p = Instance.new(\"Part\") return p end\n" +
                "local function b() local p = Instance.new(\"Part\") p:GetDebugId() end");
            Assert.AreEqual(expected: 1, actual: agreed.TotalCount, message: "Two assignments that agree keep the type.");
        }

        [Test]
        public void ApiThatBecomesReal_StopsBeingReportedWhenTheCatalogChanges()
        {
            CodeApiCatalog catalog = Catalog();
            LuaApiAvailabilityChecker check = new(catalog: catalog);
            const string source = "local d = workspace.AirDensity\n";
            Assert.AreEqual(expected: 1, actual: check.Check(source: source).TotalCount);
            int version = catalog.Version;
            catalog.AddType(type: new CodeApiType(name: "Workspace", kind: CodeApiTypeKind.Class, baseName: "Model",
                members: () => new[]
                {
                    new CodeApiMember(name: "AirDensity", kind: CodeApiMemberKind.Property, valueType: "number",
                        owner: "Workspace")
                }, service: true));
            Assert.Greater(arg1: catalog.Version, arg2: version);
            Assert.IsFalse(condition: check.Check(source: source).HasIssues);
        }

        [Test]
        public void Settings_EnabledMaxIssuesAndDeprecated_OffOnOff()
        {
            CodeApiCatalog catalog = Catalog();
            catalog.AddType(type: new CodeApiType(name: "Folder", kind: CodeApiTypeKind.Class, baseName: "Instance",
                members: () => new[]
                {
                    new CodeApiMember(name: "oldName", kind: CodeApiMemberKind.Property, valueType: "string",
                        deprecated: true, owner: "Folder")
                }, creatable: true));
            CodeApiCheckOptions options = new();
            LuaApiAvailabilityChecker check = new(catalog: catalog, options: options);
            const string source = "printidentity()\nprintidentity()\nprintidentity()\nlocal f = Instance.new(\"Folder\")\n" +
                                  "print(f.oldName)\n";
            Assert.AreEqual(expected: 3, actual: check.Check(source: source).TotalCount);
            options.Enabled = false;
            Assert.IsFalse(condition: check.Check(source: source).HasIssues);
            options.Enabled = true;
            options.MaxIssues = 2;
            CodeApiCheckResult capped = check.Check(source: source);
            Assert.AreEqual(expected: 2, actual: capped.Issues.Count);
            Assert.AreEqual(expected: 3, actual: capped.TotalCount);
            StringAssert.EndsWith(expected: "; and 1 more.", actual: capped.Describe());
            options.MaxIssues = CodeApiCheckOptions.DefaultMaxIssues;
            options.ReportDeprecated = true;
            CollectionAssert.Contains(collection: Found(result: check.Check(source: source)), actual: "Deprecated Folder.oldName @5:9");
            options.ReportDeprecated = false;
            Assert.AreEqual(expected: 3, actual: check.Check(source: source).TotalCount);
        }

        [Test]
        public void Marks_UnderlineTheirTokenUntilTheLineChanges()
        {
            LuaCodeHighlighter highlighter = new();
            const string text = "local a = 1\nlocal beam = Instance.new(\"Beam\")\n";
            highlighter.SetMarks(text: text, marks: new[] { (2, 27) });
            StringAssert.Contains(expected: "<u><color=#98C379>\"Beam\"</color></u>",
                actual: highlighter.HighlightDocument(text: text)[index: 1]);
            Assert.IsFalse(condition: highlighter.HighlightDocument(text: text)[index: 0].Contains(value: "<u>"));
            string edited = text.Replace(oldValue: "beam", newValue: "ray");
            Assert.IsFalse(condition: highlighter.HighlightDocument(text: edited)[index: 1].Contains(value: "<u>"),
                message: "An edited line drops its stale mark.");
            highlighter.SetMarks(text: edited, marks: Array.Empty<(int, int)>());
            Assert.AreEqual(expected: 0, actual: highlighter.MarkedLineCount);
        }

        [Test]
        public void Describe_GroupsByIdentityInAShortSentence()
        {
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            string text = check.Check(source: "local b = Instance.new(\"Beam\")\nlocal c = Instance.new(\"Beam\")\n" +
                                              "local d = workspace.AirDensity\nlocal e = Enum.Material.Plastik\n")
                .Describe();
            Assert.AreEqual(expected: "uses API not available here: Beam (lines 1, 2), Workspace.AirDensity (line 3); it " +
                                      "raises NOT_IMPLEMENTED when reached; unknown names: Enum.Material.Plastik (line 4, " +
                                      "no such enum item).", actual: text);
            Assert.AreEqual(expected: "", actual: CodeApiCheckResult.Empty.Describe());
        }

        [Test]
        public void TheCheckOnA3000LineMod_CostsAFewMilliseconds()
        {
            StringBuilder builder = new();
            string[] templates =
            {
                "local part{0} = Instance.new(\"Part\")",
                "part{0}.Position = Vector3.new({0}, 2, 3) -- place it",
                "part{0}.ChildAdded:Connect(function(child) print(\"added\", child.Name) end)",
                "local label{0} = string.format(\"%d items\", {0})",
                "if part{0}.Anchored then task.wait(0.1) end"
            };
            for (int line = 0; line < 3000; line++)
                builder.AppendFormat(format: templates[line % templates.Length], arg0: line).Append(value: '\n');
            builder.Append(value: "local beam = Instance.new(\"Beam\")\n");
            string source = builder.ToString();
            LuaApiAvailabilityChecker check = new(catalog: Catalog());
            CodeApiCheckResult result = check.Check(source: source);
            CollectionAssert.AreEqual(expected: new[] { "NotImplemented Beam @3001:27" }, actual: Found(result: result));
            List<double> times = new();
            for (int round = 0; round < 5; round++)
            {
                string edited = source + "-- " + round;
                Stopwatch watch = Stopwatch.StartNew();
                check.Check(source: edited);
                times.Add(item: watch.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            TestContext.WriteLine(value: "API check of a 3000-line mod (" + source.Length + " chars): median " +
                                         times[index: times.Count / 2].ToString(format: "0.0") + " ms, worst " +
                                         times[index: times.Count - 1].ToString(format: "0.0") + " ms");
            // WHY loose: the check runs once per load or after typing pauses; this bound catches a quadratic pass.
            Assert.Less(arg1: times[index: times.Count / 2], arg2: 100.0);
        }
    }
}
