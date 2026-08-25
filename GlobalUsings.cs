// Phase 2 of the Better Armory split (#266).
//
// Every file moved out of Y4NGZUpgrades keeps its ORIGINAL namespace (Y4NGZUpgrades.Weapons,
// Y4NGZUpgrades.HUD, ...) so Y4NGZCompany's reflection-by-full-type-name uptake of
// WeaponHostingApi keeps resolving and the move stays a pure relocation. Those files reference
// `Plugin.Log` / `Plugin.Weapons*` ~280 times, meaning `Y4NGZUpgrades.Plugin`, which does not
// exist in this assembly. This alias rebinds the unqualified name to Better Armory's own plugin
// without touching a single moved line.
//
// It is safe because nothing this assembly references declares `Y4NGZUpgrades.Plugin` or
// `Y4NGZUpgrades.Weapons.Plugin`; if one ever did, the namespace member would win over the alias
// and the build would fail loudly rather than silently rebinding.
global using Plugin = BetterArmory.Plugin;

// Same idea for the three other unqualified names the moved files inherit from Y4NGZUpgrades.
// Each points at Better Armory's own equivalent, documented on the target type.
global using Y4NGZPersistentRunner = BetterArmory.ArmoryPersistentRunner;
global using VanillaCursorIconMode = BetterArmory.VanillaCursorIconMode;
