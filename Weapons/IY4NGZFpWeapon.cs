namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The minimum a weapon has to expose for <see cref="WeaponFirstPersonAnimation"/> to drive its
    /// first-person interaction through <c>LCInteractionAnimationAPI</c>.
    ///
    /// <b>Why this exists.</b> The FP system was written against <see cref="Y4NGZWeaponItem"/> — the
    /// marker component bolted onto a cloned vanilla <c>ShotgunItem</c>. The native generation
    /// (<see cref="Y4NGZWeaponBase"/>) is a <c>GrabbableObject</c> subclass with no such component, so
    /// every hook in that file resolved to null on it and returned early. Both shapes implement this
    /// interface instead, which is the whole of what the FP path actually needed from either.
    ///
    /// <b>Unity identity caution.</b> An interface reference does NOT get Unity's overloaded
    /// <c>==</c>, so a destroyed weapon compares non-null through it. Never null-check or compare an
    /// <see cref="IY4NGZFpWeapon"/> directly — go through <see cref="FpGrabbable"/>, which is a real
    /// <c>UnityEngine.Object</c>. <see cref="WeaponFirstPersonAnimation"/> keeps two helpers for this.
    /// </summary>
    internal interface IY4NGZFpWeapon
    {
        /// <summary>Key into <see cref="WeaponCatalog"/>, and what selects the FP profile.</summary>
        string FpConfigId { get; }

        /// <summary>The held item itself. For the cloned generation that is the sibling
        /// <c>ShotgunItem</c>; for the native generation it is the weapon component itself.</summary>
        GrabbableObject FpGrabbable { get; }

        /// <summary>
        /// The vanilla <c>ShotgunItem</c> this weapon is built on, or null for a native weapon.
        ///
        /// Exists for exactly one caller: the FP prop's muzzle particle is re-posed by borrowing
        /// vanilla's <c>gunShootParticle</c>. A native weapon has no such particle — its muzzle flash
        /// is owned by <see cref="WeaponMuzzleFlash"/> out of the weapon VFX bundle — so that path
        /// no-ops rather than inventing one.
        /// </summary>
        ShotgunItem FpLegacyShotgun { get; }
    }
}
