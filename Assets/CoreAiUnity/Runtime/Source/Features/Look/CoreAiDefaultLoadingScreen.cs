using System;
using System.Diagnostics;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace CoreAI.Look
{
    /// <summary>
    /// The platform's default loading screen: on WebGL the CoreAI page loader, which covers the canvas from the
    /// download through shader warm-up and the game scene. A game that builds its first view behind it holds it, so
    /// the player sees one loader instead of two, reports what it is doing on the same bar, and Lua
    /// <c>ReplicatedFirst:RemoveDefaultLoadingScreen()</c> removes it as in Roblox. A hold always ends: at the latest
    /// <see cref="LiftIfOverdue"/> removes it after <see cref="MaxHoldSeconds"/>, as Roblox removes its default screen
    /// a while after load regardless. A hold that reaches a page loader which has already lifted is ignored there: the
    /// loader is never shown twice. Native players and the Editor have no page loader; the calls only change the state
    /// below.
    /// </summary>
    public static class CoreAiDefaultLoadingScreen
    {
        /// <summary>The page stage of a game holding the default loading screen (1 is shaders, 2 the scene).</summary>
        public const int GameStage = 3;

        /// <summary>The stage text a hold shows until the game reports its own.</summary>
        public const string DefaultHoldText = "Preparing the game";

        /// <summary>The default hard ceiling of a hold, in seconds.</summary>
        public const double DefaultMaxHoldSeconds = 60d;

        /// <summary>The largest hard ceiling <see cref="MaxHoldSeconds"/> accepts, in seconds (ten minutes).</summary>
        public const double MaxHoldSecondsLimit = 600d;

        private static bool _hostHold;
        private static string _text;
        private static float _progress = -1f;
        private static long _heldSince;
        private static double _maxHoldSeconds = DefaultMaxHoldSeconds;

        /// <summary>
        /// The hard ceiling of a hold in seconds: <see cref="LiftIfOverdue"/> removes a screen held this long even
        /// when the game never says it is ready. Changeable at runtime; clamped to 0 to <see cref="MaxHoldSecondsLimit"/>
        /// (infinity included), and NaN restores the default.
        /// </summary>
        public static double MaxHoldSeconds
        {
            get => _maxHoldSeconds;
            set => _maxHoldSeconds = double.IsNaN(d: value)
                ? DefaultMaxHoldSeconds
                : Math.Max(val1: 0d, val2: Math.Min(val1: MaxHoldSecondsLimit, val2: value));
        }

        /// <summary>Seconds since <see cref="Hold"/>; zero when the screen is not held.</summary>
        public static double HeldSeconds =>
            IsHeld ? (Stopwatch.GetTimestamp() - _heldSince) / (double)Stopwatch.Frequency : 0d;

        /// <summary>True between <see cref="Hold"/> and <see cref="Remove"/>.</summary>
        public static bool IsHeld { get; private set; }

        /// <summary>True once the running game removed the default loading screen.</summary>
        public static bool IsRemoved { get; private set; }

        /// <summary>The stage text the held screen shows now; null when it is not held.</summary>
        public static string HeldText => IsHeld ? _text : null;

        /// <summary>The game's own progress (0 to 1) the held screen shows now; negative when it is not held.</summary>
        public static float HeldProgress => IsHeld ? _progress : -1f;

        /// <summary>
        /// The page's one loading bar (0 to 1) at a stage's progress: the download fills the first 60 %, shader
        /// warm-up (stage 1) 60-85 %, the game scene (stage 2) 85-95 %, a holding game (stage 3) the rest.
        /// Stage 0 is the full bar.
        /// </summary>
        public static float BarProgress(int stage, float progress)
        {
            float done = Clamp(progress: progress);
            switch (stage)
            {
                case 1: return 0.6f + done * 0.25f;
                case 2: return 0.85f + done * 0.1f;
                case GameStage: return 0.95f + done * 0.05f;
                default: return 1f;
            }
        }

        /// <summary>
        /// Keeps the default loading screen up after the game scene opens, until <see cref="Remove"/>. Call it before
        /// the scene finishes loading (a scene component's Awake). Returns true only when this call took the hold:
        /// false when the screen is already held by someone else or was removed, and then the caller owns nothing.
        /// </summary>
        public static bool Hold()
        {
            if (IsRemoved || IsHeld) return false;
            IsHeld = true;
            _heldSince = Stopwatch.GetTimestamp();
            _text = DefaultHoldText;
            _progress = 0f;
            PublishStage(stage: GameStage, progress: BarProgress(stage: GameStage, progress: 0f), text: _text);
            return true;
        }

        /// <summary>Holds the host page overlay independently of the Roblox default screen.</summary>
        public static bool HoldForHost()
        {
            if (!Hold()) return false;
            _hostHold = true;
            return true;
        }

        /// <summary>Ends the host overlay and clears the underlying default screen.</summary>
        public static void ReleaseHostHold()
        {
            if (!_hostHold) return;
            _hostHold = false;
            IsRemoved = true;
            HideOverlay();
        }

        /// <summary>
        /// Removes a hold older than <see cref="MaxHoldSeconds"/> and returns true; the holder calls it every frame,
        /// which costs one clock read while held and nothing after.
        /// </summary>
        public static bool LiftIfOverdue()
        {
            if (!IsHeld || HeldSeconds < _maxHoldSeconds) return false;
            if (_hostHold) ReleaseHostHold();
            else Remove();
            return true;
        }

        /// <summary>
        /// Shows the holding game's own stage, such as "Building the world 2 of 4", and its progress (0 to 1).
        /// A repeated value sends nothing; ignored when the screen is not held.
        /// </summary>
        public static void Report(string text, float progress)
        {
            if (!IsHeld) return;
            string shown = string.IsNullOrWhiteSpace(value: text) ? DefaultHoldText : text;
            float done = Clamp(progress: progress);
            if (done == _progress && string.Equals(a: shown, b: _text, comparisonType: StringComparison.Ordinal)) return;
            _text = shown;
            _progress = done;
            PublishStage(stage: GameStage, progress: BarProgress(stage: GameStage, progress: done), text: shown);
        }

        /// <summary>Mirror of Roblox <c>ReplicatedFirst:RemoveDefaultLoadingScreen()</c>; repeated calls do nothing.</summary>
        public static void Remove()
        {
            if (IsRemoved) return;
            IsRemoved = true;
            if (!_hostHold) HideOverlay();
        }

        private static void HideOverlay()
        {
            IsHeld = false;
            _text = null;
            _progress = -1f;
            PublishStage(stage: 0, progress: 1f, text: null);
        }

        /// <summary>Marks the first grounded character on the WebGL page's navigation clock.</summary>
        public static void MarkCharacterStanding()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            CoreAiMarkCharacterStanding();
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern void CoreAiMarkCharacterStanding();
#endif

        /// <summary>Forgets the hold and the removal: a new play session (Enter Play Mode without domain reload).</summary>
        public static void ResetState()
        {
            _hostHold = false;
            IsHeld = false;
            IsRemoved = false;
            _maxHoldSeconds = DefaultMaxHoldSeconds;
            _text = null;
            _progress = -1f;
        }

        /// <summary>
        /// Sends one stage to the page loader (<c>coreaiPage.setShaderLoaderProgress</c>): 0 lifts it, 1 and 2 are
        /// the shader warm-up, <see cref="GameStage"/> a holding game. <paramref name="progress"/> is the bar position.
        /// </summary>
        internal static void PublishStage(int stage, float progress, string text)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            CoreAiShaderLoaderProgress(stage: stage, progress: progress, text: text);
#endif
        }

        private static float Clamp(float progress) =>
            float.IsNaN(f: progress) ? 0f : Math.Max(val1: 0f, val2: Math.Min(val1: 1f, val2: progress));

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern void CoreAiShaderLoaderProgress(int stage, float progress, string text);
#endif
    }
}
