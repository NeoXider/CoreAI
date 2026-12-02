using System;
using System.Collections.Generic;
using UnityEngine;

namespace CoreAI.Infrastructure.World
{
    /// <summary>Curated component catalog for component commands. This catalog intentionally avoids reflection.</summary>
    public static class CoreAiComponentCatalog
    {
        public const string SupportedTypes =
            "rigidbody, rigidbody2d, boxcollider, spherecollider, capsulecollider, meshcollider, light, " +
            "audiosource, camera, linerenderer, trailrenderer, textmesh, meshrenderer, particlesystem";

        private static readonly Dictionary<string, Entry> Entries = BuildEntries();

        public sealed class Entry
        {
            public Func<GameObject, Component> Get;
            public Func<GameObject, Component> Add;
            public Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> Setters;
            public Func<CoreAiComponentCommandEnvelope, CoreAiComponentCommandOptions, string> Validate;
        }

        public static bool TryGet(string typeName, out Entry entry)
        {
            string key = Normalize(value: typeName);
            return Entries.TryGetValue(key: key, value: out entry);
        }

        private static Dictionary<string, Entry> BuildEntries()
        {
            Dictionary<string, Entry> entries = new(comparer: StringComparer.Ordinal);

            Register<Rigidbody>(entries: entries, key: "rigidbody", setters: RigidbodySetters(), "rb");
            Register<Rigidbody2D>(entries: entries, key: "rigidbody2d", setters: Rigidbody2DSetters(), "rb2d");
            Register<BoxCollider>(entries: entries, key: "boxcollider", setters: BoxColliderSetters(), "box",
                "box collider");
            Register<SphereCollider>(entries: entries, key: "spherecollider", setters: SphereColliderSetters(),
                "sphere", "sphere collider");
            Register<CapsuleCollider>(entries: entries, key: "capsulecollider", setters: CapsuleColliderSetters(),
                "capsule",
                "capsule collider");
            Register<MeshCollider>(entries: entries, key: "meshcollider", setters: MeshColliderSetters(),
                "mesh collider");
            Register<Light>(entries: entries, key: "light", setters: LightSetters());
            Register<AudioSource>(entries: entries, key: "audiosource", setters: AudioSourceSetters(), "audio",
                "audio source");
            Register<Camera>(entries: entries, key: "camera", setters: CameraSetters(), "cam");
            Register<LineRenderer>(entries: entries, key: "linerenderer", setters: LineRendererSetters(), "line",
                "line renderer");
            Register<TrailRenderer>(entries: entries, key: "trailrenderer", setters: TrailRendererSetters(), "trail",
                "trail renderer");
            Register<TextMesh>(entries: entries, key: "textmesh", setters: TextMeshSetters(), "text", "text mesh");
            Register<MeshRenderer>(entries: entries, key: "meshrenderer",
                setters: new Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>>(
                    comparer: StringComparer.Ordinal),
                "renderer", "mesh renderer");
            Register<ParticleSystem>(entries: entries, key: "particlesystem",
                setters: new Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>>(
                    comparer: StringComparer.Ordinal),
                "particles", "particle system");

            entries[key: "linerenderer"].Validate = ValidateLineRenderer;
            entries[key: "light"].Validate = ValidateLight;
            return entries;
        }

        private static string ValidateLineRenderer(
            CoreAiComponentCommandEnvelope env,
            CoreAiComponentCommandOptions options)
        {
            if (Normalize(value: env.propertyName) != "positioncount") return null;

            float count = env.floatValue;
            if (float.IsNaN(f: count) || float.IsInfinity(f: count) || count < 0f ||
                count > options.MaxLineRendererPositions || (double)count > int.MaxValue ||
                Math.Truncate(d: (double)count) != count)
                return $"positionCount must be a finite integer between 0 and {options.MaxLineRendererPositions}.";

            return null;
        }

        private static string ValidateLight(
            CoreAiComponentCommandEnvelope env,
            CoreAiComponentCommandOptions options)
        {
            string property = Normalize(value: env.propertyName);
            if (property == "type" &&
                (!Enum.TryParse(value: env.stringValue, ignoreCase: true, result: out LightType lightType) ||
                 !Enum.IsDefined(enumType: typeof(LightType), value: lightType)))
                return "Light type is invalid.";

            if (property == "color" && !ColorUtility.TryParseHtmlString(htmlString: env.stringValue, color: out _))
                return "Light color must be a valid HTML color.";

            return null;
        }

        private static void Register<T>(
            Dictionary<string, Entry> entries,
            string key,
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters,
            params string[] aliases)
            where T : Component
        {
            Entry entry = new()
            {
                Get = go => go.GetComponent<T>(),
                Add = go => go.AddComponent<T>(),
                Setters = setters
            };

            entries[key: Normalize(value: key)] = entry;
            foreach (string alias in aliases) entries[key: Normalize(value: alias)] = entry;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> RigidbodySetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "mass"] = (component, env) => ((Rigidbody)component).mass = env.floatValue;
            setters[key: "usegravity"] = (component, env) => ((Rigidbody)component).useGravity = env.boolValue != 0;
            setters[key: "iskinematic"] = (component, env) => ((Rigidbody)component).isKinematic = env.boolValue != 0;
            setters[key: "drag"] = (component, env) => ((Rigidbody)component).linearDamping = env.floatValue;
            setters[key: "lineardamping"] = (component, env) => ((Rigidbody)component).linearDamping = env.floatValue;
            setters[key: "angulardrag"] = (component, env) => ((Rigidbody)component).angularDamping = env.floatValue;
            setters[key: "angulardamping"] = (component, env) => ((Rigidbody)component).angularDamping = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> Rigidbody2DSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "mass"] = (component, env) => ((Rigidbody2D)component).mass = env.floatValue;
            setters[key: "gravityscale"] = (component, env) => ((Rigidbody2D)component).gravityScale = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> BoxColliderSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "istrigger"] = (component, env) => ((BoxCollider)component).isTrigger = env.boolValue != 0;
            setters[key: "size"] = (component, env) =>
                ((BoxCollider)component).size = new Vector3(x: env.x, y: env.y, z: env.z);
            setters[key: "center"] = (component, env) =>
                ((BoxCollider)component).center = new Vector3(x: env.x, y: env.y, z: env.z);
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> SphereColliderSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "istrigger"] = (component, env) => ((SphereCollider)component).isTrigger = env.boolValue != 0;
            setters[key: "radius"] = (component, env) => ((SphereCollider)component).radius = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> CapsuleColliderSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "istrigger"] = (component, env) => ((CapsuleCollider)component).isTrigger = env.boolValue != 0;
            setters[key: "radius"] = (component, env) => ((CapsuleCollider)component).radius = env.floatValue;
            setters[key: "height"] = (component, env) => ((CapsuleCollider)component).height = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> MeshColliderSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "convex"] = (component, env) => ((MeshCollider)component).convex = env.boolValue != 0;
            setters[key: "istrigger"] = (component, env) => ((MeshCollider)component).isTrigger = env.boolValue != 0;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> LightSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "type"] = (component, env) =>
            {
                if (Enum.TryParse(value: env.stringValue, ignoreCase: true, result: out LightType type))
                    ((Light)component).type = type;
            };
            setters[key: "intensity"] = (component, env) => ((Light)component).intensity = env.floatValue;
            setters[key: "range"] = (component, env) => ((Light)component).range = env.floatValue;
            setters[key: "color"] = (component, env) =>
            {
                if (ColorUtility.TryParseHtmlString(htmlString: env.stringValue, color: out Color color))
                    ((Light)component).color = color;
            };
            setters[key: "spotangle"] = (component, env) => ((Light)component).spotAngle = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> AudioSourceSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "volume"] = (component, env) =>
                ((AudioSource)component).volume = Mathf.Clamp01(value: env.floatValue);
            setters[key: "pitch"] = (component, env) => ((AudioSource)component).pitch = env.floatValue;
            setters[key: "loop"] = (component, env) => ((AudioSource)component).loop = env.boolValue != 0;
            setters[key: "playonawake"] = (component, env) => ((AudioSource)component).playOnAwake = env.boolValue != 0;
            setters[key: "spatialblend"] =
                (component, env) => ((AudioSource)component).spatialBlend = Mathf.Clamp01(value: env.floatValue);
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> CameraSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "fieldofview"] = (component, env) => ((Camera)component).fieldOfView = env.floatValue;
            setters[key: "orthographic"] = (component, env) => ((Camera)component).orthographic = env.boolValue != 0;
            setters[key: "orthographicsize"] =
                (component, env) => ((Camera)component).orthographicSize = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> LineRendererSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "startwidth"] = (component, env) => ((LineRenderer)component).startWidth = env.floatValue;
            setters[key: "endwidth"] = (component, env) => ((LineRenderer)component).endWidth = env.floatValue;
            setters[key: "positioncount"] =
                (component, env) => ((LineRenderer)component).positionCount = (int)env.floatValue;
            setters[key: "loop"] = (component, env) => ((LineRenderer)component).loop = env.boolValue != 0;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> TrailRendererSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "time"] = (component, env) => ((TrailRenderer)component).time = env.floatValue;
            setters[key: "startwidth"] = (component, env) => ((TrailRenderer)component).startWidth = env.floatValue;
            setters[key: "endwidth"] = (component, env) => ((TrailRenderer)component).endWidth = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> TextMeshSetters()
        {
            Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> setters = NewSetters();
            setters[key: "text"] = (component, env) => ((TextMesh)component).text = env.stringValue;
            setters[key: "fontsize"] = (component, env) => ((TextMesh)component).fontSize = (int)env.floatValue;
            setters[key: "charactersize"] = (component, env) => ((TextMesh)component).characterSize = env.floatValue;
            return setters;
        }

        private static Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>> NewSetters()
        {
            return new Dictionary<string, Action<Component, CoreAiComponentCommandEnvelope>>(
                comparer: StringComparer.Ordinal);
        }

        private static string Normalize(string value)
        {
            return (value ?? "").Trim().ToLowerInvariant();
        }
    }
}
