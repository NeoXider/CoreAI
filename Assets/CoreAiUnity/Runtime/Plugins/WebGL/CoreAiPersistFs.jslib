// WHY: This file no longer drives FS.syncfs by hand. Unity 6.3 deprecated the manual
// Application.persistentDataPath sync (the player prints that deprecation at boot) and the engine
// now owns persistence: when createUnityInstance() is given config.autoSyncPersistentDataPath = true,
// Unity mounts IDBFS with { autoPersist: true } and queues an IndexedDB persist from the filesystem
// node hooks on every write/close, rename, unlink, mkdir and rmdir.
// The manual channel was not merely redundant, it was DEAD: a served WebGL player on 2026-09-09
// called FS.syncfs(false, cb) without throwing and the callback never arrived - not once, not after
// minutes - so every awaited durability confirmation blocked until its caller's own timeout
// (artifacts/testresults/g11-browser-console-run2-after-fix.log). It is removed rather than kept
// "for later": a confirmation channel that never confirms is worse than none, because callers
// report a false failure for data that is in fact durable.
// WHY: Kept-world writes can verify a small receipt in IndexedDB independently of the engine's
// flush callback. Reads and quota estimates update cached values that the frame pump can poll.
mergeInto(LibraryManager.library, {
  // Returns 1 when Unity's automatic persistentDataPath synchronization is armed for this instance.
  // Reads the mount that Unity itself created (prejs/IdbFs.js keeps it on Module.__unityIdbfsMount
  // and its opts.autoPersist is the flag the engine actually acts on), and falls back to the raw
  // config value when a host replaced Module.unityFileSystemInit with its own mount.
  CoreAi_PersistFsAutoSyncEnabled: function () {
    try {
      if (typeof Module === 'undefined' || !Module) {
        return 0;
      }

      var mountRoot = Module['__unityIdbfsMount'];
      if (mountRoot && mountRoot.mount && mountRoot.mount.opts) {
        return mountRoot.mount.opts.autoPersist ? 1 : 0;
      }

      return Module['autoSyncPersistentDataPath'] ? 1 : 0;
    } catch (error) {
      return 0;
    }
  },

  $CoreAiIdbfsSyncActivity__deps: ['$IDBFS'],
  $CoreAiIdbfsSyncActivity__postset: 'CoreAiIdbfsSyncActivity.install();',
  $CoreAiIdbfsSyncActivity: {
    active: 0,
    started: false,
    observedAutoMount: false,
    faulted: false,
    wrapper: null,
    free: null,
    makeSlot: function () {
      var slot = { target: null, sequence: 0, next: null, finish: null };
      slot.finish = CoreAiIdbfsSyncActivity.complete.bind(null, slot);
      return slot;
    },
    complete: function (slot, error) {
      var activity = CoreAiIdbfsSyncActivity;
      var target = slot.target;
      if (!target) return;
      slot.target = null;
      try {
        target(error);
      } finally {
        activity.active--;
        slot.next = activity.free;
        activity.free = slot;
      }
    },
    install: function () {
      // WHY: install before Unity hydrates its mounts. Every engine or host IDBFS sync
      // uses the same counter, including restores and overlapping requests.
      var original = IDBFS.syncfs;
      if (typeof original !== 'function') return;
      var activity = CoreAiIdbfsSyncActivity;
      activity.free = activity.makeSlot();
      activity.free.next = activity.makeSlot();
      activity.wrapper = function (mount, populate, callback) {
        // WHY: IDBFS completes through a one-shot callback with no mount argument.
        // Each concurrent request needs its own reusable completion slot.
        var slot = activity.free;
        if (slot) activity.free = slot.next;
        else slot = activity.makeSlot();
        slot.next = null;
        slot.target = callback;
        var sequence = ++slot.sequence;
        activity.started = true;
        activity.active++;
        if (mount && mount.opts && mount.opts.autoPersist) activity.observedAutoMount = true;
        try {
          return original.call(this, mount, populate, slot.finish);
        } catch (error) {
          if (slot.sequence === sequence && slot.target) {
            slot.target = null;
            activity.active--;
            activity.faulted = true;
          }
          throw error;
        }
      };
      IDBFS.syncfs = activity.wrapper;
    }
  },

  CoreAi_PersistFsCanPruneAtStartup__deps: ['$UTF8ToString', '$CoreAiIdbfsSyncActivity'],
  CoreAi_PersistFsCanPruneAtStartup: function (pointer) {
    try {
      var activity = CoreAiIdbfsSyncActivity;
      var preSync = Module['coreAiStartupFilesArePreSync'];
      if (activity.started || typeof preSync !== 'function') return 0;
      var path = UTF8ToString(pointer);
      var opened = Module['__coreAiPrunedStartupPaths'] ||
        (Module['__coreAiPrunedStartupPaths'] = Object.create(null));
      if (opened[path]) return 0;
      // WHY: a backend outside IDBFS must attest that it hydrated the files and has
      // not started any sync. Check again in case the host callback issued an IDBFS sync.
      if (preSync(path) !== true || activity.started) return 0;
      opened[path] = true;
      return 1;
    } catch (error) {
      return 0;
    }
  },

  CoreAi_PersistFsCanObservePath__deps: ['$FS', '$UTF8ToString', '$CoreAiIdbfsSyncActivity'],
  CoreAi_PersistFsCanObservePath: function (pointer) {
    try {
      var mount = FS.lookupPath(UTF8ToString(pointer)).node.mount;
      return mount && mount.type === IDBFS && mount.opts && mount.opts.autoPersist &&
        IDBFS.syncfs === CoreAiIdbfsSyncActivity.wrapper && !CoreAiIdbfsSyncActivity.faulted ? 1 : 0;
    } catch (error) {
      return 0;
    }
  },

  CoreAi_PersistFsWriteStamp__deps: ['$FS', '$IDBFS', '$UTF8ToString'],
  CoreAi_PersistFsWriteStamp: function (storagePointer, stampPointer, stamp, companionPointer) {
    try {
      var storagePath = UTF8ToString(storagePointer);
      var mount = FS.lookupPath(storagePath, { parent: true }).node.mount;
      if (!mount || mount.type !== IDBFS || typeof mount.mountpoint !== 'string') return -1;
      var stampPath = UTF8ToString(stampPointer);
      var companionPath = companionPointer ? UTF8ToString(companionPointer) : null;
      var mountPrefix = mount.mountpoint + '/';
      if (storagePath.indexOf(mountPrefix) !== 0 || stampPath.indexOf(mountPrefix) !== 0 ||
          (companionPath && companionPath.indexOf(mountPrefix) !== 0)) return -1;

      // WHY: checkpoint paths are create-once and the active journal appends to its prefix.
      // Retain the MEMFS buffers and their written lengths so registering a receipt never copies the world.
      var inputs = [storagePath];
      if (companionPath) inputs.push(companionPath);
      var files = inputs.map(function (path) {
        var local = FS.analyzePath(path);
        if (!local.exists) return { path: path, length: -1 };
        var node = local.object;
        if (!FS.isFile(node.mode) || !Number.isSafeInteger(node.usedBytes)) throw new Error('Invalid receipt file');
        return { path: path, length: node.usedBytes, bytes: node.contents };
      });

      // WHY: IDBFS compares millisecond mtimes. Fast journal appends and stamp rewrites
      // need distinct timestamps even if they land in the same JS tick.
      var time = Math.max(Date.now(), FS.stat(storagePath).mtime.getTime());
      if (FS.analyzePath(stampPath).exists)
        time = Math.max(time, FS.stat(stampPath).mtime.getTime() + 1);
      FS.utime(storagePath, time, time);
      FS.writeFile(stampPath, String(stamp));
      FS.utime(stampPath, time, time);
      var reads = Module['__coreAiStampReads'] || (Module['__coreAiStampReads'] = Object.create(null));
      reads[stampPath] = { expected: stamp, files: files, mount: mount, value: 0, pending: false, nextRead: 0 };
      return 1;
    } catch (error) {
      return 0;
    }
  },

  CoreAi_PersistFsFlushPending__deps: ['$CoreAiIdbfsSyncActivity'],
  CoreAi_PersistFsFlushPending: function () {
    var activity = CoreAiIdbfsSyncActivity;
    if (activity.active > 0) return 1;
    if (activity.faulted || !activity.observedAutoMount || IDBFS.syncfs !== activity.wrapper) return -1;
    // WHY: a queued timer cannot enumerate paths until the current synchronous cleanup returns.
    return 0;
  },

  // WHY: In Unity's prejs/IdbFs.js the engine mounts IDBFS on __unityIdbfsMount.
  // Emscripten's libidbfs.js uses mount.mountpoint as the DB name and stores an absolute path
  // as the key of DB_STORE_NAME, with the file's bytes in entry.contents.
  CoreAi_PersistFsReadStamp__deps: ['$IDBFS', '$UTF8ToString'],
  CoreAi_PersistFsReadStamp: function (pathPointer) {
    try {
      var path = UTF8ToString(pathPointer);
      var reads = Module['__coreAiStampReads'];
      var probe = reads && reads[path];
      if (!probe) return -1;
      var mount = probe.mount;
      if (!mount || typeof mount.mountpoint !== 'string' || path.indexOf(mount.mountpoint + '/') !== 0 ||
          !IDBFS.indexedDB() || typeof IDBFS.getDB !== 'function' || !IDBFS.DB_STORE_NAME) {
        return -1;
      }

      var now = Date.now();
      // WHY: a committed stamp can be observed even while other paths keep the mount busy.
      if (probe.pending || now < probe.nextRead) return probe.value;

      probe.pending = true;
      probe.nextRead = now + 250;
      var finish = function (value) {
        probe.pending = false;
        if (value !== undefined) probe.value = value;
      };
      try {
        IDBFS.getDB(mount.mountpoint, function (error, db) {
          if (error) {
            var blocked = error.name === 'SecurityError' || error.name === 'InvalidStateError' ||
              error.name === 'NotSupportedError' || error.name === 'VersionError';
            finish(blocked ? -1 : undefined);
            return;
          }
          if (!db || !db.objectStoreNames.contains(IDBFS.DB_STORE_NAME)) {
            finish(-1);
            return;
          }

          try {
            var transaction = db.transaction([IDBFS.DB_STORE_NAME], 'readonly');
            var store = transaction.objectStore(IDBFS.DB_STORE_NAME);
            var request = store.get(path);
            var fileReads = probe.files.map(function (file) { return store.get(file.path); });
            transaction.oncomplete = function () {
              var bytes = request.result && request.result.contents;
              if (!bytes || bytes.length === 0 || bytes.length > 16) { finish(0); return; }
              var value = 0;
              for (var i = 0; i < bytes.length; i++) {
                var digit = bytes[i] - 48;
                if (digit < 0 || digit > 9) { finish(0); return; }
                value = value * 10 + digit;
              }
              if (value !== probe.expected || !Number.isSafeInteger(value)) { finish(0); return; }

              for (var index = 0; index < fileReads.length; index++) {
                var entry = fileReads[index].result;
                var length = probe.files[index].length;
                if ((length < 0 && entry !== undefined) ||
                    (length >= 0 && (!entry || !entry.contents || entry.contents.length !== length))) {
                  finish(0);
                  return;
                }
              }

              // WHY: compare the transaction's consistent read in bounded turns, outside the live transaction.
              // A newer receipt retires this comparison and releases its buffers on the next turn.
              var fileIndex = 0;
              var offset = 0;
              var compareSlice = function () {
                if (reads[path] !== probe) return;
                var budget = 64 * 1024;
                while (fileIndex < fileReads.length && budget > 0) {
                  var expected = probe.files[fileIndex];
                  var end = Math.min(expected.length, offset + budget);
                  if (expected.length > 0) {
                    var actual = fileReads[fileIndex].result.contents;
                    for (var pos = offset; pos < end; pos++) {
                      if (actual[pos] !== expected.bytes[pos]) { finish(0); return; }
                    }
                    budget -= end - offset;
                  }
                  if (end >= expected.length) { fileIndex++; offset = 0; }
                  else offset = end;
                }
                if (fileIndex === fileReads.length) finish(value);
                else setTimeout(compareSlice, 0);
              };
              compareSlice();
            };
            transaction.onabort = function () { finish(); };
          } catch (error) {
            finish(-1);
          }
        });
      } catch (error) {
        finish(-1);
      }
      return probe.value;
    } catch (error) {
      return -1;
    }
  },

  CoreAi_PersistFsForgetStamp__deps: ['$UTF8ToString'],
  CoreAi_PersistFsForgetStamp: function (pathPointer) {
    var reads = Module['__coreAiStampReads'];
    if (reads) delete reads[UTF8ToString(pathPointer)];
  },

  CoreAi_PersistFsEstimate: function (usagePtr, quotaPtr) {
    try {
      if (!navigator.storage || typeof navigator.storage.estimate !== 'function') return 0;
      var estimate = Module['__coreAiStorageEstimate'] ||
        (Module['__coreAiStorageEstimate'] = { usage: 0, quota: 0, pending: false, nextRead: 0 });
      var now = Date.now();
      if (!estimate.pending && now >= estimate.nextRead) {
        estimate.nextRead = now + 2000;
        navigator.storage.estimate().then(function (result) {
          estimate.pending = false;
          estimate.usage = Number.isFinite(result.usage) ? result.usage : 0;
          estimate.quota = Number.isFinite(result.quota) ? result.quota : 0;
        }, function () {
          estimate.pending = false;
          estimate.quota = 0;
        });
        estimate.pending = true;
      }

      if (estimate.quota <= 0) return 0;
      HEAPF64[usagePtr >>> 3] = estimate.usage;
      HEAPF64[quotaPtr >>> 3] = estimate.quota;
      return 1;
    } catch (error) {
      return 0;
    }
  },

  // Turns the browser's "Leave site?" confirmation on (1) or off (0).
  // WHY: added and removed, because a beforeunload listener keeps a page out of the browser's back-forward
  // cache, so it is only there while unsaved work is.
  CoreAi_SetLeaveGuard: function (on) {
    try {
      var guard = Module['__coreAiLeaveGuard'];
      if (!guard) {
        guard = {
          armed: false,
          handler: function (event) {
            event.preventDefault();
            event.returnValue = '';
            return '';
          }
        };
        Module['__coreAiLeaveGuard'] = guard;
      }

      if (on && !guard.armed) {
        window.addEventListener('beforeunload', guard.handler);
        guard.armed = true;
      } else if (!on && guard.armed) {
        window.removeEventListener('beforeunload', guard.handler);
        guard.armed = false;
      }
    } catch (error) {
    }
  },

  // Returns how many other pages of this origin run CoreAI now (0 when none is seen or the browser has no
  // BroadcastChannel). Pages announce themselves on the first call, every 30 s and on pagehide; one not heard
  // for two minutes no longer counts.
  // WHY: every page of an origin shares one IndexedDB copy of persistentDataPath, and each page's persist
  // writes its own view of the whole folder and removes the files it does not have, so two open pages
  // overwrite each other's saves. WHY two minutes: a long-hidden tab's timers may run only once a minute.
  CoreAi_OtherPagesSharingStorage: function () {
    try {
      var pages = Module['__coreAiPages'];
      if (!pages) {
        pages = { id: Math.random().toString(36).slice(2) + Date.now().toString(36), seen: {} };
        Module['__coreAiPages'] = pages;
        if (typeof BroadcastChannel === 'undefined') {
          return 0;
        }

        var channel = new BroadcastChannel('coreai-persistent-data');
        pages.channel = channel;
        channel.onmessage = function (event) {
          var message = event.data;
          if (!message || typeof message['id'] !== 'string' || message['id'] === pages.id) {
            return;
          }

          if (message['kind'] === 'bye') {
            delete pages.seen[message['id']];
            return;
          }

          pages.seen[message['id']] = Date.now();
          if (message['kind'] === 'hello') {
            channel.postMessage({ 'kind': 'here', 'id': pages.id });
          }
        };
        channel.postMessage({ 'kind': 'hello', 'id': pages.id });
        setInterval(function () {
          try {
            channel.postMessage({ 'kind': 'here', 'id': pages.id });
          } catch (error) {
          }
        }, 30000);
        window.addEventListener('pagehide', function () {
          try {
            channel.postMessage({ 'kind': 'bye', 'id': pages.id });
          } catch (error) {
          }
        });
      }

      var now = Date.now();
      var count = 0;
      for (var id in pages.seen) {
        if (Object.prototype.hasOwnProperty.call(pages.seen, id)) {
          if (now - pages.seen[id] > 120000) {
            delete pages.seen[id];
          } else {
            count++;
          }
        }
      }

      return count;
    } catch (error) {
      return 0;
    }
  }
});
