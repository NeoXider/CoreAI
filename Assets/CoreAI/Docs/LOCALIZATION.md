# Localization

CoreAI ships its own UI text in English and gives the host a runtime API for other languages.
Nothing in the framework is tied to a particular language, and a host can replace the localizer
without editing package code.

## String tables

`CoreAI.Localization.CoreAiLocalization` lives in the engine-free core assembly, so it works in a
plain .NET host, in Unity and in a player build.

```csharp
using CoreAI.Localization;
using System.Collections.Generic;

CoreAiLocalization localization = CoreAiLocalization.Current;

localization.RegisterLocale(localeId: "ru-ru", strings: new Dictionary<string, string>
{
    [CoreAiStringKeys.ChatSessionNew] = "Новая сессия: предыдущий разговор не восстановлен.",
    [CoreAiStringKeys.HubPageWorld] = "Мир"
});
localization.SetRobloxLocaleId(localeId: "ru-ru"); // also selects ru-ru when that table exists
localization.SetActiveLocale(localeId: "en-us");   // a host can pick a table independently
```

`Get(key, fallback)` looks in the active table, then in the built-in English table, then in
`fallback`, then returns the key. A partial translation therefore never removes a label.
`Format(key, fallback, arguments)` uses invariant numeric formatting. `LocaleChanged` fires after
every runtime change; `CurrentChanged` fires when the shared instance is replaced. A created caption
can follow both through `LocalizedCaption`, which applies the current text immediately and
unsubscribes on `Dispose` — Hub pages use it for their tab titles and built-in labels.
`CoreAiLocalization.Current` is replaceable: a game may compose its own instance and pass it to the
blocks it uses.

The built-in keys are listed in `CoreAiStringKeys`: chat session notices and role errors, the
built-in slash-command replies, Hub page names and widget captions, and chat panel/overlay
captions. Every key has an English default in `EnglishDefaults`.

## Roblox API parity

`game:GetService("LocalizationService")` resolves a real service. Hosts set its two properties at
runtime, scripts read them, and both default to `"en-us"`:

```lua
local service = game:GetService("LocalizationService")
local locale = service.RobloxLocaleId
local system = service.SystemLocaleId
```

From C# the same values are `RbxLocalizationService.RobloxLocaleId` and `.SystemLocaleId`, backed by
the one store above: setting either through the service calls the same `CoreAiLocalization` API, and
Lua reads the live value. They are read-only to scripts, as in Roblox, and are not replicated or
saved in a world snapshot: each side sets its own locale. `CoreAiLocalization.SetRobloxLocaleId` and
`SetSystemLocaleId` are the host-facing runtime APIs.

## Block World help panel

`blockworld_hud.lua` keeps the twenty-line key legend in two tables, English and Russian. It picks
one when the mod loads and re-reads `RobloxLocaleId` on each heartbeat, so setting `"ru-ru"`
translates the panel in a running world; setting `"en-us"` restores it. Other locales fall back to
English.
