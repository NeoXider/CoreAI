using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>A UTF-8 text document at a project-relative path.</summary>
    public sealed class CoreAIProjectFile
    {
        public CoreAIProjectFile(string path, string content, bool visibleToPlayers = false)
        {
            if (!CoreAIProjectFiles.IsPath(path: path) ||
                !(path.EndsWith(value: ".md", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(value: ".txt", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(value: ".json", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(value: ".csv", comparisonType: StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException(message: "Expected a project-relative .md, .txt, .json or .csv path.",
                    paramName: nameof(path));

            Path = path;
            Content = content ?? throw new ArgumentNullException(paramName: nameof(content));
            Utf8Bytes = CoreAIProjectFiles.Utf8.GetByteCount(chars: content.AsSpan());
            VisibleToPlayers = visibleToPlayers;
        }

        public string Path { get; }
        public string Content { get; }
        public bool VisibleToPlayers { get; }
        public int Utf8Bytes { get; }
    }

    /// <summary>Runtime limits for new project-file writes, measured in UTF-8 bytes.</summary>
    public sealed class CoreAIProjectFileLimits
    {
        public const int MaximumSupportedFileBytes = 128 * 1024;
        public const int MaximumSupportedTotalBytes = 1024 * 1024;
        public const int MaximumSupportedFiles = 256;

        private int _fileBytes = MaximumSupportedFileBytes;
        private int _totalBytes = MaximumSupportedTotalBytes;
        private int _files = MaximumSupportedFiles;

        public int MaximumFileBytes
        {
            get => _fileBytes;
            set => _fileBytes = Math.Clamp(value: value, min: 0, max: MaximumSupportedFileBytes);
        }

        public int MaximumTotalBytes
        {
            get => _totalBytes;
            set => _totalBytes = Math.Clamp(value: value, min: 0, max: MaximumSupportedTotalBytes);
        }

        public int MaximumFiles
        {
            get => _files;
            set => _files = Math.Clamp(value: value, min: 0, max: MaximumSupportedFiles);
        }
    }

    /// <summary>A sorted, immutable project file snapshot shared by captures and undo.</summary>
    public sealed class CoreAIProjectFiles
    {
        public const string DefaultAgentFileLanguage = "English";

        internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);
        public static CoreAIProjectFiles Empty { get; } = new(files: Array.Empty<CoreAIProjectFile>());

        private readonly CoreAIProjectFile[] _files;
        private readonly long _bytes;
        private const string InstancePrefix = "Instances/";
        private readonly int _firstAttachment;

        private CoreAIProjectFiles(CoreAIProjectFile[] files, string agentFileLanguage = DefaultAgentFileLanguage)
        {
            _files = files;
            AgentFileLanguage = agentFileLanguage;
            _firstAttachment = ~FindIndex(path: InstancePrefix);
            for (int i = 0; i < files.Length; i++)
                _bytes += files[i].Utf8Bytes;
        }

        /// <summary>The language the agent uses for project instructions and other agent-facing files.</summary>
        public string AgentFileLanguage { get; }

        public int Count => _files.Length;

        public bool IsReadOnly(CoreAIProjectFile file, CoreAIProjectFileLimits limits) =>
            file.Utf8Bytes > limits.MaximumFileBytes || _bytes > limits.MaximumTotalBytes || Count > limits.MaximumFiles;

        public bool Fits(CoreAIProjectFileLimits limits)
        {
            if (Count > limits.MaximumFiles || _bytes > limits.MaximumTotalBytes) return false;
            foreach (CoreAIProjectFile file in _files)
                if (file.Utf8Bytes > limits.MaximumFileBytes) return false;
            return true;
        }

        /// <summary>Canonical project path for a file owned by an instance identity.</summary>
        public static string InstancePath(ulong instanceId, string fileName) =>
            InstancePrefix + instanceId.ToString(provider: CultureInfo.InvariantCulture) + "/" + fileName;

        /// <summary>Parses a stable instance scope from a project file path.</summary>
        public static bool TryGetInstanceId(string path, out ulong instanceId)
        {
            instanceId = 0;
            const string prefix = InstancePrefix;
            if (path == null || !path.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal)) return false;
            int end = path.IndexOf(value: '/', startIndex: prefix.Length);
            return end > prefix.Length && path[prefix.Length] != '0' &&
                ulong.TryParse(s: path.AsSpan(start: prefix.Length, length: end - prefix.Length),
                    style: NumberStyles.None, provider: CultureInfo.InvariantCulture, result: out instanceId);
        }

        /// <summary>Removes all documents owned by a destroyed instance.</summary>
        public CoreAIProjectFiles RemoveInstance(ulong instanceId)
        {
            int index = _firstAttachment;
            while (index < Count && _files[index].Path.StartsWith(value: InstancePrefix, comparisonType: StringComparison.Ordinal))
            {
                if (TryGetInstanceId(path: _files[index].Path, instanceId: out ulong owner) && owner == instanceId) break;
                index++;
            }
            int end = index;
            while (end < Count && TryGetInstanceId(path: _files[end].Path, instanceId: out ulong owner) &&
                   owner == instanceId)
                end++;
            if (index == end) return this;

            CoreAIProjectFile[] copy = new CoreAIProjectFile[Count - (end - index)];
            Array.Copy(sourceArray: _files, destinationArray: copy, length: index);
            Array.Copy(sourceArray: _files, sourceIndex: end, destinationArray: copy,
                destinationIndex: index, length: Count - end);
            return new CoreAIProjectFiles(files: copy, agentFileLanguage: AgentFileLanguage);
        }

        /// <summary>Returns a snapshot with the new language. Null or whitespace restores the English default.</summary>
        public CoreAIProjectFiles WithAgentFileLanguage(string language)
        {
            string value = string.IsNullOrWhiteSpace(value: language) ? DefaultAgentFileLanguage : language.Trim();
            if (value.Length > 48 || !char.IsLetter(c: value[0]))
                throw new ArgumentException(message: "Provide a project language name or tag.", paramName: nameof(language));
            foreach (char character in value)
                if (!char.IsLetterOrDigit(c: character) && character != ' ' && character != '-')
                    throw new ArgumentException(message: "Provide a project language name or tag.", paramName: nameof(language));

            if (string.Equals(a: value, b: DefaultAgentFileLanguage, comparisonType: StringComparison.OrdinalIgnoreCase))
                value = DefaultAgentFileLanguage;
            if (value == AgentFileLanguage) return this;
            if (Count == 0 && value == DefaultAgentFileLanguage) return Empty;
            return new CoreAIProjectFiles(files: _files, agentFileLanguage: value);
        }
        public CoreAIProjectFile this[int index] => _files[index];

        public static CoreAIProjectFiles FromFiles(IEnumerable<CoreAIProjectFile> files)
        {
            if (files == null) return Empty;
            List<CoreAIProjectFile> ordered = new(collection: files);
            if (ordered.Count == 0) return Empty;
            foreach (CoreAIProjectFile file in ordered)
                if (file == null) throw new InvalidDataException(message: "A project file entry is missing.");
            ordered.Sort((a, b) => string.CompareOrdinal(strA: a.Path, strB: b.Path));
            for (int i = 1; i < ordered.Count; i++)
                if (ordered[i - 1].Path == ordered[i].Path)
                    throw new InvalidDataException(message: "Duplicate project file path: " + ordered[i].Path);
            return new CoreAIProjectFiles(files: ordered.ToArray());
        }

        public CoreAIProjectFile Find(string path)
        {
            int index = FindIndex(path: path);
            return index < 0 ? null : _files[index];
        }

        public CoreAIProjectFiles Write(CoreAIProjectFile file, CoreAIProjectFileLimits limits)
        {
            if (file == null) throw new ArgumentNullException(paramName: nameof(file));
            if (limits == null) throw new ArgumentNullException(paramName: nameof(limits));

            int index = FindIndex(path: file.Path);
            CoreAIProjectFile previous = index < 0 ? null : _files[index];
            if (previous != null && previous.Content == file.Content &&
                previous.VisibleToPlayers == file.VisibleToPlayers) return this;

            int count = index < 0 ? Count + 1 : Count;
            long size = _bytes - (previous?.Utf8Bytes ?? 0) + file.Utf8Bytes;
            if (file.Utf8Bytes > limits.MaximumFileBytes ||
                (size > limits.MaximumTotalBytes && size > _bytes) ||
                (count > limits.MaximumFiles && count > Count))
                throw new InvalidOperationException(message: "Project file write exceeds the configured file limits.");

            CoreAIProjectFile[] copy = new CoreAIProjectFile[count];
            if (index < 0)
            {
                index = ~index;
                Array.Copy(sourceArray: _files, destinationArray: copy, length: index);
                Array.Copy(sourceArray: _files, sourceIndex: index, destinationArray: copy,
                    destinationIndex: index + 1, length: Count - index);
            }
            else Array.Copy(sourceArray: _files, destinationArray: copy, length: Count);

            copy[index] = file;
            return new CoreAIProjectFiles(files: copy, agentFileLanguage: AgentFileLanguage);
        }

        public CoreAIProjectFiles Delete(string path)
        {
            int index = FindIndex(path: path);
            if (index < 0) return this;
            if (Count == 1) return Empty.WithAgentFileLanguage(language: AgentFileLanguage);

            CoreAIProjectFile[] copy = new CoreAIProjectFile[Count - 1];
            Array.Copy(sourceArray: _files, destinationArray: copy, length: index);
            Array.Copy(sourceArray: _files, sourceIndex: index + 1, destinationArray: copy,
                destinationIndex: index, length: Count - index - 1);
            return new CoreAIProjectFiles(files: copy, agentFileLanguage: AgentFileLanguage);
        }

        public CoreAIProjectFiles ForPlayers()
        {
            List<CoreAIProjectFile> visible = null;
            foreach (CoreAIProjectFile file in _files)
            {
                if (!file.VisibleToPlayers) continue;
                visible ??= new List<CoreAIProjectFile>();
                visible.Add(item: file);
            }

            return visible == null ? Empty : new CoreAIProjectFiles(files: visible.ToArray());
        }

        public static bool IsPath(string path)
        {
            if (string.IsNullOrEmpty(value: path) || path.Length > 1024) return false;
            int start = 0;
            for (int i = 0; i <= path.Length; i++)
            {
                if (i != path.Length && path[i] != '/')
                {
                    char c = path[i];
                    if (char.IsControl(c: c) || c == '\\' || c == ':') return false;
                    if (char.IsHighSurrogate(c: c))
                    {
                        if (++i >= path.Length || !char.IsLowSurrogate(c: path[i])) return false;
                    }
                    else if (char.IsLowSurrogate(c: c)) return false;

                    continue;
                }

                int length = i - start;
                if (length == 0 || (path[start] == '.' &&
                    (length == 1 || (length == 2 && path[start + 1] == '.')))) return false;
                start = i + 1;
            }

            return true;
        }

        private int FindIndex(string path)
        {
            int first = 0;
            int last = Count - 1;
            while (first <= last)
            {
                int middle = first + (last - first) / 2;
                int comparison = string.CompareOrdinal(strA: _files[middle].Path, strB: path);
                if (comparison == 0) return middle;
                if (comparison < 0) first = middle + 1;
                else last = middle - 1;
            }

            return ~first;
        }
    }
}
