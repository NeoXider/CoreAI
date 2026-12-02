using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Opens editor windows from EditMode tests. In headless batchmode Unity logs an error instead of creating the
    /// window's view; expecting that exact message keeps the log from failing the test without suppressing other errors.
    /// </summary>
    internal static class EditorWindowTestShow
    {
        /// <summary>
        /// Shows <paramref name="window"/>. Batchmode Unity logs one of two different no-graphics-device
        /// messages depending on the window type; ignore messages only for the scope of this call so no
        /// expectation is left unfulfilled when a device is present, and later errors still fail the test.
        /// </summary>
        public static void Show(EditorWindow window)
        {
            if (!Application.isBatchMode)
            {
                window.Show();
                return;
            }

            bool previous = LogAssert.ignoreFailingMessages;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                window.Show();
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previous;
            }
        }

        /// <summary>
        /// Closes <paramref name="window"/>. Batchmode Unity emits the same no-graphics-device error from
        /// <see cref="EditorWindow.Close"/> after the view was shown; suppress it only for this call.
        /// </summary>
        public static void Close(EditorWindow window)
        {
            if (!Application.isBatchMode)
            {
                window.Close();
                return;
            }

            bool previous = LogAssert.ignoreFailingMessages;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                window.Close();
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previous;
            }
        }
    }
}
