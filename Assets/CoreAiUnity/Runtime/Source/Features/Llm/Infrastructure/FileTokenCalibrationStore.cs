using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using CoreAI.Ai;
using CoreAI.Infrastructure;
using CoreAI.Logging;
using Newtonsoft.Json;
using UnityEngine;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// File-backed token calibration scales. Stores sharing a canonical path serialize their read/modify/write
    /// operations and reload committed values before mutation. Failed or unreadable records are preserved;
    /// reads fall back to an uncalibrated scale, and failed writes are logged without publishing new values.
    /// Successful writes queue WebGL persistence; the queue does not acknowledge browser durability.
    /// </summary>
    public sealed class FileTokenCalibrationStore : ITokenCalibrationStore
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            Formatting = Formatting.Indented
        };

        private static readonly ConcurrentDictionary<string, object> PathLocks = new(
            comparer: Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private readonly string _path;

        /// <summary>The resolved storage file; internal test seam for storage-root checks.</summary>
        internal string StoragePath => _path;

        private readonly ILog _log;
        private readonly object _lock;

        /// <summary>Creates a token calibration store under persistent data unless a path is supplied.</summary>
        public FileTokenCalibrationStore(string filePath = null, ILog log = null)
        {
            _path = Path.GetFullPath(path: !string.IsNullOrWhiteSpace(value: filePath)
                ? filePath.Trim()
                : CoreAiStorageRoot.Combine("TokenCalibration", "scales.json"));
            _lock = PathLocks.GetOrAdd(key: _path, _ => new object());
            _log = log;
        }

        /// <summary>Loads a finite positive scale, or returns false and an uncalibrated scale.</summary>
        public bool TryLoadScale(string modelKey, out double scale)
        {
            string key = NormalizeKey(modelKey: modelKey);
            lock (_lock)
            {
                Dictionary<string, double> data = LoadLocked();
                if (data != null && data.TryGetValue(key: key, value: out scale) && IsValidScale(scale: scale))
                    return true;
            }

            scale = 1.0d;
            return false;
        }

        /// <summary>Atomically updates one model while preserving other committed calibration values.</summary>
        public void SaveScale(string modelKey, double scale)
        {
            if (!IsValidScale(scale: scale)) return;

            string key = NormalizeKey(modelKey: modelKey);
            lock (_lock)
            {
                Dictionary<string, double> data = LoadLocked();
                if (data == null) return;
                data[key: key] = scale;
                SaveLocked(data: data);
            }
        }

        private Dictionary<string, double> LoadLocked()
        {
            try
            {
                string json = File.ReadAllText(path: _path);
                return JsonConvert.DeserializeObject<Dictionary<string, double>>(value: json, settings: JsonSettings)
                       ?? throw new InvalidDataException(message: "Token calibration must contain a JSON object.");
            }
            catch (FileNotFoundException)
            {
                return new Dictionary<string, double>(comparer: StringComparer.Ordinal);
            }
            catch (DirectoryNotFoundException)
            {
                return new Dictionary<string, double>(comparer: StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                _log?.Warn(
                    message: $"[FileTokenCalibrationStore] Load failed; existing data is preserved: {ex.Message}",
                    tag: LogTag.Llm);
                return null;
            }
        }

        private void SaveLocked(Dictionary<string, double> data)
        {
            string temporary = _path + "." + Guid.NewGuid().ToString(format: "N") + ".tmp";
            try
            {
                string directory = Path.GetDirectoryName(path: _path);
                if (!string.IsNullOrEmpty(value: directory)) Directory.CreateDirectory(path: directory);

                File.WriteAllText(path: temporary,
                    contents: JsonConvert.SerializeObject(value: data, settings: JsonSettings));
                if (File.Exists(path: _path))
                    File.Replace(sourceFileName: temporary, destinationFileName: _path,
                        destinationBackupFileName: null);
                else
                    File.Move(sourceFileName: temporary, destFileName: _path);
                CoreAiWebGlPersistence.Sync();
            }
            catch (Exception ex)
            {
                _log?.Warn(message: $"[FileTokenCalibrationStore] Save failed: {ex.Message}", tag: LogTag.Llm);
            }
            finally
            {
                try
                {
                    if (File.Exists(path: temporary)) File.Delete(path: temporary);
                }
                catch (Exception ex)
                {
                    _log?.Warn(message: $"[FileTokenCalibrationStore] Temporary file cleanup failed: {ex.Message}",
                        tag: LogTag.Llm);
                }
            }
        }

        private static bool IsValidScale(double scale)
        {
            return !double.IsNaN(d: scale) && !double.IsInfinity(d: scale) && scale > 0d;
        }

        private static string NormalizeKey(string modelKey)
        {
            return string.IsNullOrWhiteSpace(value: modelKey) ? "default" : modelKey.Trim();
        }
    }
}
