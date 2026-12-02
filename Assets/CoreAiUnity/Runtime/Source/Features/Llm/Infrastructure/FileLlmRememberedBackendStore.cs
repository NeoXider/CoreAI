using System;
using System.IO;
using CoreAI.Ai;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// The player's remembered model server in one JSON file under CoreAI's persistent data
    /// (<c>persistentDataPath/CoreAI/remembered-backend.json</c>; in a WebGL player that is the page's IndexedDB
    /// through the engine's automatic persistence). The file never holds a key: <see cref="LlmRememberedBackend"/>
    /// has no field for one.
    /// </summary>
    public sealed class FileLlmRememberedBackendStore : ILlmRememberedBackendStore
    {
        /// <summary>File name under the CoreAI storage root.</summary>
        public const string FileName = "remembered-backend.json";

        private readonly string _path;

        /// <summary>Uses <paramref name="path"/>, or the file under <see cref="CoreAiStorageRoot"/> when empty.</summary>
        public FileLlmRememberedBackendStore(string path = null)
        {
            _path = string.IsNullOrWhiteSpace(value: path) ? null : Path.GetFullPath(path: path);
        }

        /// <summary>The file this store reads and writes (resolved per call, so a storage root override applies).</summary>
        public string StoragePath => _path ?? Path.GetFullPath(path: CoreAiStorageRoot.Combine(FileName));

        /// <inheritdoc />
        public bool TryLoad(out LlmRememberedBackend backend)
        {
            backend = null;
            string path = StoragePath;
            try
            {
                return File.Exists(path: path) &&
                       LlmRememberedBackend.TryParse(json: File.ReadAllText(path: path), backend: out backend);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <inheritdoc />
        public bool Save(LlmRememberedBackend backend)
        {
            if (backend == null) throw new ArgumentNullException(paramName: nameof(backend));

            string path = StoragePath;
            string directory = Path.GetDirectoryName(path: path);
            if (!string.IsNullOrEmpty(value: directory)) Directory.CreateDirectory(path: directory);

            string temp = path + "." + Guid.NewGuid().ToString(format: "N") + ".tmp";
            try
            {
                File.WriteAllText(path: temp, contents: backend.ToJson());
                if (File.Exists(path: path))
                    File.Replace(sourceFileName: temp, destinationFileName: path, destinationBackupFileName: null);
                else
                    File.Move(sourceFileName: temp, destFileName: path);
            }
            finally
            {
                if (File.Exists(path: temp)) File.Delete(path: temp);
            }

            return CoreAiWebGlPersistence.Sync();
        }

        /// <inheritdoc />
        public void Clear()
        {
            string path = StoragePath;
            if (File.Exists(path: path))
            {
                File.Delete(path: path);
                CoreAiWebGlPersistence.Sync();
            }
        }
    }
}
