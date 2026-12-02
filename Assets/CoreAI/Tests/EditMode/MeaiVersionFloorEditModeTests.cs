using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The Microsoft.Extensions.AI version is a CONSUMER constraint, not a preference. Unity ships its
    /// own System.Text.Json (assembly version 8.0.0.0) in the editor's BCL extensions and substitutes it
    /// for any project copy, so a game cannot load a Microsoft.Extensions.AI built against
    /// System.Text.Json 10.0.0.0 - which is what every 10.x release is. The game is therefore pinned to
    /// <see cref="MeaiFloor"/> and cannot move up.
    /// <para>
    /// So CoreAI builds against that same version. That is the whole point of this fixture: using a
    /// member that does not exist in <see cref="MeaiFloor"/> then fails in THIS repository, on an
    /// ordinary build, instead of surfacing days later as CS0234 inside the game. The compiler is the
    /// real guard; these tests only stop the pin itself from drifting away from it in one of the places
    /// that has to agree - the vendored packages, the NuGet manifest, and the portable csproj.
    /// </para>
    /// <para>
    /// Raising the floor is a deliberate act: it is allowed only when the consumer's engine can load the
    /// newer assemblies. Change <see cref="MeaiFloor"/>, re-vendor Assets/Packages, update
    /// tools/portable/CoreAI.Core.csproj, and only then update the game.
    /// </para>
    /// </summary>
    public sealed class MeaiVersionFloorEditModeTests
    {
        /// <summary>The single declared Microsoft.Extensions.AI version every place must agree on.</summary>
        internal const string MeaiFloor = "9.10.2";

        /// <summary>Major version of the System.Text.Json Unity ships and substitutes for the project copy.</summary>
        private const int EngineSystemTextJsonMajor = 8;

        private const string MeaiPackage = "Microsoft.Extensions.AI";
        private const string MeaiAbstractionsPackage = "Microsoft.Extensions.AI.Abstractions";

        /// <summary>
        /// Runs everywhere the package is installed, including inside a consuming game: a host whose
        /// Microsoft.Extensions.AI is OLDER than the floor cannot honour this package's API surface, and
        /// saying so here is far cheaper than a load failure at the first tool call.
        /// </summary>
        [Test]
        public void LoadedAbstractions_AreNotOlderThanTheDeclaredFloor()
        {
            Version floor = MajorMinorOf(version: MeaiFloor);
            Version loaded = typeof(MEAI.IChatClient).Assembly.GetName().Version;

            Assert.IsNotNull(anObject: loaded,
                message: "Microsoft.Extensions.AI.Abstractions must report an assembly version.");
            Assert.GreaterOrEqual(arg1: new Version(major: loaded.Major, minor: loaded.Minor), arg2: floor,
                message: $"CoreAI is written against Microsoft.Extensions.AI {MeaiFloor}; this host loaded {loaded}.");
        }

        /// <summary>
        /// Inside the CoreAI checkout the floor is not a minimum but the EXACT version to build against:
        /// a newer one would compile members the consumer cannot load.
        /// </summary>
        [Test]
        public void LoadedAbstractions_InThisRepository_AreExactlyTheFloor()
        {
            RequireRepository();
            Version floor = MajorMinorOf(version: MeaiFloor);
            Version loaded = typeof(MEAI.IChatClient).Assembly.GetName().Version;

            Assert.AreEqual(expected: floor, actual: new Version(major: loaded.Major, minor: loaded.Minor),
                message: $"This repository must build against Microsoft.Extensions.AI {MeaiFloor} exactly, " +
                         "so an API that only exists in a newer release cannot compile here and break the game later. " +
                         $"Loaded: {loaded}.");
        }

        [Test]
        public void VendoredPackages_AreExactlyTheFloorAndNothingElse()
        {
            string root = RequireRepository();
            string packages = Path.Combine(path1: root, path2: "Assets", path3: "Packages");

            List<string> vendored = Directory.GetDirectories(path: packages, searchPattern: MeaiPackage + ".*")
                .Select(selector: Path.GetFileName).OrderBy(name => name, comparer: StringComparer.Ordinal).ToList();

            CollectionAssert.AreEqual(
                expected: new[] { MeaiPackage + "." + MeaiFloor, MeaiAbstractionsPackage + "." + MeaiFloor },
                actual: vendored,
                message: "Assets/Packages must vendor exactly one Microsoft.Extensions.AI version - the declared " +
                         "floor. A second copy makes the assembly Unity actually compiles against a coin flip.");

            foreach (string directory in vendored)
            {
                string library = Path.Combine(path1: packages, path2: directory, path3: "lib");
                Assert.IsTrue(condition: Directory.Exists(path: library) &&
                                         Directory.GetFiles(path: library, searchPattern: "*.dll",
                                             searchOption: SearchOption.AllDirectories).Length > 0,
                    message: $"{directory} carries no assembly; the pin would be satisfied by nothing.");
            }
        }

        [Test]
        public void PackagesConfig_PinsBothMeaiPackagesAtTheFloor()
        {
            string root = RequireRepository();
            string manifest =
                File.ReadAllText(path: Path.Combine(path1: root, path2: "Assets", path3: "packages.config"));

            Assert.AreEqual(expected: MeaiFloor, actual: PinnedVersion(manifest: manifest, packageId: MeaiPackage),
                message: "Assets/packages.config drives what Unity compiles against.");
            Assert.AreEqual(expected: MeaiFloor,
                actual: PinnedVersion(manifest: manifest, packageId: MeaiAbstractionsPackage),
                message:
                "The abstractions ship the contract types; a split version pair is a broken build waiting to happen.");
        }

        /// <summary>
        /// The reason MEAI is capped in the first place. Unity substitutes its own System.Text.Json
        /// 8.0.0.0, so a project copy from a different major is either dead weight (the engine wins) or,
        /// worse, what CoreAI compiles against - which is how an API the game cannot run gets in.
        /// </summary>
        [Test]
        public void SystemTextJson_StaysOnTheLineTheEngineSubstitutes()
        {
            string root = RequireRepository();
            string manifest =
                File.ReadAllText(path: Path.Combine(path1: root, path2: "Assets", path3: "packages.config"));

            Assert.AreEqual(expected: EngineSystemTextJsonMajor,
                actual: Version.Parse(input: PinnedVersion(manifest: manifest, packageId: "System.Text.Json")).Major,
                message:
                $"Unity supplies System.Text.Json {EngineSystemTextJsonMajor}.0.0.0 and overrides the project copy; " +
                "pinning another major here compiles CoreAI against an API the engine will not provide.");

            string project = File.ReadAllText(
                path: Path.Combine(path1: root, path2: "tools", path3: "portable", path4: "CoreAI.Core.csproj"));
            Match reference = Regex.Match(input: project,
                pattern: "PackageReference\\s+Include=\"System\\.Text\\.Json\"\\s+Version=\"([^\"]+)\"");
            Assert.IsTrue(condition: reference.Success,
                message:
                "The portable build must pin System.Text.Json explicitly; otherwise NuGet resolves the newest " +
                "one that satisfies MEAI and the engine-free gate stops matching the engine.");
            Assert.AreEqual(expected: EngineSystemTextJsonMajor,
                actual: Version.Parse(input: reference.Groups[groupnum: 1].Value).Major,
                message: "The portable gate must compile against the same System.Text.Json line as the engine.");
        }

        [Test]
        public void PortableProject_PinsTheSameFloor()
        {
            string root = RequireRepository();
            string project = File.ReadAllText(
                path: Path.Combine(path1: root, path2: "tools", path3: "portable", path4: "CoreAI.Core.csproj"));

            Match reference = Regex.Match(input: project,
                pattern: "PackageReference\\s+Include=\"" + Regex.Escape(str: MeaiPackage) +
                         "\"\\s+Version=\"([^\"]+)\"");

            Assert.IsTrue(condition: reference.Success,
                message: "tools/portable/CoreAI.Core.csproj must reference Microsoft.Extensions.AI explicitly.");
            Assert.AreEqual(expected: MeaiFloor, actual: reference.Groups[groupnum: 1].Value,
                message: "The portable build is the gate that runs on every CI push (job portable-core) and is what " +
                         "actually catches an API that does not exist in the pinned version. Pinning it above " +
                         "Assets/packages.config would make that gate test a version nobody ships.");
        }

        private static string PinnedVersion(string manifest, string packageId)
        {
            Match pin = Regex.Match(input: manifest,
                pattern: "id=\"" + Regex.Escape(str: packageId) + "\"\\s+version=\"([^\"]+)\"");
            Assert.IsTrue(condition: pin.Success, message: $"Assets/packages.config does not pin {packageId} at all.");
            return pin.Groups[groupnum: 1].Value;
        }

        private static Version MajorMinorOf(string version)
        {
            Version parsed = Version.Parse(input: version);
            return new Version(major: parsed.Major, minor: parsed.Minor);
        }

        /// <summary>
        /// The repository root, or an ignored test. The package also ships to games that only consume it,
        /// and there these source-layout checks have nothing to look at - ignoring is honest, failing is not.
        /// </summary>
        private static string RequireRepository()
        {
            foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
                for (DirectoryInfo directory = new(path: start); directory != null; directory = directory.Parent)
                    if (File.Exists(path: Path.Combine(path1: directory.FullName, path2: "tools", path3: "portable",
                            path4: "CoreAI.Core.csproj")) &&
                        File.Exists(path: Path.Combine(path1: directory.FullName, path2: "Assets",
                            path3: "packages.config")))
                        return directory.FullName;

            Assert.Ignore(message: "Not a CoreAI checkout: the source-layout pins are not present to check.");
            return null;
        }
    }
}
