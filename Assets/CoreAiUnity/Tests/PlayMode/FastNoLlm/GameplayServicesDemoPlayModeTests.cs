#if UNITY_EDITOR
using System.Collections;
using CoreAI.Mods.Rbx.Binding;
using CoreAI.Mods.Rbx.Instances;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// The MVP8 demo actually runs: the scene loads, the tour builds a world, and the panel says so.
    /// </summary>
    /// <remarks>
    /// WHY a demo needs its own PlayMode gate: "the scene opens" is what the shared smoke proves, and
    /// that is compatible with a demo whose buttons do nothing. This one presses the button a visitor
    /// would press and then looks at the world the Lua tour was supposed to build. A demo nobody
    /// exercises is a screenshot with a play icon on it.
    /// </remarks>
    public sealed class GameplayServicesDemoPlayModeTests
    {
        private const string ScenePath =
            "Assets/CoreAI.Demos/GameplayServices/GameplayServicesDemo.unity";

        [UnityTest]
        public IEnumerator RunningTheTour_BuildsTheWorldTheDemoPromises()
        {
            LogAssert.ignoreFailingMessages = true;
            EditorSceneManager.LoadSceneInPlayMode(path: ScenePath,
                parameters: new LoadSceneParameters(mode: LoadSceneMode.Single));
            yield return null;
            yield return null;

            RbxWorldHost host = Object.FindFirstObjectByType<RbxWorldHost>();
            Assert.IsNotNull(anObject: host, message: "the demo scene must contain a world host");
            Button run = FindButton(caption: "Run tour");
            Assert.IsNotNull(anObject: run, message: "the demo must offer the button a visitor is told to press");

            run.onClick.Invoke();
            // The tour connects signals and plays a tween; a few frames let the scheduler run them.
            for (int frame = 0; frame < 8; frame++) yield return null;

            RbxInstance workspace = host.Game?.FindFirstChildOfClass(className: "Workspace");
            Assert.IsNotNull(anObject: workspace);
            Assert.IsNotNull(anObject: workspace.FindFirstChild(name: "Door"),
                message: "the tweened door is the first thing the tour builds");
            Assert.IsNotNull(anObject: workspace.FindFirstChild(name: "KillBrick"),
                message: "the tagged kill brick must exist for the Touched demonstration");
            Assert.IsNotNull(anObject: workspace.FindFirstChild(name: "Humanoid"),
                message: "the Humanoid is what the kill brick acts on");

            object status = workspace.GetAttribute(attribute: "DemoStatus");
            Assert.IsInstanceOf<string>(actual: status,
                message: "the tour reports through a workspace attribute, as a Roblox script would");
            Assert.IsNotEmpty(aString: (string)status);
        }

        [UnityTest]
        public IEnumerator Negative_TheDemoUsesNoImmediateModeGui()
        {
            // The owner's standing rule, and a practical one: IMGUI draws nothing in a build, so a
            // demo written on OnGUI works only on the machine that wrote it.
            EditorSceneManager.LoadSceneInPlayMode(path: ScenePath,
                parameters: new LoadSceneParameters(mode: LoadSceneMode.Single));
            yield return null;

            Assert.IsNotNull(anObject: Object.FindFirstObjectByType<Canvas>(),
                message: "the demo draws through a real Canvas");
            foreach (MonoBehaviour behaviour in Object.FindObjectsByType<MonoBehaviour>(
                         sortMode: FindObjectsSortMode.None))
            {
                if (behaviour == null) continue;

                System.Type type = behaviour.GetType();
                if (!type.FullName!.StartsWith(value: "CoreAI.Demos", comparisonType: System.StringComparison.Ordinal))
                    continue;

                Assert.IsNull(
                    anObject: type.GetMethod(name: "OnGUI",
                        bindingAttr: System.Reflection.BindingFlags.Instance
                                     | System.Reflection.BindingFlags.NonPublic
                                     | System.Reflection.BindingFlags.Public),
                    message: type.FullName + " draws with IMGUI, which renders nothing in a build");
            }
        }

        private static Button FindButton(string caption)
        {
            foreach (Button button in Object.FindObjectsByType<Button>(sortMode: FindObjectsSortMode.None))
                if (button.name.Contains(value: caption, comparisonType: System.StringComparison.OrdinalIgnoreCase))
                    return button;

            return null;
        }
    }
}
#endif
