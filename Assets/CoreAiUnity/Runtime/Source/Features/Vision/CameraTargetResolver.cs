using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;

namespace CoreAI.Vision
{
    /// <summary>A point a camera aims or orbits at, resolved from an object name.</summary>
    public readonly struct CameraTarget
    {
        public CameraTarget(string name, Vector3 point, float radius)
        {
            Name = name;
            Point = point;
            Radius = radius;
        }

        /// <summary>Name of the object the target was resolved from.</summary>
        public string Name { get; }

        /// <summary>World point to aim at: the centre of the object's rendered bounds, else its position.</summary>
        public Vector3 Point { get; }

        /// <summary>Radius of the object's rendered bounds in world units; 0 when it renders nothing.</summary>
        public float Radius { get; }
    }

    /// <summary>
    /// Resolves the object name an agent passes to <c>camera_look</c> (<c>lookAt</c>) or <c>camera_orbit</c>
    /// (<c>target</c>) to a <see cref="CameraTarget"/>. Replace it to map a game's own naming (a Rbx path, an entity
    /// id) to world points; the default is <see cref="SceneCameraTargetResolver"/>.
    /// </summary>
    public interface ICameraTargetResolver
    {
        /// <summary>
        /// Resolves <paramref name="objectName"/>. <paramref name="viewer"/> is the camera asking; its own object is
        /// never a target. Must run on the Unity main thread.
        /// </summary>
        bool TryResolve(string objectName, Camera viewer, out CameraTarget target);
    }

    /// <summary>Supplies the live world's stud scale to the camera tools.</summary>
    public interface ICameraToolSpace
    {
        /// <summary>Unity metres per Roblox stud in the current world.</summary>
        float MetersPerStud { get; }
    }

    /// <summary>
    /// Finds an active GameObject in a loaded scene by name (exact match first, then case-insensitive) and aims at
    /// the centre of the bounds of its enabled renderers, children included, so a model built from many parts is
    /// framed as a whole. An object that renders nothing is aimed at by its position.
    /// </summary>
    public sealed class SceneCameraTargetResolver : ICameraTargetResolver
    {
        /// <inheritdoc/>
        public bool TryResolve(string objectName, Camera viewer, out CameraTarget target)
        {
            target = default;
            string trimmed = objectName?.Trim();
            if (string.IsNullOrEmpty(value: trimmed)) return false;

            Transform found = Find(objectName: trimmed, viewer: viewer);
            if (found == null) return false;

            target = Describe(transform: found);
            return true;
        }

        /// <summary>The target an object resolves to: its rendered bounds centre and radius, else its position.</summary>
        public static CameraTarget Describe(Transform transform)
        {
            if (transform == null) throw new ArgumentNullException(paramName: nameof(transform));

            using PooledObject<List<Renderer>> lease = ListPool<Renderer>.Get(value: out List<Renderer> renderers);
            transform.GetComponentsInChildren(includeInactive: false, result: renderers);
            bool any = false;
            Bounds bounds = default;
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || !renderer.enabled) continue;

                if (!any)
                {
                    bounds = renderer.bounds;
                    any = true;
                }
                else
                {
                    bounds.Encapsulate(bounds: renderer.bounds);
                }
            }

            return any
                ? new CameraTarget(name: transform.name, point: bounds.center, radius: bounds.extents.magnitude)
                : new CameraTarget(name: transform.name, point: transform.position, radius: 0f);
        }

        private static Transform Find(string objectName, Camera viewer)
        {
            Transform viewerTransform = viewer != null ? viewer.transform : null;
            int separator = objectName.LastIndexOf(value: '.');
            Transform caseInsensitiveMatch = null;
            Transform[] transforms = UnityEngine.Object.FindObjectsByType<Transform>(
                findObjectsInactive: FindObjectsInactive.Exclude, sortMode: FindObjectsSortMode.None);
            foreach (Transform transform in transforms)
            {
                if (transform == null || transform == viewerTransform) continue;

                string name = transform.name;
                bool exact = Matches(transform: transform, name: name, objectName: objectName, separator: separator,
                    comparison: StringComparison.Ordinal);
                if (!exact && (caseInsensitiveMatch != null || !Matches(transform: transform, name: name,
                        objectName: objectName, separator: separator, comparison: StringComparison.OrdinalIgnoreCase)))
                    continue;

                Scene scene = transform.gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded) continue;

                if (exact) return transform;
                caseInsensitiveMatch = transform;
            }

            return caseInsensitiveMatch;
        }

        private static bool Matches(Transform transform, string name, string objectName, int separator,
            StringComparison comparison)
        {
            if (string.Equals(a: name, b: objectName, comparisonType: comparison)) return true;
            if (separator < 0) return false;

            ReadOnlySpan<char> path = objectName.AsSpan();
            while (true)
            {
                if (!path.Slice(start: separator + 1).Equals(other: name.AsSpan(), comparisonType: comparison))
                    return false;
                if (separator < 0) return true;

                transform = transform.parent;
                if (transform == null) return false;

                name = transform.name;
                path = path.Slice(start: 0, length: separator);
                separator = path.LastIndexOf(value: '.');
            }
        }
    }
}
