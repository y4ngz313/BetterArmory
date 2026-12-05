using System;
using GameNetcodeStuff;
using Y4NGZUpgrades.HUD;
using Y4NGZUpgrades.Weapons.Patches;

namespace Y4NGZUpgrades.Weapons
{
    internal static partial class ArmoryLocalPlayerTick
    {
        // The local-player ticks, in the order their Update postfixes ran before. Each tick keeps
        // its own local-player guard.
        private static readonly Action<PlayerControllerB>[] Ticks =
        {
            WeaponFirstPersonAnimation.TickLocalPlayer,
            AmmoPickupPatches.TickLocalPlayer,
            GrenadeThrowPatches.TickLocalPlayer,
            AmmoCounterHud.TickLocalPlayer,
        };
    }
}
