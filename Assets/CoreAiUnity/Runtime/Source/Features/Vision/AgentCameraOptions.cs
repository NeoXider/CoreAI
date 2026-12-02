using System;

namespace CoreAI.Vision
{
    /// <summary>
    /// The rules of the agent camera, shared by <see cref="AgentCameraService"/> (capture rate limit, the free
    /// agent camera) and <see cref="AgentCameraRig"/> (field-of-view, pitch and orbit-distance limits). Create one
    /// with <see cref="CreateDefault"/>, change what the game needs and pass the same instance to both:
    /// <code>
    /// AgentCameraOptions options = AgentCameraOptions.CreateDefault();
    /// options.AllowFreeCamera = false;          // agents may only move cameras a designer marked
    /// options.MaxOrbitDistance = 200f;
    /// IAgentCameraService service = new AgentCameraService(options);
    /// </code>
    /// Values are read on every call, so changing them at runtime takes effect on the next tool call.
    /// </summary>
    public sealed class AgentCameraOptions
    {
        /// <summary>Default base name of the free agent camera GameObject; the role id is appended in parentheses.</summary>
        public const string DefaultFreeCameraName = "CoreAI Agent Camera";

        /// <summary>Minimum seconds between two captures of the same agent role; 0 or less turns the limit off.</summary>
        public double MinCaptureIntervalSeconds { get; set; } = AgentCameraService.DefaultMinCaptureIntervalSeconds;

        /// <summary>Realtime deadline for camera frame readback, observed by the player loop.</summary>
        public TimeSpan CaptureTimeout { get; set; } = TimeSpan.FromSeconds(value: 5d);

        /// <summary>
        /// When true (default), an agent that asks to move its own camera and has none gets a free camera created on
        /// demand: a new, disabled camera that starts at the main camera's pose and never renders to the screen.
        /// When false, agents may only move cameras a designer marked with <see cref="CoreAiAgentCamera"/>.
        /// </summary>
        public bool AllowFreeCamera { get; set; } = true;

        /// <summary>Base name of the free agent camera GameObject (<see cref="DefaultFreeCameraName"/> by default).</summary>
        public string FreeCameraName { get; set; } = DefaultFreeCameraName;

        /// <summary>Smallest vertical field of view, in degrees, an agent may set.</summary>
        public float MinFieldOfView { get; set; } = 10f;

        /// <summary>Largest vertical field of view, in degrees, an agent may set.</summary>
        public float MaxFieldOfView { get; set; } = 120f;

        /// <summary>Largest orbit pitch magnitude in degrees; kept below 90 so the view never flips over the pole.</summary>
        public float MaxPitch { get; set; } = 89f;

        /// <summary>Closest orbit distance in world units.</summary>
        public float MinOrbitDistance { get; set; } = 0.5f;

        /// <summary>Farthest orbit distance in world units.</summary>
        public float MaxOrbitDistance { get; set; } = 1000f;

        /// <summary>Orbit distance used when none is given and the camera sits on the pivot of a point target.</summary>
        public float DefaultOrbitDistance { get; set; } = 10f;

        /// <summary>A new instance with the shipped values.</summary>
        public static AgentCameraOptions CreateDefault()
        {
            return new AgentCameraOptions();
        }

        /// <summary>Clamps a field of view into <see cref="MinFieldOfView"/>..<see cref="MaxFieldOfView"/>.</summary>
        public float ClampFieldOfView(float degrees)
        {
            float min = Math.Max(val1: 1f, val2: Math.Min(val1: MinFieldOfView, val2: MaxFieldOfView));
            float max = Math.Min(val1: 179f, val2: Math.Max(val1: MinFieldOfView, val2: MaxFieldOfView));
            return Clamp(value: degrees, min: min, max: max);
        }

        /// <summary>Clamps a pitch into <c>-MaxPitch..MaxPitch</c> (<see cref="MaxPitch"/> itself capped at 89.9).</summary>
        public float ClampPitch(float degrees)
        {
            float limit = Math.Max(val1: 0f, val2: Math.Min(val1: 89.9f, val2: Math.Abs(value: MaxPitch)));
            return Clamp(value: degrees, min: -limit, max: limit);
        }

        /// <summary>Clamps an orbit distance into <see cref="MinOrbitDistance"/>..<see cref="MaxOrbitDistance"/>.</summary>
        public float ClampOrbitDistance(float distance)
        {
            float min = Math.Max(val1: 0.01f, val2: Math.Min(val1: MinOrbitDistance, val2: MaxOrbitDistance));
            float max = Math.Max(val1: min, val2: Math.Max(val1: MinOrbitDistance, val2: MaxOrbitDistance));
            return Clamp(value: distance, min: min, max: max);
        }

        private static float Clamp(float value, float min, float max)
        {
            if (float.IsNaN(f: value)) return min;

            return value < min ? min : value > max ? max : value;
        }
    }
}
