using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using UnityEngine;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// LLM tool that exposes scene inspection and manipulation operations.
    /// </summary>
    public sealed class SceneLlmTool : IAIFunctionsLlmTool, ILlmToolCallEffects
    {
        public string Name => "scene_tool";
        public string Description => "Manipulate and inspect Unity GameObjects dynamically at runtime.";

        public bool AllowDuplicates => false;

        /// <inheritdoc />
        /// <remarks>Only <c>set_transform</c> changes the scene; finding and reading objects only read.</remarks>
        public bool ChangesState(string functionName, IDictionary<string, object> arguments)
        {
            return string.Equals(a: functionName, b: "set_transform",
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        // WHY: This wrapper expands into multiple native MEAI functions. The aggregate ILlmTool schema is
        // intentionally empty because each AIFunction.JsonSchema from CreateAIFunctions is authoritative.
        public string ParametersSchema => "{}";

        public IEnumerable<AIFunction> CreateAIFunctions()
        {
            yield return AIFunctionFactory.Create(
                method: (Func<string, string, bool, CancellationToken, Task<string>>)FindObjectsAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "find_objects",
                    Description =
                        "Find game objects in the scene by name or tag. Returns a JSON array of their details."
                }
            );

            yield return AIFunctionFactory.Create(
                method: (Func<int?, CancellationToken, Task<string>>)GetHierarchyAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "get_hierarchy",
                    Description =
                        "Get the child hierarchy for a given GameObject instanceId. If null or 0, returns root objects."
                }
            );

            yield return AIFunctionFactory.Create(
                method: (Func<int, CancellationToken, Task<string>>)GetTransformAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "get_transform",
                    Description = "Get the world position, rotation (Euler), and local scale of a GameObject."
                }
            );

            yield return AIFunctionFactory.Create(
                method: (Func<int, float?, float?, float?, float?, float?, float?, float?, float?, float?,
                    CancellationToken,
                    Task<string>>)SetTransformAsync,
                options: new AIFunctionFactoryOptions
                {
                    Name = "set_transform",
                    Description =
                        "Move, rotate, or scale a GameObject by its instanceId. Pass values for coordinates you want to change."
                } // parameters: id, px,py,pz, rx,ry,rz, sx,sy,sz
            );
        }

        private async Task<string> FindObjectsAsync(
            [Description(description: "Name or tag to search for.")]
            string searchTerm,
            [Description(description: "How to match: 'name' (substring of the object name) or 'tag'. Default 'name'.")]
            string searchMethod = "name",
            [Description(description: "When true, also search inactive GameObjects. Default false.")]
            bool includeInactive = false,
            CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                string method = string.IsNullOrWhiteSpace(value: searchMethod) ? "name" : searchMethod.Trim();
                if (!string.Equals(a: method, b: "name", comparisonType: StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(a: method, b: "tag", comparisonType: StringComparison.OrdinalIgnoreCase))
                    return SerializeError(error: "searchMethod must be 'name' or 'tag'.");

                string term = searchTerm?.Trim();
                bool listAll = string.IsNullOrWhiteSpace(value: term);

                IEnumerable<GameObject> allObjects = UnityEngine.Object.FindObjectsByType<GameObject>(
                    findObjectsInactive: includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude,
                    sortMode: FindObjectsSortMode.None);

                List<object> results = new();
                foreach (GameObject go in allObjects)
                {
                    bool match = false;
                    if (listAll)
                        match = true;
                    else if (string.Equals(a: method, b: "name", comparisonType: StringComparison.OrdinalIgnoreCase) &&
                             go.name.IndexOf(value: term, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0)
                        match = true;
                    else if (string.Equals(a: method, b: "tag", comparisonType: StringComparison.OrdinalIgnoreCase) &&
                             go.CompareTag(tag: term))
                        match = true;

                    if (match)
                        results.Add(item: new
                        {
                            instanceId = GetObjectId(obj: go),
                            name = go.name,
                            tag = go.tag,
                            parent = go.transform.parent != null ? go.transform.parent.name : null
                        });
                }

                return SerializeSuccess(data: results);
            }
            catch (Exception ex)
            {
                return SerializeError(error: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                // WHY: WebGL has no ThreadPool, so awaiting SwitchToThreadPool there never resumes and the
                // whole turn hangs until the request timeout.
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private async Task<string> GetHierarchyAsync(
            [Description(
                description: "GameObject instanceId whose children to list. If null or 0, returns root objects.")]
            int? rootInstanceId = null,
            CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                List<object> children = new();

                if (rootInstanceId.HasValue && rootInstanceId.Value != 0)
                {
                    GameObject root = FindObjectById(instanceId: rootInstanceId.Value);
                    if (root == null)
                        return SerializeError(error: $"GameObject with ID {rootInstanceId.Value} not found.");

                    for (int i = 0; i < root.transform.childCount; i++)
                    {
                        Transform child = root.transform.GetChild(index: i);
                        children.Add(item: new
                        {
                            instanceId = GetObjectId(obj: child.gameObject),
                            name = child.name,
                            childCount = child.childCount
                        });
                    }
                }
                else
                {
                    IEnumerable<GameObject> roots = UnityEngine.SceneManagement.SceneManager.GetActiveScene()
                        .GetRootGameObjects();
                    foreach (GameObject r in roots)
                        children.Add(item: new
                        {
                            instanceId = GetObjectId(obj: r),
                            name = r.name,
                            childCount = r.transform.childCount
                        });
                }

                return SerializeSuccess(data: children);
            }
            catch (Exception ex)
            {
                return SerializeError(error: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private async Task<string> GetTransformAsync(
            [Description(description: "instanceId of the GameObject whose transform to read.")]
            int instanceId,
            CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                GameObject go = FindObjectById(instanceId: instanceId);
                if (go == null) return SerializeError(error: $"GameObject with ID {instanceId} not found.");

                Transform t = go.transform;
                var res = new
                {
                    position = new { x = t.position.x, y = t.position.y, z = t.position.z },
                    rotation = new { x = t.eulerAngles.x, y = t.eulerAngles.y, z = t.eulerAngles.z },
                    scale = new { x = t.localScale.x, y = t.localScale.y, z = t.localScale.z }
                };

                return SerializeSuccess(data: res);
            }
            catch (Exception ex)
            {
                return SerializeError(error: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private async Task<string> SetTransformAsync(
            [Description(description: "instanceId of the GameObject to move, rotate, or scale.")]
            int instanceId,
            // WHY: Default values mark these optional in the MEAI function schema so the model (and callers)
            // can pass only the coordinates they want to change; missing values leave the axis untouched.
            [Description(description: "New world position X. Omit to leave unchanged.")]
            float? px = null,
            [Description(description: "New world position Y. Omit to leave unchanged.")]
            float? py = null,
            [Description(description: "New world position Z. Omit to leave unchanged.")]
            float? pz = null,
            [Description(description: "New Euler rotation X in degrees. Omit to leave unchanged.")]
            float? rx = null,
            [Description(description: "New Euler rotation Y in degrees. Omit to leave unchanged.")]
            float? ry = null,
            [Description(description: "New Euler rotation Z in degrees. Omit to leave unchanged.")]
            float? rz = null,
            [Description(description: "New local scale X. Omit to leave unchanged.")]
            float? sx = null,
            [Description(description: "New local scale Y. Omit to leave unchanged.")]
            float? sy = null,
            [Description(description: "New local scale Z. Omit to leave unchanged.")]
            float? sz = null,
            CancellationToken cancellationToken = default)
        {
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            try
            {
                GameObject go = FindObjectById(instanceId: instanceId);
                if (go == null) return SerializeError(error: $"GameObject with ID {instanceId} not found.");

                Transform t = go.transform;
                Vector3 pos = t.position;
                Vector3 rot = t.eulerAngles;
                Vector3 scl = t.localScale;
                bool hasChange =
                    px.HasValue || py.HasValue || pz.HasValue ||
                    rx.HasValue || ry.HasValue || rz.HasValue ||
                    sx.HasValue || sy.HasValue || sz.HasValue;

                if (!hasChange)
                    return SerializeError(
                        error: "At least one transform field (px, py, pz, rx, ry, rz, sx, sy, sz) must be provided.");

                if (px.HasValue) pos.x = px.Value;

                if (py.HasValue) pos.y = py.Value;

                if (pz.HasValue) pos.z = pz.Value;

                if (rx.HasValue) rot.x = rx.Value;

                if (ry.HasValue) rot.y = ry.Value;

                if (rz.HasValue) rot.z = rz.Value;

                if (sx.HasValue) scl.x = sx.Value;

                if (sy.HasValue) scl.y = sy.Value;

                if (sz.HasValue) scl.z = sz.Value;

                t.position = pos;
                t.eulerAngles = rot;
                t.localScale = scl;

                return SerializeSuccess(data: "Transform updated successfully.");
            }
            catch (Exception ex)
            {
                return SerializeError(error: ex.Message);
            }
            finally
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                await UniTask.SwitchToThreadPool();
#endif
            }
        }

        private GameObject FindObjectById(int instanceId)
        {
            GameObject[] allObjects =
                UnityEngine.Object.FindObjectsByType<GameObject>(findObjectsInactive: FindObjectsInactive.Include,
                    sortMode: FindObjectsSortMode.None);
            foreach (GameObject go in allObjects)
                if (GetObjectId(obj: go) == instanceId)
                    return go;

            return null;
        }

        private static int GetObjectId(UnityEngine.Object obj)
        {
            if (obj == null) return 0;

            // WHY: Unity 6.5 made BOTH the EntityId->int implicit cast AND Object.GetInstanceID() obsolete ERRORS
            // (CS0619). EntityId.GetHashCode() yields a stable, session-unique int for the in-session object
            // lookup these ids feed (collisions are negligible at scene-object counts) without any obsolete API.
            return obj.GetEntityId().GetHashCode();
        }

        private string SerializeSuccess(object data)
        {
            return JsonConvert.SerializeObject(value: new { success = true, data });
        }

        private string SerializeError(string error)
        {
            return JsonConvert.SerializeObject(value: new { success = false, error });
        }
    }
}
