using UnityEngine.UIElements;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// Makes a UI Toolkit panel blend its see-through colours the way a browser and Roblox do, in gamma space, so a
    /// colour at 66 % opacity covers what is behind it by 66 % in a Linear-colour project too.
    /// </summary>
    /// <remarks>
    /// WHY: in a Linear project a panel blends in linear space, where a dark overlay lets far more of the world show
    /// through and a faint white turns into a flat light grey. Mod GUIs are written in Roblox terms
    /// (<c>BackgroundTransparency</c>) and hosts style their screens from CSS mock-ups; both assume gamma blending.
    /// Opaque colours look the same either way; a Gamma-colour project is unaffected.
    /// </remarks>
    public static class CoreAiPanelBlending
    {
        /// <summary>Turns on gamma blending for <paramref name="panel"/>; a null panel is ignored.</summary>
        public static void ApplyTo(PanelSettings panel)
        {
            if (panel != null) panel.forceGammaRendering = true;
        }
    }
}
