using UnityEngine;
using BetterArmory.Effects;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Creature blood (#120) — the bridge from a resolved weapon hit to the Y4NGZBloodFX plugin's
    /// blood system.
    ///
    /// <b>Why this is a bridge and not an implementation.</b> BloodFX already ships a bundle-backed,
    /// pooled, HDRP-decal blood system with a config section, a per-round decal cap, a fade-on-evict
    /// path and a "make this wall receive decals" audit — 2,169 lines whose internals were already
    /// point-and-normal driven and never needed a player for anything but a dictionary key. Building
    /// a second one here to avoid a cross-plugin call would mean a second bundle, a second cap and
    /// two systems competing for the same decal budget. BloodFX is NOT a dependency of this plugin:
    /// the whole call goes through the reflection bridge in <see cref="BloodFxBridge"/> and no-ops
    /// when the plugin is absent, so creature hits simply draw no blood on an install without it.
    /// The contract is one public method (<c>BloodFXCreatureBlood.PlayCreatureBleed</c>).
    ///
    /// <b>What this file decides, and what BloodFX decides.</b> Here: which creatures bleed, in what
    /// colour, from which point, and how many pellets count as one wound. There: how blood looks,
    /// how much of it the world holds, how often it may be placed, and whether the user wants it at
    /// all. The split follows the knowledge — the species roster lives in
    /// <see cref="ImpactMaterialCatalog"/> and the asset budget lives with the assets.
    ///
    /// <b>It draws on every client, like every other weapon cosmetic.</b> Enemy hits are re-traced
    /// identically everywhere (#116), so nothing needs to cross the wire for blood to agree.
    ///
    /// Silent under <c>Weapons / Legacy Enemy Spherecast</c>, for the same reason sparks are: that
    /// path resolves damage without producing a <see cref="WeaponHit"/>, so no creature hit reaches
    /// any of this.
    /// </summary>
    internal static class WeaponCreatureBlood
    {
        /// <summary>Bound from <c>Weapons / Creature Blood</c>. This mod's own switch, on top of
        /// Company's <c>Blood FX / Enabled</c> — turning Company's blood off turns this off too,
        /// but not the reverse, so creature blood can be judged separately from player blood.</summary>
        internal static bool Enabled = true;

        /// <summary>
        /// Global size dial for every creature blood burst, bound from
        /// <c>Weapons / Creature Blood Burst Scale</c> (#147).
        ///
        /// <b>Defaults to 1.0, which is today's size, so this change draws nothing new until it is
        /// turned up.</b> That is the point of it: the maintainer asked "is there a chance it is too
        /// small?" and until #147 nothing in config could answer them, because the system had no
        /// size control on any path — <c>IntensityMultiplier</c> and the Small/Medium/Heavy tier
        /// both rewrite particle COUNT. This is the one number to move to settle that question;
        /// <see cref="AmmoScale"/> is the per-weapon spread layered on top.
        /// </summary>
        internal static float BurstScale = 1f;

        /// <summary>
        /// How much bigger a wound each ammo family makes (#147). The maintainer, 2026-08-04: <i>"Could we
        /// make its size dependent on the type of weapon used?"</i>
        ///
        /// <b>Authored, not measured — a starting position for a verdict.</b> The same standing as
        /// <c>ImpactMaterialCatalog.DefaultInsectTint</c> had before the green was seen in game:
        /// nobody has yet watched a shotgun wound next to a pistol wound, so these are a defensible
        /// spread to judge rather than numbers derived from anything. Small caliber is deliberately
        /// pinned at 1.0 as the reference the others are read against.
        ///
        /// <b>The table lives here, not in Company.</b> The ammo families are this plugin's, and
        /// <c>PlayCreatureBleed</c> takes a bare float precisely so the blood system never needs an
        /// opinion about what a shotgun is.
        /// </summary>
        private static float AmmoScale(WeaponAmmoType ammo)
        {
            switch (ammo)
            {
                case WeaponAmmoType.SmallCaliberRounds:
                    return 1.0f;
                case WeaponAmmoType.HeavyCaliberRounds:
                    return 1.45f;
                case WeaponAmmoType.ShotgunShells:
                    return 1.7f;
                case WeaponAmmoType.Grenades:
                    return 2.2f;
                case WeaponAmmoType.Fuel:
                    // The flamethrower resolves damage without producing a WeaponHit, so this arm
                    // is unreachable today. 1.0 rather than a guess at what burning should look
                    // like: an unreachable branch that asserts a number is a claim nobody checked.
                    return 1.0f;
                default:
                    return 1.0f;
            }
        }

        /// <summary>
        /// Bleed a creature at a hit's contact point.
        ///
        /// <b>The direction is the round's, not the surface's.</b> <c>hit.Normal</c> points back out
        /// of the creature toward the shooter, so it is negated: blood follows the bullet through
        /// and sprays onto whatever is behind the target. Handing the raw normal to the spray would
        /// paint the wall the shooter is standing against.
        /// </summary>
        internal static void Play(
            WeaponHit hit, EnemyAI enemy, ImpactMaterial material, int contacts, WeaponAmmoType ammo)
        {
            if (!Enabled || enemy == null || !ImpactMaterialCatalog.Bleeds(material))
                return;

            // Experience.BloodFX moved out of Y4NGZCompany.dll into its own Y4NGZBloodFX.dll
            // plugin (Y4NGZCompany#393). Neither is a dependency of Better Armory, and the blood
            // plugin is separately installable, so touching BloodFXCreatureBlood is never
            // unconditionally safe — the type reference sits in a non-inlined method behind a
            // presence gate, the same idiom the CCTV bridges use.
            if (!BloodFxPluginPresent())
            {
                if (WeaponVfxDiagnostics.Once("impact.creature.blood.plugin-absent"))
                {
                    WeaponVfxDiagnostics.Emit(
                        "Creature blood (#120) is unavailable: the Y4NGZBloodFX plugin " +
                        "(com.y4ngz.bloodfx) is not installed. Flesh and insect creatures will " +
                        "draw no impact effect.");
                }

                return;
            }

            PlayViaBloodFx(hit, enemy, material, contacts, ammo);
        }

        private static bool? _bloodFxPluginPresent;

        private static bool BloodFxPluginPresent()
        {
            if (!_bloodFxPluginPresent.HasValue)
                _bloodFxPluginPresent = BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("com.y4ngz.bloodfx");
            return _bloodFxPluginPresent.Value;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void PlayViaBloodFx(
            WeaponHit hit, EnemyAI enemy, ImpactMaterial material, int contacts, WeaponAmmoType ammo)
        {
            if (!BloodFxBridge.IsAvailable)
            {
                // One line, once. A creature that resolves as Flesh and then draws nothing is
                // otherwise indistinguishable from a broken effect — the same failure mode the
                // classification log exists to separate.
                if (WeaponVfxDiagnostics.Once("impact.creature.blood.unavailable"))
                {
                    WeaponVfxDiagnostics.Emit(
                        "Creature blood (#120) is unavailable: Y4NGZBloodFX is disabled in " +
                        "config or its bundle did not load. Flesh and insect creatures will draw no " +
                        "impact effect. Check '[08 - Blood FX] Enabled' in com.y4ngz.bloodfx.cfg and " +
                        "the Y4NGZBloodFX log.");
                }

                return;
            }

            Vector3 travel = hit.Normal.sqrMagnitude > 1e-6f ? -hit.Normal.normalized : Vector3.zero;
            Color tint = ImpactMaterialCatalog.BloodTint(material);
            float scale = Mathf.Max(0.01f, BurstScale * AmmoScale(ammo));

            bool drew = BloodFxBridge.PlayCreatureBleed(
                enemy.GetInstanceID(), hit.Point, travel, tint, contacts, scale);

            // Per material AND per ammo family, rather than per session. Flesh working says nothing
            // about whether the insect tint resolved, and since #147 the burst size varies by
            // weapon too — one shared key would let whichever fired first hide every other
            // combination for the whole run, which is the failure the per-material key already
            // existed to prevent.
            if (WeaponVfxDiagnostics.Once("impact.creature.blood." + material + "." + ammo))
            {
                WeaponVfxDiagnostics.Emit(
                    $"Creature blood (#120). material={material} " +
                    $"tint=({tint.r:F2},{tint.g:F2},{tint.b:F2},{tint.a:F2})" +
                    $"{(tint.a > 0f ? string.Empty : " [authored asset colour]")} " +
                    $"enemy='{enemy.GetType().Name}' contacts={contacts} " +
                    $"ammo={ammo} scale={scale:F2} (burst={BurstScale:F2} x ammo={AmmoScale(ammo):F2}) " +
                    $"point={hit.Point.ToString("F3")} travel={travel.ToString("F3")} drew={drew}. " +
                    "drew=False is normal for a gated event (too far, or rate limited); " +
                    "enable '[08 - Blood FX] Debug Logging' in com.y4ngz.bloodfx.cfg " +
                    "(Y4NGZBloodFX plugin) for the reason.");
            }
        }
    }
}
