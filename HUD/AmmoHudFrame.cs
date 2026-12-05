using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// The ammo counter's frame-start read, free of Unity so the checks run the step the counter runs:
    /// whether Y4NGZUI's Immersive hotbar owns the readout, whether a HUD theme requests the compact
    /// layout, and the throwable selector's change and manual-swap stamps. A change of any of them pulls
    /// the 10 Hz pass into this frame; only a new manual-swap stamp asks for the swap click and starts the
    /// flash. The step owns the throwable row's fade and never touches it: a switch between the stock and
    /// the compact layout keeps the fade's alpha, the flash keeps running from the stamp it last saw, and
    /// the held underline and the dim come from the pass's layout, which carries them in either mode.
    /// </summary>
    internal sealed class AmmoHudFrame
    {
        /// <summary>The throwable row's fade, stepped every frame by the counter.</summary>
        internal readonly ThrowableWidgetFade Fade = new ThrowableWidgetFade();

        private float _changeSeen = float.NegativeInfinity;

        /// <summary>Whether Y4NGZUI's Immersive hotbar owned the readout at the start of this frame.</summary>
        internal bool VisorOwnsReadout { get; private set; }

        /// <summary>Whether a HUD theme requested the compact layout at the start of this frame.</summary>
        internal bool Compact { get; private set; }

        /// <summary>The last manual-swap stamp seen; the swap flash runs from it.</summary>
        internal float SwapSeen { get; private set; } = float.NegativeInfinity;

        /// <summary>
        /// Takes this frame's inputs and returns true when the 10 Hz pass must run this frame.
        /// <paramref name="swapped"/> is true once per new manual-swap stamp.
        /// </summary>
        internal bool Begin(bool visorOwnsReadout, bool compactRequested, float changedAt, float swapAt, out bool swapped)
        {
            bool runPass = false;
            if (visorOwnsReadout != VisorOwnsReadout)
            {
                VisorOwnsReadout = visorOwnsReadout;
                runPass = true;
            }

            if (compactRequested != Compact)
            {
                Compact = compactRequested;
                runPass = true;
            }

            if (changedAt != _changeSeen)
            {
                _changeSeen = changedAt;
                runPass = true;
            }

            swapped = swapAt != SwapSeen;
            if (swapped)
            {
                SwapSeen = swapAt;
                runPass = true;
            }

            return runPass;
        }
    }
}
