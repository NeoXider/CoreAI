mergeInto(LibraryManager.library, {
  CoreAiShaderLoaderProgress__deps: ['$UTF8ToString'],
  CoreAiShaderLoaderProgress: function (stage, progress, text) {
    if (typeof window !== "undefined" && window.coreaiPage &&
        typeof window.coreaiPage.setShaderLoaderProgress === "function") {
      window.coreaiPage.setShaderLoaderProgress(stage, progress, text ? UTF8ToString(text) : "");
    }
  },
  CoreAiMarkCharacterStanding: function () {
    if (typeof performance !== "undefined" && typeof performance.mark === "function") {
      performance.mark("coreai:character-standing");
    }
  }
});
