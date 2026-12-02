using UnityEngine;

namespace CoreAI.Look
{
    /// <summary>Tonemapping curve of the default look.</summary>
    public enum CoreAiLookTonemapping
    {
        /// <summary>No tonemapping: HDR values clip at 1.</summary>
        None = 0,

        /// <summary>Neutral curve: keeps hues, compresses highlights gently.</summary>
        Neutral = 1,

        /// <summary>ACES filmic curve: richer contrast, the default.</summary>
        Aces = 2
    }

    /// <summary>
    /// Plain look data: tonemapping, bloom and colour adjustments, sky, ambient, reflection and fog.
    /// It holds no scene references; the applier builds the Volume profile and the sky material from these
    /// values at runtime. Every default lives in code, so a fresh project gets the look without any
    /// asset; create one (Assets/Create/CoreAI/Graphics/Look Profile) only to override values.
    /// </summary>
    [CreateAssetMenu(fileName = "CoreAiLookProfile", menuName = "CoreAI/Graphics/Look Profile")]
    public sealed class CoreAiLookProfile : ScriptableObject
    {
        [Header(header: "Post-processing")]
        [Tooltip(tooltip: "Tonemapping curve applied to the HDR image.")]
        [SerializeField]
        private CoreAiLookTonemapping tonemapping = CoreAiLookTonemapping.Aces;

        [Tooltip(tooltip: "Bloom strength. Only pixels brighter than the threshold bloom, so Neon glows and plain " +
                          "lit surfaces do not.")]
        [Min(min: 0f)]
        [SerializeField]
        private float bloomIntensity = 0.5f;

        [Tooltip(tooltip: "Brightness above which a pixel blooms. Keep it at or above 1 so only HDR surfaces bloom.")]
        [Min(min: 0f)]
        [SerializeField]
        private float bloomThreshold = 1f;

        [Tooltip(tooltip: "How far bloom spreads, 0..1.")]
        [Range(min: 0f, max: 1f)]
        [SerializeField]
        private float bloomScatter = 0.6f;

        [Tooltip(tooltip: "Exposure shift in EV applied after tonemapping.")]
        [SerializeField]
        private float postExposure = 0.15f;

        [Tooltip(tooltip: "Contrast adjustment, -100..100.")]
        [Range(min: -100f, max: 100f)]
        [SerializeField]
        private float contrast = 14f;

        [Tooltip(tooltip: "Saturation adjustment, -100..100.")]
        [Range(min: -100f, max: 100f)]
        [SerializeField]
        private float saturation = 12f;

        [Header(header: "Sky")]
        [Tooltip(tooltip: "Optional skybox material. Empty builds a procedural sky from the values below.")]
        [SerializeField]
        private Material skyboxMaterial;

        [Tooltip(tooltip: "Procedural sky tint.")]
        [SerializeField]
        private Color skyTint = new(r: 0.52f, g: 0.58f, b: 0.66f, a: 1f);

        [Tooltip(
            tooltip: "Procedural sky ground colour below the horizon, used while the ground does not follow the haze.")]
        [SerializeField]
        private Color skyGroundColor = new(r: 0.38f, g: 0.36f, b: 0.34f, a: 1f);

        [Tooltip(
            tooltip: "Recolour the procedural sky below the horizon as the sun moves, so it continues the haze above " +
                     "the horizon instead of drawing a brown floor past the edge of the world.")]
        [SerializeField]
        private bool skyGroundFollowsHaze = true;

        [Tooltip(tooltip: "Procedural sky sun disc size.")]
        [Range(min: 0f, max: 1f)]
        [SerializeField]
        private float skySunSize = 0.035f;

        [Tooltip(tooltip: "Procedural sky atmosphere thickness.")]
        [Range(min: 0f, max: 5f)]
        [SerializeField]
        private float skyAtmosphereThickness = 0.9f;

        [Tooltip(tooltip: "Procedural sky exposure.")]
        [Range(min: 0f, max: 8f)]
        [SerializeField]
        private float skyExposure = 1.25f;

        [Header(header: "Ambient and reflection")]
        [Tooltip(tooltip: "Ambient intensity while the sky lights the scene.")]
        [Range(min: 0f, max: 8f)]
        [SerializeField]
        private float ambientIntensity = 1f;

        [Tooltip(tooltip: "Environment reflection intensity.")]
        [Range(min: 0f, max: 1f)]
        [SerializeField]
        private float reflectionIntensity = 1f;

        [Tooltip(tooltip: "Render a sky-only realtime reflection probe after the sky changes, so metals reflect the " +
                          "sky in a built player.")]
        [SerializeField]
        private bool realtimeReflectionProbe = true;

        [Tooltip(tooltip: "Cubemap face size of that reflection probe.")]
        [SerializeField]
        private int reflectionProbeResolution = 128;

        [Tooltip(tooltip: "Ambient sky colour used while the sky is switched off.")]
        [SerializeField]
        private Color flatAmbientSky = new(r: 0.55f, g: 0.6f, b: 0.68f, a: 1f);

        [Tooltip(tooltip: "Ambient horizon colour used while the sky is switched off.")]
        [SerializeField]
        private Color flatAmbientEquator = new(r: 0.45f, g: 0.46f, b: 0.48f, a: 1f);

        [Tooltip(tooltip: "Ambient ground colour used while the sky is switched off.")]
        [SerializeField]
        private Color flatAmbientGround = new(r: 0.3f, g: 0.29f, b: 0.28f, a: 1f);

        [Header(header: "Fog")]
        [Tooltip(tooltip: "Fog colour, used while the fog does not follow the haze.")]
        [SerializeField]
        private Color fogColor = new(r: 0.66f, g: 0.74f, b: 0.82f, a: 1f);

        [Tooltip(
            tooltip:
            "With the procedural sky, take the fog colour from the sky's haze at the horizon as the sun moves, " +
            "so distant ground fades into the sky behind it by day and goes dark at night.")]
        [SerializeField]
        private bool fogFollowsHaze = true;

        [Tooltip(
            tooltip:
            "While fog is on, paint the fog colour below the horizon and in a band above it (a dome just inside " +
            "the far plane), so fully fogged land and the sky behind it are one colour and the world's edge " +
            "cannot be seen.")]
        [SerializeField]
        private bool horizonFollowsFog = true;

        [Tooltip(
            tooltip: "As the sun nears and passes the horizon, draw the procedural sky with a thinner, blue-violet " +
                     "atmosphere, so twilight is a dusky blue over the warm horizon instead of olive.")]
        [SerializeField]
        private bool twilightSky = true;

        [Tooltip(tooltip: "Fog falloff.")]
        [SerializeField]
        private FogMode fogMode = FogMode.ExponentialSquared;

        [Tooltip(tooltip: "Exponential fog density per metre.")]
        [Min(min: 0f)]
        [SerializeField]
        private float fogDensity = 0.006f;

        [Tooltip(tooltip: "Linear fog start distance in metres.")]
        [Min(min: 0f)]
        [SerializeField]
        private float fogStartDistance = 30f;

        [Tooltip(tooltip: "Linear fog end distance in metres.")]
        [Min(min: 0f)]
        [SerializeField]
        private float fogEndDistance = 300f;

        /// <summary>Tonemapping curve.</summary>
        public CoreAiLookTonemapping Tonemapping
        {
            get => tonemapping;
            set => tonemapping = value;
        }

        /// <summary>Bloom strength.</summary>
        public float BloomIntensity
        {
            get => bloomIntensity;
            set => bloomIntensity = Mathf.Max(a: 0f, b: value);
        }

        /// <summary>Brightness above which a pixel blooms.</summary>
        public float BloomThreshold
        {
            get => bloomThreshold;
            set => bloomThreshold = Mathf.Max(a: 0f, b: value);
        }

        /// <summary>Bloom spread, 0..1.</summary>
        public float BloomScatter
        {
            get => bloomScatter;
            set => bloomScatter = Mathf.Clamp01(value: value);
        }

        /// <summary>Exposure shift in EV.</summary>
        public float PostExposure
        {
            get => postExposure;
            set => postExposure = value;
        }

        /// <summary>Contrast adjustment, -100..100.</summary>
        public float Contrast
        {
            get => contrast;
            set => contrast = Mathf.Clamp(value: value, min: -100f, max: 100f);
        }

        /// <summary>Saturation adjustment, -100..100.</summary>
        public float Saturation
        {
            get => saturation;
            set => saturation = Mathf.Clamp(value: value, min: -100f, max: 100f);
        }

        /// <summary>Optional skybox material; null builds the procedural sky.</summary>
        public Material SkyboxMaterial
        {
            get => skyboxMaterial;
            set => skyboxMaterial = value;
        }

        /// <summary>Procedural sky tint.</summary>
        public Color SkyTint
        {
            get => skyTint;
            set => skyTint = value;
        }

        /// <summary>Procedural sky ground colour.</summary>
        public Color SkyGroundColor
        {
            get => skyGroundColor;
            set => skyGroundColor = value;
        }

        /// <summary>
        /// True: the procedural sky's colour below the horizon is recomputed from the sun's position so it continues
        /// the haze above the horizon (<see cref="SkyGroundColor"/> is then unused).
        /// </summary>
        public bool SkyGroundFollowsHaze
        {
            get => skyGroundFollowsHaze;
            set => skyGroundFollowsHaze = value;
        }

        /// <summary>
        /// True: with the procedural sky, the fog takes the sky's haze colour at the horizon as the sun moves
        /// (<see cref="FogColor"/> is then unused).
        /// </summary>
        public bool FogFollowsHaze
        {
            get => fogFollowsHaze;
            set => fogFollowsHaze = value;
        }

        /// <summary>
        /// True: while fog is on, the fog colour (whoever owns the fog) covers the sky below the horizon and fades out
        /// over a band above it, so the edge of a fogged world disappears into the sky.
        /// </summary>
        public bool HorizonFollowsFog
        {
            get => horizonFollowsFog;
            set => horizonFollowsFog = value;
        }

        /// <summary>
        /// True: from a sun about ten degrees high down to night, the procedural sky's tint and atmosphere thickness
        /// move from <see cref="SkyTint"/> and <see cref="SkyAtmosphereThickness"/> to a thinner, blue-violet
        /// twilight (<c>ProceduralSkyHaze.TwilightSky</c>); the day sky and the fog's haze are unchanged.
        /// </summary>
        public bool TwilightSky
        {
            get => twilightSky;
            set => twilightSky = value;
        }

        /// <summary>Procedural sky sun disc size.</summary>
        public float SkySunSize
        {
            get => skySunSize;
            set => skySunSize = Mathf.Clamp01(value: value);
        }

        /// <summary>Procedural sky atmosphere thickness.</summary>
        public float SkyAtmosphereThickness
        {
            get => skyAtmosphereThickness;
            set => skyAtmosphereThickness = Mathf.Clamp(value: value, min: 0f, max: 5f);
        }

        /// <summary>Procedural sky exposure.</summary>
        public float SkyExposure
        {
            get => skyExposure;
            set => skyExposure = Mathf.Clamp(value: value, min: 0f, max: 8f);
        }

        /// <summary>Ambient intensity while the sky lights the scene.</summary>
        public float AmbientIntensity
        {
            get => ambientIntensity;
            set => ambientIntensity = Mathf.Clamp(value: value, min: 0f, max: 8f);
        }

        /// <summary>Environment reflection intensity.</summary>
        public float ReflectionIntensity
        {
            get => reflectionIntensity;
            set => reflectionIntensity = Mathf.Clamp01(value: value);
        }

        /// <summary>Whether a sky-only realtime reflection probe is rendered after sky changes.</summary>
        public bool RealtimeReflectionProbe
        {
            get => realtimeReflectionProbe;
            set => realtimeReflectionProbe = value;
        }

        /// <summary>Cubemap face size of the reflection probe, clamped to 16..2048.</summary>
        public int ReflectionProbeResolution
        {
            get => Mathf.Clamp(value: Mathf.ClosestPowerOfTwo(value: Mathf.Max(a: 16, b: reflectionProbeResolution)),
                min: 16, max: 2048);
            set => reflectionProbeResolution = value;
        }

        /// <summary>Ambient sky colour while the sky is off.</summary>
        public Color FlatAmbientSky
        {
            get => flatAmbientSky;
            set => flatAmbientSky = value;
        }

        /// <summary>Ambient horizon colour while the sky is off.</summary>
        public Color FlatAmbientEquator
        {
            get => flatAmbientEquator;
            set => flatAmbientEquator = value;
        }

        /// <summary>Ambient ground colour while the sky is off.</summary>
        public Color FlatAmbientGround
        {
            get => flatAmbientGround;
            set => flatAmbientGround = value;
        }

        /// <summary>Fog colour.</summary>
        public Color FogColor
        {
            get => fogColor;
            set => fogColor = value;
        }

        /// <summary>Fog falloff.</summary>
        public FogMode FogMode
        {
            get => fogMode;
            set => fogMode = value;
        }

        /// <summary>Exponential fog density per metre.</summary>
        public float FogDensity
        {
            get => fogDensity;
            set => fogDensity = Mathf.Max(a: 0f, b: value);
        }

        /// <summary>Linear fog start distance in metres.</summary>
        public float FogStartDistance
        {
            get => fogStartDistance;
            set => fogStartDistance = Mathf.Max(a: 0f, b: value);
        }

        /// <summary>Linear fog end distance in metres.</summary>
        public float FogEndDistance
        {
            get => fogEndDistance;
            set => fogEndDistance = Mathf.Max(a: 0f, b: value);
        }

        /// <summary>
        /// A transient profile carrying the code defaults. It is never saved into a scene or the project.
        /// </summary>
        public static CoreAiLookProfile CreateDefault()
        {
            CoreAiLookProfile profile = CreateInstance<CoreAiLookProfile>();
            profile.name = "CoreAiLookProfile (code defaults)";
            // WHY: DontSave would also keep a Play Mode instance alive after the session ends.
            profile.hideFlags = Application.isPlaying ? HideFlags.None : HideFlags.DontSave;
            return profile;
        }
    }
}
