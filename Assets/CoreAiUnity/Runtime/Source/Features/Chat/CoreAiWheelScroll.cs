using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Chat
{
    /// <summary>
    /// The mouse-wheel step of every CoreAI scroll view, the Hub's pages and the chat's message list
    /// (<see cref="ScrollView.mouseWheelScrollSize"/>). The setting scales wheel events and can change at runtime.
    /// The delivered wheel delta depends on the player and input device. Scrollbar dragging and touch dragging are separate.
    /// </summary>
    public static class CoreAiWheelScroll
    {
        /// <summary>The default step outside WebGL.</summary>
        public const float DefaultDesktopStep = 27f;

        /// <summary>The default step in WebGL.</summary>
        public const float DefaultBrowserStep = 6f;

        private static float _desktopStep = DefaultDesktopStep;
        private static float _browserStep = DefaultBrowserStep;

        /// <summary>Raised after either step changes.</summary>
        public static event Action Changed;

        /// <summary>The step in a desktop or mobile player and in the Editor; zero or less restores the default.</summary>
        public static float DesktopStep
        {
            get => _desktopStep;
            set
            {
                _desktopStep = value > 0f ? value : DefaultDesktopStep;
                Changed?.Invoke();
            }
        }

        /// <summary>The step in a WebGL player; zero or less restores the default.</summary>
        public static float BrowserStep
        {
            get => _browserStep;
            set
            {
                _browserStep = value > 0f ? value : DefaultBrowserStep;
                Changed?.Invoke();
            }
        }

        /// <summary>The step for <paramref name="platform"/>.</summary>
        public static float StepFor(RuntimePlatform platform)
        {
            return platform == RuntimePlatform.WebGLPlayer ? _browserStep : _desktopStep;
        }

        /// <summary>The step for the running platform.</summary>
        public static float Current => StepFor(platform: Application.platform);

        /// <summary>Sets <paramref name="step"/> on <paramref name="root"/> and every scroll view inside it.</summary>
        public static void Apply(VisualElement root, float step)
        {
            if (root == null) return;

            if (root is ScrollView scroll) scroll.mouseWheelScrollSize = step;
            root.Query<ScrollView>().ForEach(view => view.mouseWheelScrollSize = step);
        }

        /// <summary>
        /// Applies the current step to <paramref name="root"/> now and after every change, until the returned handle is
        /// disposed.
        /// </summary>
        public static IDisposable Follow(VisualElement root)
        {
            Follower follower = new(root: root);
            Apply(root: root, step: Current);
            return follower;
        }

        private sealed class Follower : IDisposable
        {
            private VisualElement _root;

            public Follower(VisualElement root)
            {
                _root = root;
                Changed += OnChanged;
            }

            public void Dispose()
            {
                if (_root == null) return;

                Changed -= OnChanged;
                _root = null;
            }

            private void OnChanged()
            {
                Apply(root: _root, step: Current);
            }
        }
    }
}
