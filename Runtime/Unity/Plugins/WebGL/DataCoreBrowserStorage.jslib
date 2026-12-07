// Writes the in-memory file system back to IndexedDB (IDBFS) so DataCore's browser storage
// survives a page reload. Calls are coalesced: one sync at a time, one more queued if needed.
mergeInto(LibraryManager.library, {
  DataCore_SyncFs: function () {
    if (typeof FS === 'undefined' || !FS.syncfs) return;
    if (Module.dataCoreSyncing) { Module.dataCoreSyncAgain = true; return; }
    Module.dataCoreSyncing = true;
    var run = function () {
      FS.syncfs(false, function (err) {
        if (err) console.warn('DataCore: could not persist browser storage', err);
        if (Module.dataCoreSyncAgain) { Module.dataCoreSyncAgain = false; run(); }
        else Module.dataCoreSyncing = false;
      });
    };
    run();
  }
});
