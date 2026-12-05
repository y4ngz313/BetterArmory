namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// BepInEx config section names for the Better Armory weapons. Pure C# (no Unity or BepInEx
    /// types), so a console check can link it.
    ///
    /// The per-weapon section is "Weapon: " + <see cref="WeaponConfig.DisplayName"/> for every
    /// weapon. The Flamethrower's section kept the old "Flame Thrower" spelling until #820;
    /// <c>ArmoryConfigMigration.RenamedSections</c> moves its saved values across once.
    /// </summary>
    internal static class ArmoryConfigSections
    {
        internal static string Weapon(WeaponConfig config) => "Weapon: " + config.DisplayName;
    }
}
