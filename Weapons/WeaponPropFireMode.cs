namespace Y4NGZUpgrades.Weapons
{
    /// <summary>How a world prop starts its authored fire animation.</summary>
    internal enum WeaponPropFireMode
    {
        PlayState,
        FireOutTrigger,
        FireTrigger,
    }

    /// <summary>Opt-in world-prop fire dispatch, kept free of Unity for presentation checks.</summary>
    internal static class WeaponPropFireModeRules
    {
        /// <summary>Choose once at attach time from Trigger-typed parameters only. Launcher
        /// <c>FireOut</c> keeps priority even when the controller also has <c>Fire</c>.</summary>
        internal static WeaponPropFireMode Choose(
            bool worldPropUsesTriggers, bool hasFireOutTrigger, bool hasFireTrigger)
        {
            if (!worldPropUsesTriggers)
                return WeaponPropFireMode.PlayState;
            if (hasFireOutTrigger)
                return WeaponPropFireMode.FireOutTrigger;
            return hasFireTrigger ? WeaponPropFireMode.FireTrigger : WeaponPropFireMode.PlayState;
        }
    }
}
