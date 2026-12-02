using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using UnityEditor;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>
    /// The project folders a player build leaves out, and the build targets that leave them out. The build guard
    /// (<c>CoreAIPlayerBuildFolderExclusionGuard</c>) parks each listed folder outside <c>Assets</c> for the length of
    /// the build and puts it back in every outcome.
    /// </summary>
    /// <remarks>
    /// The default keeps the project's local texture override out of WebGL builds: everything under a
    /// <c>Resources</c> folder is built in, and <see cref="LocalTextureOverrideFolder"/> holds the override catalog that
    /// references the locally downloaded 2K texture sets (about 105 MB in a WebGL build). Without it the player uses
    /// the packaged catalog. The lists persist per user and per project in <see cref="EditorPrefs"/>; the environment
    /// variable <see cref="FoldersVariable"/> replaces the folder list for one run (batch builds).
    /// </remarks>
    public static class CoreAIPlayerBuildExclusions
    {
        /// <summary>The Resources folder of the local texture override catalog (git-ignored, per machine).</summary>
        public const string LocalTextureOverrideFolder = "Assets/CoreAIRbxTexturesLocal/Resources";

        /// <summary>
        /// Environment variable that replaces <see cref="Folders"/> for one editor run: project-relative folders
        /// separated by <c>;</c>. An empty value excludes nothing.
        /// </summary>
        public const string FoldersVariable = "COREAI_PLAYER_BUILD_EXCLUDE";

        private const string FoldersKeyPrefix = "CoreAI.PlayerBuildExclusions.Folders.";
        private const string TargetsKeyPrefix = "CoreAI.PlayerBuildExclusions.Targets.";

        private static readonly ReadOnlyCollection<string> DefaultFolderList =
            Array.AsReadOnly(array: new[] { LocalTextureOverrideFolder });

        private static readonly ReadOnlyCollection<BuildTarget> DefaultTargetList =
            Array.AsReadOnly(array: new[] { BuildTarget.WebGL });

        /// <summary>The folders left out by default.</summary>
        public static IReadOnlyList<string> DefaultFolders => DefaultFolderList;

        /// <summary>The build targets that leave the folders out by default.</summary>
        public static IReadOnlyList<BuildTarget> DefaultTargets => DefaultTargetList;

        /// <summary>Overrides the storage key suffix, so tests do not touch the user's settings.</summary>
        internal static string StorageKeyOverride { get; set; }

        /// <summary>The folders the next player build leaves out, project-relative with forward slashes.</summary>
        public static IReadOnlyList<string> Folders
        {
            get
            {
                string variable = Environment.GetEnvironmentVariable(variable: FoldersVariable);
                if (variable != null) return ParseFolderList(text: variable);

                string key = FoldersKeyPrefix + StorageKey();
                return EditorPrefs.HasKey(key: key)
                    ? ParseFolderList(text: EditorPrefs.GetString(key: key))
                    : DefaultFolderList;
            }
        }

        /// <summary>The build targets that leave <see cref="Folders"/> out.</summary>
        public static IReadOnlyList<BuildTarget> Targets
        {
            get
            {
                string key = TargetsKeyPrefix + StorageKey();
                if (!EditorPrefs.HasKey(key: key)) return DefaultTargetList;

                List<BuildTarget> targets = new();
                foreach (string name in EditorPrefs.GetString(key: key).Split(separator: new[] { ';' },
                             options: StringSplitOptions.RemoveEmptyEntries))
                    if (Enum.TryParse(value: name.Trim(), result: out BuildTarget target) && !targets.Contains(item: target))
                        targets.Add(item: target);

                return targets.AsReadOnly();
            }
        }

        /// <summary>Replaces the folder list from the next build on; throws for a folder that is not under Assets.</summary>
        public static void SetFolders(IEnumerable<string> folders)
        {
            List<string> normalized = new();
            if (folders != null)
                foreach (string folder in folders)
                {
                    string value = NormalizeFolder(folder: folder);
                    if (value == null)
                        throw new ArgumentException(
                            message: "'" + folder + "' is not a project-relative folder under Assets/ " +
                                     "(no rooted path, no '..', not Assets itself)",
                            paramName: nameof(folders));

                    if (!normalized.Contains(item: value)) normalized.Add(item: value);
                }

            EditorPrefs.SetString(key: FoldersKeyPrefix + StorageKey(), value: string.Join(separator: ";",
                values: normalized));
        }

        /// <summary>Replaces the build targets that leave the folders out, from the next build on.</summary>
        public static void SetTargets(IEnumerable<BuildTarget> targets)
        {
            List<string> names = new();
            if (targets != null)
                foreach (BuildTarget target in targets)
                    if (!names.Contains(item: target.ToString()))
                        names.Add(item: target.ToString());

            EditorPrefs.SetString(key: TargetsKeyPrefix + StorageKey(), value: string.Join(separator: ";",
                values: names));
        }

        /// <summary>Returns both lists to <see cref="DefaultFolders"/> and <see cref="DefaultTargets"/>.</summary>
        public static void ResetToDefaults()
        {
            EditorPrefs.DeleteKey(key: FoldersKeyPrefix + StorageKey());
            EditorPrefs.DeleteKey(key: TargetsKeyPrefix + StorageKey());
        }

        /// <summary>Whether a build for <paramref name="target"/> leaves <see cref="Folders"/> out.</summary>
        public static bool AppliesTo(BuildTarget target)
        {
            foreach (BuildTarget listed in Targets)
                if (listed == target)
                    return true;

            return false;
        }

        /// <summary>
        /// A project-relative folder under <c>Assets/</c> with forward slashes and no trailing slash, or null when the
        /// value is empty, rooted, climbs with <c>..</c>, is <c>Assets</c> itself or lies outside it.
        /// </summary>
        internal static string NormalizeFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(value: folder)) return null;

            string value = folder.Trim().Replace(oldChar: '\\', newChar: '/').TrimEnd('/');
            if (value.StartsWith(value: "/", comparisonType: StringComparison.Ordinal) ||
                value.IndexOf(value: ':') >= 0)
                return null;

            string[] segments = value.Split(separator: '/');
            if (segments.Length < 2 || !string.Equals(a: segments[0], b: "Assets",
                    comparisonType: StringComparison.Ordinal))
                return null;

            foreach (string segment in segments)
                if (segment.Length == 0 || segment == "." || segment == "..")
                    return null;

            return value;
        }

        /// <summary>The valid folders of a <c>;</c>-separated list; invalid entries are reported and skipped.</summary>
        internal static IReadOnlyList<string> ParseFolderList(string text)
        {
            List<string> folders = new();
            if (string.IsNullOrWhiteSpace(value: text)) return folders.AsReadOnly();

            foreach (string raw in text.Split(separator: new[] { ';' }, options: StringSplitOptions.RemoveEmptyEntries))
            {
                string folder = NormalizeFolder(folder: raw);
                if (folder == null)
                {
                    CoreAIEditorLog.LogWarning(message: "Player build exclusions: ignoring '" + raw.Trim() +
                                                        "', which is not a folder under Assets/.");
                    continue;
                }

                if (!folders.Contains(item: folder)) folders.Add(item: folder);
            }

            return folders.AsReadOnly();
        }

        private static string StorageKey()
        {
            return StorageKeyOverride ?? Application.dataPath;
        }
    }
}
