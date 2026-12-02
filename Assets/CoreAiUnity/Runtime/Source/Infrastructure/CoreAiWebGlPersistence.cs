using System;
using CoreAI.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace CoreAI.Infrastructure
{
    /// <summary>The engine mount's current activity.</summary>
    public enum WebGlStorageFlushState
    {
        /// <summary>The mount does not expose its activity.</summary>
        Unknown = -1,

        /// <summary>The engine has no running IndexedDB sync.</summary>
        Idle = 0,

        /// <summary>The engine has a running IndexedDB sync.</summary>
        Busy = 1
    }

    /// <summary>
    /// Persistence arming and non-blocking browser storage probes for Unity WebGL.
    /// <para>
    /// <b>Who persists.</b> The engine does. With <c>config.autoSyncPersistentDataPath = true</c> in
    /// <c>createUnityInstance()</c>, Unity mounts <c>Application.persistentDataPath</c> as IDBFS with
    /// <c>autoPersist</c> and queues an IndexedDB persist from its own filesystem node hooks on every
    /// write/close, rename, unlink, mkdir and rmdir. A store therefore does not have to - and, since
    /// Unity 6.3, must not - drive <c>FS.syncfs</c> by hand.
    /// </para>
    /// <para>
    /// <b>Why the manual channel is gone.</b> CoreAI used to call <c>FS.syncfs(false, callback)</c>
    /// from <c>CoreAiPersistFs.jslib</c> and await the callback. In a served WebGL player on
    /// 2026-09-09 that call neither threw nor ever called back, so every awaited confirmation parked
    /// forever and <c>memory action=write</c> reported a false failure after the 30 s tool timeout -
    /// while the bytes were in fact already durable. The engine prints the matching deprecation at
    /// boot. The dead channel is deleted, not kept behind a flag.
    /// </para>
    /// <para>
    /// <b>What "true" means here.</b> Exactly this: the engine's automatic persistence is armed, so
    /// the completed file write has been handed to it and will be flushed to IndexedDB. It does NOT
    /// mean the IndexedDB transaction has committed. A host that writes a storage stamp can poll
    /// <see cref="ReadPersistedStamp"/> for independent evidence. <c>false</c> means the opposite of a
    /// durability claim: the page did not enable automatic persistence, so the write lives only in
    /// the tab's in-memory filesystem and dies with the tab. Callers turn that into a visible error.
    /// Nothing here waits, so no caller can hang on a confirmation that never arrives.
    /// </para>
    /// <para>
    /// Outside a WebGL player writes use the OS filesystem and the browser probes are inactive.
    /// </para>
    /// </summary>
    public static class CoreAiWebGlPersistence
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        private static bool _misconfigurationReported;

        [DllImport("__Internal")]
        private static extern int CoreAi_PersistFsAutoSyncEnabled();

        [DllImport("__Internal")]
        private static extern int CoreAi_PersistFsCanPruneAtStartup(string path);

        [DllImport("__Internal")]
        private static extern int CoreAi_PersistFsCanObservePath(string path);

        [DllImport("__Internal")]
        private static extern int CoreAi_PersistFsFlushPending();

        [DllImport("__Internal")]
        private static extern int CoreAi_PersistFsWriteStamp(string storagePath, string stampPath, double stamp,
            string companionPath);

        [DllImport("__Internal")]
        private static extern double CoreAi_PersistFsReadStamp(string path);

        [DllImport("__Internal")]
        private static extern void CoreAi_PersistFsForgetStamp(string path);

        [DllImport("__Internal")]
        private static extern int CoreAi_PersistFsEstimate(out double usageBytes, out double quotaBytes);

        [DllImport("__Internal")]
        private static extern void CoreAi_SetLeaveGuard(int on);

        [DllImport("__Internal")]
        private static extern int CoreAi_OtherPagesSharingStorage();
#endif

        /// <summary>
        /// True when the engine reports no running IndexedDB sync. Always true outside a WebGL player.
        /// </summary>
        public static bool IsFlushIdle => FlushState == WebGlStorageFlushState.Idle;

        /// <summary>Global activity across the engine's IndexedDB mounts. A failed IndexedDB transaction can end idle.</summary>
        public static WebGlStorageFlushState FlushState
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                try
                {
                    return CoreAi_PersistFsFlushPending() switch
                    {
                        0 => WebGlStorageFlushState.Idle,
                        1 => WebGlStorageFlushState.Busy,
                        _ => WebGlStorageFlushState.Unknown
                    };
                }
                catch (Exception)
                {
                    return WebGlStorageFlushState.Unknown;
                }
#else
                return WebGlStorageFlushState.Idle;
#endif
            }
        }

        /// <summary>Checks the browser host's synchronous pre-sync startup attestation for a directory.</summary>
        public static bool CanPruneAtStartup(string path)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                return CoreAi_PersistFsCanPruneAtStartup(path: path) != 0;
            }
            catch (Exception)
            {
                return false;
            }
#else
            return false;
#endif
        }

        /// <summary>Checks whether the directory uses the engine mount tracked by the global sync monitor.</summary>
        public static bool CanObserveStoragePath(string path)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                return CoreAi_PersistFsCanObservePath(path: path) != 0;
            }
            catch (Exception)
            {
                return false;
            }
#else
            return true;
#endif
        }

        /// <summary>
        /// Writes a stamp beside a completed local file write. Returns false when the paths are outside the
        /// supported browser mount. A local write error throws. The caller still checks <see cref="Sync"/>.
        /// </summary>
        public static bool TryWriteStorageStamp(string storagePath, string stampPath, long stamp) =>
            TryWriteStorageStamp(storagePath: storagePath, stampPath: stampPath, stamp: stamp, companionPath: null);

        /// <summary>Writes a receipt for the exact file bytes and the companion's bytes or absence.</summary>
        public static bool TryWriteStorageStamp(string storagePath, string stampPath, long stamp, string companionPath)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            int result = CoreAi_PersistFsWriteStamp(storagePath: storagePath, stampPath: stampPath, stamp: stamp,
                companionPath: companionPath);
            if (result == 0) throw new IOException(message: "The browser filesystem could not write the stamp.");
            return result == 1;
#else
            File.WriteAllText(path: stampPath, contents: stamp.ToString(provider: CultureInfo.InvariantCulture));
            return true;
#endif
        }

        /// <summary>
        /// Polls the last receipt whose stamp and file bytes matched in one read-only IndexedDB transaction.
        /// Zero means no match yet. Minus one means readback is unavailable.
        /// </summary>
        public static long ReadPersistedStamp(string path)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                using RuntimeLongFrame.Measurement work = RuntimeLongFrame.Measure(work: RuntimeFrameWork.StorageReadback);
                return (long)CoreAi_PersistFsReadStamp(path: path);
            }
            catch (Exception)
            {
                return -1;
            }
#else
            return -1;
#endif
        }

        /// <summary>Releases the bridge's cached observation of a stamp after its reader stops polling.</summary>
        public static void ForgetPersistedStamp(string path)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                CoreAi_PersistFsForgetStamp(path: path);
            }
            catch (Exception)
            {
            }
#endif
        }

        /// <summary>Polls the browser's origin storage estimate in bytes. Quota is zero until available.</summary>
        public static (double UsageBytes, double QuotaBytes) ReadStorageEstimate()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                if (CoreAi_PersistFsEstimate(usageBytes: out double usage, quotaBytes: out double quota) == 1)
                    return (usage, quota);
            }
            catch (Exception)
            {
            }
#endif
            return default;
        }

        /// <summary>
        /// How many other pages of this origin run CoreAI now. They share this page's IndexedDB copy of
        /// <c>Application.persistentDataPath</c>, and each page's persistence writes its own view of the folder, so
        /// two open pages can overwrite each other's saves. Always 0 outside a WebGL player.
        /// </summary>
        public static int OtherPagesSharingStorage
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                try
                {
                    return Math.Max(0, CoreAi_OtherPagesSharingStorage());
                }
                catch (Exception)
                {
                    return 0;
                }
#else
                return 0;
#endif
            }
        }

        /// <summary>
        /// Asks the browser to confirm before the page is closed or reloaded (<paramref name="on"/> true), or stops
        /// asking. A no-op outside a WebGL player. The browser shows its own fixed text, and only after the player
        /// has interacted with the page.
        /// </summary>
        public static void GuardPageLeave(bool on)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                CoreAi_SetLeaveGuard(on ? 1 : 0);
            }
            catch (Exception)
            {
            }
#endif
        }

        /// <summary>
        /// True when writes under <c>Application.persistentDataPath</c> are persisted automatically by
        /// the engine. Always true outside a WebGL player. In a WebGL player it is false until the web
        /// template passes <c>config.autoSyncPersistentDataPath = true</c> to
        /// <c>createUnityInstance()</c>; <c>CoreAIWebGlPersistentDataSyncBuildGuard</c> fails the build
        /// before a player can ship without it.
        /// </summary>
        public static bool IsAutoSyncEnabled
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                try
                {
                    return CoreAi_PersistFsAutoSyncEnabled() != 0;
                }
                catch (Exception)
                {
                    return false;
                }
#else
                return true;
#endif
            }
        }

        /// <summary>
        /// Reports whether the completed write is covered by durable storage. Returns immediately; it
        /// starts nothing and waits for nothing. See the type documentation for the exact meaning of
        /// each outcome.
        /// </summary>
        /// <returns>
        /// True when the write is durable (non-WebGL) or has been handed to the engine's automatic
        /// persistence (WebGL). False only when a WebGL page never armed that persistence.
        /// </returns>
        public static bool Sync()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            using RuntimeLongFrame.Measurement work = RuntimeLongFrame.Measure(work: RuntimeFrameWork.StorageHandoff);
            if (IsAutoSyncEnabled)
            {
                return true;
            }

            ReportMisconfigurationOnce();
            return false;
#else
            return true;
#endif
        }

        /// <summary>
        /// Asynchronous shape of <see cref="Sync"/> for callers that already await their persistence
        /// step. It completes synchronously with the same answer - there is no confirmation callback to
        /// wait for, and a wait that cannot end is what this class was fixed to remove.
        /// </summary>
        public static UniTask<bool> SyncAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return UniTask.FromResult(value: Sync());
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        // WHY: Reported once, but Sync() keeps returning false on every call. A repeated log would
        // flood a save-heavy session; a single "recovered" answer would hide the data loss. The
        // caller's own failure (IOException, refused tool result) stays visible per write.
        private static void ReportMisconfigurationOnce()
        {
            if (_misconfigurationReported)
            {
                return;
            }

            _misconfigurationReported = true;
            UnityEngine.Debug.LogError(
                "[CoreAiWebGlPersistence] This page did not enable automatic persistentDataPath " +
                "synchronization, so nothing written by CoreAI will survive a reload. Pass " +
                "config.autoSyncPersistentDataPath = true to createUnityInstance() in the web " +
                "template this player was built with, or install the one CoreAI ships with the " +
                "menu item 'CoreAI/Setup/Install WebGL Template' and rebuild.");
        }
#endif
    }
}
