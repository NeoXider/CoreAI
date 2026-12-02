using CoreAI.Vision;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers the <c>screenshot</c> alias on <see cref="CameraLlmTool"/>: a model that searches tools by the
    /// literal word "screenshot" must find one, since <c>camera_capture</c> alone was not discoverable that
    /// way (see Docs/CoreAI/agent-vision.md and the FullAccess demo bug report).
    /// </summary>
    [TestFixture]
    public sealed class CameraLlmToolScreenshotAliasEditModeTests
    {
        private static AIFunction FindFunction(CameraLlmTool tool, string name)
        {
            foreach (AIFunction function in tool.CreateAIFunctions())
                if (function.Name == name)
                    return function;

            return null;
        }

        [Test]
        public void CreateAIFunctions_ExposesScreenshotAlias()
        {
            CameraLlmTool tool = new(service: new AgentCameraService(), agentRoleId: "SomeRole");

            AIFunction screenshot = FindFunction(tool: tool, name: "screenshot");

            Assert.IsNotNull(anObject: screenshot, message: "a tool literally named 'screenshot' must be discoverable");
            StringAssert.Contains(expected: "screenshot", actual: screenshot.Description.ToLowerInvariant());
            // WHY: the alias explains itself by naming the canonical tool; the "see" wording belongs to
            // camera_capture's own description, which the sibling test pins.
            StringAssert.Contains(expected: "camera_capture", actual: screenshot.Description.ToLowerInvariant());
        }

        [Test]
        public void CreateAIFunctions_CameraCaptureDescription_MentionsScreenshotAndSeeing()
        {
            CameraLlmTool tool = new(service: new AgentCameraService(), agentRoleId: "SomeRole");

            AIFunction capture = FindFunction(tool: tool, name: "camera_capture");

            Assert.IsNotNull(anObject: capture);
            StringAssert.Contains(expected: "screenshot", actual: capture.Description.ToLowerInvariant());
            StringAssert.Contains(expected: "see", actual: capture.Description.ToLowerInvariant());
        }
    }
}
