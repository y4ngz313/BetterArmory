using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Which pair of clips of the shared foley pool an item plays: one drop clip and one holster
    /// clip per family (#473, #647). Decision 5 of #469 (Lawson, 2026-09-28): fixed per weapon
    /// family, never randomised per event. #647 splits the holster clip out of the drop clip:
    /// the drop plays only when the item hits the ground, grab and pocket play the short holster.
    /// </summary>
    internal enum FoleyFamily
    {
        /// <summary>Drop <c>firearm_drop_ufx_1.ogg</c>, holster <c>firearm_holster_longgun.ogg</c>,
        /// the heavier body: Heavy Shotgun, MX16A4, Kar98K, Flamethrower, RPG-7, Chainsaw.</summary>
        LongGun,
        /// <summary>Drop <c>firearm_drop_ufx_5.ogg</c>, holster <c>firearm_holster_pistol.ogg</c>,
        /// the lighter body: Revolver, X18, and the drop and pocket of every ammo pickup, the
        /// Rocket (#531) included.</summary>
        Pistol,
    }

    /// <summary>
    /// Authored loose firearm audio shared by cloned weapons and weapons migrated onto the native
    /// base through <see cref="WeaponRuntimeRegistry"/>.
    /// The clips are loose .ogg files in the same WeaponAssets folder the meshes/textures ship in and
    /// are decoded at runtime with <see cref="UnityWebRequestMultimedia"/>, mirroring
    /// <see cref="AmmoPickupRegistry"/> — no AssetBundle / Unity-version coupling.
    ///
    /// Every slot maps onto a field the vanilla <c>ShotgunItem</c> already plays, so the audio rides
    /// the vanilla (already networked) fire/reload paths and no new RPC is introduced:
    /// <c>gunShootSFX</c> (RoundManager.PlayRandomClip on fire), <c>noAmmoSFX</c> (dry fire),
    /// <c>gunReloadSFX</c> (reload start), <c>gunReloadFinishSFX</c> (reload close/rack), plus the
    /// <c>Item</c>'s <c>grabSFX</c> / <c>dropSFX</c> / <c>pocketSFX</c>. Built-in weapons and ammo
    /// use the two-family <see cref="FoleyFamily"/> pool (a drop clip and a holster clip each);
    /// external weapons may override each event.
    /// Migrated sets map onto the corresponding <see cref="Y4NGZWeaponBase"/> fields, so a
    /// migration preserves the same clips without keeping the vanilla weapon implementation.
    ///
    /// This class also owns the audio BUS: the vanilla shotgun's <c>gunAudio</c> (reload, safety and
    /// Foley) and <c>gunShootAudio</c> (shots) sources are the reference every Better Armory source is
    /// routed and attenuated like, so our items sit in the same mixer group as every other gun.
    ///
    /// Decoding is asynchronous, so <see cref="TryApplyAll"/> is idempotent and re-applies to the
    /// registered template, the shared <c>Item</c> and any already-spawned instance.
    /// </summary>
    internal static class WeaponSoundRegistry
    {
        private sealed class WeaponSoundSet
        {
            public string ConfigId;
            public string Label;
            public FoleyFamily? Foley;
            public string AssetDirectory;
            public FoleyOverride? GrabFoley;
            public FoleyOverride? PocketFoley;
            public FoleyOverride? DropFoley;
            public AudioClip GrabClip;
            public AudioClip PocketClip;
            public AudioClip DropClip;
            public string[] FireFiles = Array.Empty<string>();
            /// <summary>Moving-action sounds layered over each shot, index-aligned with
            /// <see cref="FireMechanicalDelaySeconds"/> (seconds from the shot). The loose-.ogg
            /// counterpart of <see cref="WeaponModelAssetSet.FireMechanicalClipNames"/>.</summary>
            public string[] FireMechanicalFiles = Array.Empty<string>();
            public float[] FireMechanicalDelaySeconds;
            /// <summary>One additive cue after each shot (#680 D14), the Kar98K's bolt settle. It
            /// never replaces or joins the mechanical slots above (the Kar98K's ship in its bundle),
            /// and its delay never reaches the fire gate. Played at unity gain.</summary>
            public string FireFollowThroughFile;
            public float FireFollowThroughDelaySeconds;
            public string NoAmmoFile;
            public string ReloadStartFile;
            public string ReloadFinishFile;
            /// <summary>The per-round beat of a staged reload, for a weapon whose native config
            /// declares <see cref="WeaponConfig.HasStagedReload"/>. Native only: the clone
            /// generation rides vanilla's reload, which exposes exactly two audio moments and has
            /// nowhere to hang a third.</summary>
            public string ReloadStageLoopFile;
            public string ReloadSpinFile;
            /// <summary>The Revolver's ejector-rod push (#680), a staged cue between the opening cue
            /// and the first round. Native only, like the spin.</summary>
            public string ReloadEjectFile;

            public AudioClip[] FireClips;
            /// <summary>Index-aligned with <see cref="FireMechanicalFiles"/>: a clip that fails to
            /// decode stays a null slot instead of shifting the next sound onto the wrong beat.</summary>
            public AudioClip[] FireMechanicalClips;
            public AudioClip FireFollowThroughClip;
            public AudioClip NoAmmoClip;
            public AudioClip ReloadStartClip;
            public AudioClip ReloadFinishClip;
            public AudioClip ReloadStageLoopClip;
            public AudioClip ReloadSpinClip;
            public AudioClip ReloadEjectClip;

            public bool HasAnyClip =>
                (FireClips != null && FireClips.Length > 0)
                || FireMechanicalClips != null
                || FireFollowThroughClip != null
                || NoAmmoClip != null
                || ReloadStartClip != null
                || ReloadFinishClip != null
                || ReloadStageLoopClip != null
                || ReloadSpinClip != null
                || ReloadEjectClip != null
                || GrabFoley.HasValue || PocketFoley.HasValue || DropFoley.HasValue
                || (Foley.HasValue
                    && (_loadSettled || FoleyClip(Foley.Value) != null || HolsterClip(Foley.Value) != null));
        }

        /// <summary>The shared DROP pool, indexed by <see cref="FoleyFamily"/>. Decoded through
        /// <see cref="ClipCache"/> like every other loose clip. <c>dropSFX</c> only: grab and pocket
        /// take <see cref="HolsterFiles"/>.</summary>
        private static readonly string[] FoleyFiles =
        {
            "firearm_drop_ufx_1.ogg", // FoleyFamily.LongGun
            "firearm_drop_ufx_5.ogg", // FoleyFamily.Pistol
        };

        private static readonly AudioClip[] FoleyClips = new AudioClip[FoleyFiles.Length];

        /// <summary>The shared HOLSTER pool (#647), indexed by <see cref="FoleyFamily"/>, decoded in
        /// the same pass as <see cref="FoleyFiles"/>. <c>grabSFX</c> and <c>pocketSFX</c>: vanilla
        /// plays these when an item is pocketed, switched to on the hotbar or picked up, none of
        /// which is a drop.</summary>
        private static readonly string[] HolsterFiles =
        {
            "firearm_holster_longgun.ogg", // FoleyFamily.LongGun
            "firearm_holster_pistol.ogg", // FoleyFamily.Pistol
        };

        private static readonly AudioClip[] HolsterClips = new AudioClip[HolsterFiles.Length];

        /// <summary>The wall case's latch-and-swing, decoded in the pool pass and played by
        /// <see cref="WallMountCase"/> when a case opens live.</summary>
        private const string CaseOpenFile = "wall_case_open.ogg";

        private static AudioClip _caseOpenClip;

        /// <summary>Named loose .ogg effect clips (e.g. Extinguisher pressurized SFX, Flare, Cryo,
        /// Net Gun, Riot Shield) decoded once in the pool pass and fetched by cue key.</summary>
        private static readonly (string Cue, string FileName)[] EffectClipManifest =
        {
            ("extinguisher_start_burst", "extinguisher_start_burst.ogg"),
            ("extinguisher_spray_loop", "extinguisher_spray_loop.ogg"),
            ("extinguisher_release_tail", "extinguisher_release_tail.ogg"),
            ("extinguisher_empty_sputter", "extinguisher_empty_sputter.ogg"),
            ("flare_strike_ignite", "flare_strike_ignite.ogg"),
            ("flare_burn_loop", "flare_burn_loop.ogg"),
            ("flare_throw_whoosh", "flare_throw_whoosh.ogg"),
            ("cryo_detonate", "cryo_detonate.ogg"),
            ("cryo_freeze_crack", "cryo_freeze_crack.ogg"),
            ("cryo_shatter", "cryo_shatter.ogg"),
            ("cryo_thaw_hiss", "cryo_thaw_hiss.ogg"),
            ("gl_bounce", "gl_bounce.ogg"),
            ("netgun_capture_wrap", "netgun_capture_wrap.ogg"),
            ("netgun_struggle_creak", "netgun_struggle_creak.ogg"),
            ("netgun_snap_free", "netgun_snap_free.ogg"),
            ("shield_slide_open", "shield_slide_open.ogg"),
            ("shield_slide_close", "shield_slide_close.ogg"),
            ("shield_fold_stop", "shield_fold_stop.ogg"),
            ("shield_brace_clack", "shield_brace_clack.ogg"),
            ("shield_melee_block", "shield_melee_block.ogg"),
            ("shield_bullet_ricochet", "shield_bullet_ricochet.ogg"),
            ("shield_heavy_impact", "shield_heavy_impact.ogg"),
            ("shield_bash", "shield_bash.ogg"),
        };

        private static readonly Dictionary<string, AudioClip> EffectClips =
            new Dictionary<string, AudioClip>(StringComparer.Ordinal);

        /// <summary>Built-in sound sets, followed by external registrations. Append-only because
        /// the single decode coroutine can be suspended part way through any set.</summary>
        private static readonly List<WeaponSoundSet> Sets = new List<WeaponSoundSet>
        {
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.HeavyShotgunId,
                Label = "Heavy Shotgun",
                Foley = FoleyFamily.LongGun,
                FireFiles = new[] { "shotgun_fire_ufx_1.ogg", "shotgun_fire_ufx_2.ogg" },
                // Shipped Fire prop: pump rear stop f20/30, home f29. The loose rack's first
                // dominant 10 ms RMS clack is at .21 s (second at .56 s), so start at .456667 s
                // to land the first clack on f20. The reload uses the same measured clip (#680).
                FireMechanicalFiles = new[] { "shotgun_racking_ufx_3.ogg" },
                FireMechanicalDelaySeconds = new[] { 0.456667f },
                NoAmmoFile = "shotgun_no_ammo.ogg",
                // A tube reload has no distinct opening cue — the hand just reaches for a shell —
                // so the slug-in moved from the bracket's start slot to the PER-SHELL slot with #79,
                // where it plays once per shell the loop commits instead of once per reload input.
                // ReloadStartFile is therefore deliberately null: ApplyClips routes it into
                // ReloadStageStartClip, and this weapon wants nothing there. The racking clip still
                // closes the sequence, now after the last shell rather than after the only one.
                ReloadStartFile = null,
                ReloadFinishFile = "shotgun_racking_ufx_3.ogg",
                ReloadStageLoopFile = "shotgun_reloading_slug_in_ufx_2.ogg",
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.RevolverId,
                Label = "Revolver",
                Foley = FoleyFamily.Pistol,
                FireFiles = new[] { "revolver_fire_ufx_1.ogg" },
                NoAmmoFile = "pistol_universal_empty_barrel_ufx_1.ogg",
                // Barrel out on the way in, barrel in on the way out. Under the clone these were
                // the only two audio moments vanilla's reload exposed, and
                // revolver_reload_round_in.ogg shipped unused for want of a per-round hook. The
                // native migration (#117) gives it one: the config's staged reload plays start +
                // one loop per chamber + end, so all three clips now land where they belong.
                ReloadStartFile = "revolver_reload_barrel_out.ogg",
                ReloadFinishFile = "revolver_reload_barrel_in.ogg",
                ReloadStageLoopFile = "revolver_reload_round_in.ogg",
                ReloadSpinFile = "revolver_cylinder_spin.ogg",
                // The ejector-rod push (#680), timed by WeaponConfig.ReloadEjectCueSeconds.
                ReloadEjectFile = "revolver_reload_ejector_rod.ogg",
            },
            // FOLEY ONLY (#284, #473). These three ship their whole fire/reload mix in their own
            // FPSAnimationPack bundles, which the loose-.ogg path must not touch — every other slot
            // is deliberately left null so ApplyClips skips it and the bundled audio survives. The
            // gap this closes is the Item's grab/pocket/drop, which no bundle carries: they are
            // vanilla Item fields, and without the pool these weapons borrowed the vanilla
            // shotgun's. The Kar98K's one addition is the follow-through slot, which is additive
            // and leaves its bundled bolt Open/Close mechanical cues untouched (#680 D14).
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.MX16A4Id,
                Label = "MX16A4",
                Foley = FoleyFamily.LongGun,
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.Kar98KId,
                Label = "Kar98K",
                Foley = FoleyFamily.LongGun,
                // Bolt settle (ElevenLabs take 2, Lawson's pick; 0.447 s, transient 0.010 s in).
                // Decode of the FP arms Fire take: the rifle glides back to the shoulder over
                // f31-f40 (1.033-1.333 s) and its largest contact change is f39 = 1.300 s.
                FireFollowThroughFile = "kar98k_bolt_settle.ogg",
                FireFollowThroughDelaySeconds = 1.30f,
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.X18Id,
                Label = "X18",
                Foley = FoleyFamily.Pistol,
            },
            // Foley only, on the same terms as the three above (#531): the launch and reload takes
            // ship in ba-rpg7-world.armorybundle, and a launcher carries like a long gun.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.Rpg7Id,
                Label = "RPG-7",
                Foley = FoleyFamily.LongGun,
            },
            // Foley only, on the same terms again (#531): the engine and starter-cord clips ship in
            // ba-chainsaw-world.armorybundle and the chainsaw driver plays them itself, and a
            // two-handed saw carries like a long gun.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.ChainsawId,
                Label = "Chainsaw",
                Foley = FoleyFamily.LongGun,
            },
            // Foley only, on the same terms again (#675): the swing and hit clips ship in
            // ba-fireaxe-world.armorybundle and MeleeSwingDriver plays them itself. FoleyFamily has
            // only gun families, and LongGun is the heavier body.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.FireAxeId,
                Label = "Fire Axe",
                Foley = FoleyFamily.LongGun,
            },
            // Foley only, on the same terms again (#675): the spray hiss is the shared
            // extinguish_hiss fire cue, played by the extinguisher's own driver. A metal cylinder
            // carries like a long gun.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.ExtinguisherId,
                Label = "Extinguisher",
                Foley = FoleyFamily.LongGun,
            },
            // Foley only, on the Fire Axe's terms (#675): MeleeSwingDriver plays the swing and hit
            // itself (the vanilla shovel's until the crowbar ships its own). FoleyFamily has only
            // gun families, and LongGun is the heavier body.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.CrowbarId,
                Label = "Crowbar",
                Foley = FoleyFamily.LongGun,
            },
            // Foley only, as the crowbar's: MeleeSwingDriver plays the swing and hit itself (the
            // vanilla shovel's, M3 shipped no machete audio). LongGun is the heavier body.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.MacheteId,
                Label = "Machete",
                Foley = FoleyFamily.LongGun,
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.GrenadeLauncherId,
                Label = "MGL-6 Grenade Launcher",
                Foley = FoleyFamily.LongGun,
                FireFiles = new[] { "gl_fire_thump.ogg" },
                NoAmmoFile = "shotgun_no_ammo.ogg",
                ReloadStartFile = "gl_drum_open.ogg",
                ReloadFinishFile = "gl_drum_close.ogg",
                ReloadStageLoopFile = "gl_round_insert.ogg",
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.NetGunId,
                Label = "Net Gun",
                Foley = FoleyFamily.LongGun,
                FireFiles = new[] { "netgun_fire_thump.ogg" },
                NoAmmoFile = "shotgun_no_ammo.ogg",
                ReloadStartFile = "netgun_reload.ogg",
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.RiotShieldId,
                Label = "Riot Shield",
                Foley = FoleyFamily.LongGun,
            },
            // The remaining clone's stream stays bundled; its tank-swap cue is loose and read by
            // FlamethrowerStreamDriver, never substituted with a shell or magazine sound.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.FlameThrowerId,
                Label = "Flamethrower",
                Foley = FoleyFamily.LongGun,
                ReloadStartFile = "flamethrower_reload_tank_swap.ogg",
            },
        };

        /// <summary>Adds an external Foley set. Each event inherits its optional family unless
        /// explicitly overridden, including silence. The next apply starts any newly queued load,
        /// even after the initial one-shot decode has settled.</summary>
        internal static void AddExternal(ExternalWeapon weapon)
        {
            string configId = weapon.Definition.Id;
            FoleyFamily? foley = weapon.Foley;
            if (string.IsNullOrWhiteSpace(configId) || SetFor(configId) != null
                || (foley.HasValue && ((int)foley.Value < 0 || (int)foley.Value >= FoleyFiles.Length
                    || (int)foley.Value >= HolsterFiles.Length)))
                return;

            Sets.Add(new WeaponSoundSet
            {
                ConfigId = configId,
                Label = string.IsNullOrEmpty(weapon.Definition.DisplayName) ? configId : weapon.Definition.DisplayName,
                Foley = foley,
                AssetDirectory = weapon.AssetDirectory,
                GrabFoley = weapon.GrabFoley,
                PocketFoley = weapon.PocketFoley,
                DropFoley = weapon.DropFoley,
            });
            // New ownership must reach pre-existing instances even if it decodes no new clip.
            _decodedRevision++;
            _loadSettled = false;
        }

        private static readonly Dictionary<string, AudioClip> ClipCache =
            new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> MissingWarned =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool _loadStarted;
        private static bool _loadRunning;
        private static int _nextSetToLoad;
        private static AudioClip _silentFoleyClip;

        /// <summary>The queued load pass has finished or given up, so its slots hold their final
        /// values. Gates <see cref="LogFoley"/>: a line written before this would report a clip
        /// that is merely still decoding as missing.</summary>
        private static bool _loadSettled;

        /// <summary>The vanilla shotgun's reload/safety source and its shot source, captured at
        /// <c>StartOfRound.Awake</c> by <see cref="CaptureVanillaGunBus"/>. Measured on the shipped
        /// prefab (2026-09-28): both route to the <c>SFX</c> mixer group; <c>gunAudio</c> is
        /// linear 5.9-20.52 m, <c>gunShootAudio</c> linear 26.3-60 m.</summary>
        private static AudioSource _vanillaFoleyBus;
        private static AudioSource _vanillaShotBus;
        private static bool _busLookedUp;

        /// <summary>The last Foley line written per item, so <see cref="LogFoley"/> writes one line
        /// per item and a second only if what it reports actually changed.</summary>
        private static readonly Dictionary<string, string> FoleyLogged =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Bumped whenever a clip is assigned (decoded or cached) or external ownership
        /// is added; compared against <see cref="_sweptRevision"/> so the <c>Resources.FindObjectsOfTypeAll</c> sweep over
        /// spawned instances only runs when it can actually change something. Without the gate the
        /// sweep ran on EVERY <see cref="TryApplyAll"/> — the ExtremeStep profiler (2026-08-06)
        /// measured it as the 42-117 ms body of each dev-spawn key press, because
        /// <c>WeaponRegistry.TryRegisterAll</c> re-enters here on every spawn.</summary>
        private static int _decodedRevision;
        private static int _sweptRevision = -1;

        /// <summary>
        /// Idempotent. Applies whatever is already decoded to the registered template/item/instances
        /// and starts the one-shot pool decode plus any newly registered sets. Safe before
        /// registration — the apply pass simply finds nothing yet.
        /// </summary>
        internal static void TryApplyAll()
        {
            try
            {
                ApplyToRegisteredItems();
                TryBeginLoad();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound apply failed safely; unapplied slots keep their current audio: {e.Message}");
            }
        }

        /// <summary>Applies the authored clips to one live instance (called when a weapon is equipped,
        /// which covers instances that spawned before the decode finished). No-op for vanilla items.</summary>
        internal static void ApplyToInstance(ShotgunItem shotgun)
        {
            try
            {
                if (shotgun == null)
                    return;

                Y4NGZWeaponItem weapon = shotgun.GetComponent<Y4NGZWeaponItem>();
                if (weapon == null)
                    return;

                WeaponSoundSet set = SetFor(weapon.ConfigId);
                if (set == null || !set.HasAnyClip)
                    return;

                ApplyClips(shotgun, set);
                ApplyFoley(shotgun.itemProperties, set);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound instance apply failed safely: {e.Message}");
            }
        }

        /// <summary>Native counterpart used by migrated weapons. Existing native bundle audio is
        /// untouched because only non-null loose slots are assigned. The root source takes the
        /// vanilla Foley bus here too, for an instance that was spawned before the bus was captured
        /// onto its template.</summary>
        internal static void ApplyToInstance(Y4NGZWeaponBase weapon)
        {
            try
            {
                if (weapon == null)
                    return;

                ApplyFoleyBus(weapon.GetComponent<AudioSource>());

                WeaponSoundSet set = SetFor(weapon.ConfigId);
                if (set == null || !set.HasAnyClip)
                    return;

                ApplyClips(weapon, set);
                ApplyFoley(weapon.itemProperties, set);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Native weapon sound instance apply failed safely: {e.Message}");
            }
        }

        /// <summary>
        /// The loose-.ogg slots this weapon OWNS, for the native registry's startup audio line.
        /// Returns null when no set claims the weapon.
        ///
        /// Reports what is declared and, separately, how much has decoded, because those are two
        /// different facts at the moment that line is written: the decode is asynchronous and
        /// <see cref="TryApplyAll"/> re-applies each clip as it lands, so "0 decoded" one line into
        /// the log is normal, while a slot that never decodes is a missing payload. Counting only
        /// resolved clips would have made a weapon whose whole mix ships beside the DLL report as
        /// having no authored audio at all (#356).
        /// </summary>
        internal static string DescribeAuthoredSlots(string configId)
        {
            WeaponSoundSet set = SetFor(configId);
            if (set == null)
                return null;

            int declared = 0;
            int decoded = 0;
            var slots = new List<string>();

            if (set.FireFiles != null && set.FireFiles.Length > 0)
            {
                declared += set.FireFiles.Length;
                decoded += set.FireClips?.Length ?? 0;
                slots.Add($"fire x{set.FireFiles.Length}");
            }
            if (set.FireMechanicalFiles != null && set.FireMechanicalFiles.Length > 0)
            {
                declared += set.FireMechanicalFiles.Length;
                if (set.FireMechanicalClips != null)
                    foreach (AudioClip clip in set.FireMechanicalClips)
                        decoded += clip != null ? 1 : 0;
                slots.Add($"fireMechanical x{set.FireMechanicalFiles.Length}");
            }
            if (set.FireFollowThroughFile != null)
            {
                declared++;
                decoded += set.FireFollowThroughClip != null ? 1 : 0;
                slots.Add("fireFollowThrough");
            }
            if (set.NoAmmoFile != null)
            {
                declared++;
                decoded += set.NoAmmoClip != null ? 1 : 0;
                slots.Add("dryFire");
            }
            if (set.ReloadStartFile != null)
            {
                declared++;
                decoded += set.ReloadStartClip != null ? 1 : 0;
                slots.Add("reloadStart");
            }
            if (set.ReloadStageLoopFile != null)
            {
                declared++;
                decoded += set.ReloadStageLoopClip != null ? 1 : 0;
                slots.Add("reloadPerRound");
            }
            if (set.ReloadFinishFile != null)
            {
                declared++;
                decoded += set.ReloadFinishClip != null ? 1 : 0;
                slots.Add("reloadFinish");
            }
            if (set.ReloadSpinFile != null)
            {
                declared++;
                decoded += set.ReloadSpinClip != null ? 1 : 0;
                slots.Add("reloadSpin");
            }
            if (set.ReloadEjectFile != null)
            {
                declared++;
                decoded += set.ReloadEjectClip != null ? 1 : 0;
                slots.Add("reloadEject");
            }
            if (set.Foley.HasValue
                && (!set.GrabFoley.HasValue || !set.PocketFoley.HasValue || !set.DropFoley.HasValue))
            {
                string events = !set.GrabFoley.HasValue
                    ? (!set.PocketFoley.HasValue
                        ? (!set.DropFoley.HasValue ? "grab/pocket/drop" : "grab/pocket")
                        : (!set.DropFoley.HasValue ? "grab/drop" : "grab"))
                    : (!set.PocketFoley.HasValue
                        ? (!set.DropFoley.HasValue ? "pocket/drop" : "pocket")
                        : "drop");
                declared += 2;
                decoded += FoleyClip(set.Foley.Value) != null ? 1 : 0;
                decoded += HolsterClip(set.Foley.Value) != null ? 1 : 0;
                slots.Add($"foley drop {FoleyFiles[(int)set.Foley.Value]}, holster " +
                    $"{HolsterFiles[(int)set.Foley.Value]} ({events})");
            }
            DescribeFoleyOverride(slots, "grab", set.GrabFoley, set.GrabClip, ref declared, ref decoded);
            DescribeFoleyOverride(slots, "pocket", set.PocketFoley, set.PocketClip, ref declared, ref decoded);
            DescribeFoleyOverride(slots, "drop", set.DropFoley, set.DropClip, ref declared, ref decoded);

            if (slots.Count == 0)
                return null;

            return $"loose={declared} ({string.Join(", ", slots.ToArray())}; decoded {decoded}/{declared})";
        }

        private static void DescribeFoleyOverride(List<string> slots, string eventName,
            FoleyOverride? value, AudioClip clip, ref int declared, ref int decoded)
        {
            if (!value.HasValue)
                return;

            if (string.IsNullOrWhiteSpace(value.Value.FileName))
            {
                slots.Add(eventName + " silent");
                return;
            }

            declared++;
            decoded += clip != null ? 1 : 0;
            slots.Add($"{eventName} {value.Value.FileName} (silent until decoded)");
        }

        /// <summary>Whether a loose set claims this weapon's fire variations. Declared, not decoded:
        /// the caller is reporting ownership, and a slot this route owns is never left to the
        /// vanilla fallback however late it resolves.</summary>
        internal static bool DeclaresFireClips(string configId)
        {
            WeaponSoundSet set = SetFor(configId);
            return set != null && set.FireFiles != null && set.FireFiles.Length > 0;
        }

        /// <summary>Whether a loose set claims this weapon's dry-fire clip. Declared, not decoded;
        /// see <see cref="DeclaresFireClips"/>.</summary>
        internal static bool DeclaresDryFireClip(string configId)
        {
            WeaponSoundSet set = SetFor(configId);
            return set != null && set.NoAmmoFile != null;
        }

        /// <summary>The decoded loose reload-start clip, or null while missing/pending. No fallback.</summary>
        internal static AudioClip GetReloadStartClip(string configId) => SetFor(configId)?.ReloadStartClip;

        /// <summary>The DROP pool clip for a family, or null until it has decoded.</summary>
        internal static AudioClip FoleyClip(FoleyFamily family) => FoleyClips[(int)family];

        /// <summary>The HOLSTER pool clip for a family, or null until it has decoded.</summary>
        internal static AudioClip HolsterClip(FoleyFamily family) => HolsterClips[(int)family];

        /// <summary>The wall case's open sound, or null until it has decoded.</summary>
        internal static AudioClip CaseOpenClip => _caseOpenClip;

        /// <summary>A loose .ogg effect clip by cue name, or null if absent/not yet decoded.</summary>
        internal static AudioClip GetEffectClip(string cue) =>
            cue != null && EffectClips.TryGetValue(cue, out AudioClip clip) ? clip : null;

        /// <summary>
        /// What a family's <c>pocketSFX</c> (and a built-in weapon's <c>grabSFX</c>) should hold:
        /// the holster clip once decoded; the silent clip once the pool has settled with the
        /// holster still missing (absent or undecodable file); null while the pool is pending, so
        /// a caller leaves the field untouched. Never the drop clip: a pocket or a hotbar switch
        /// that plays the drop clatter is exactly what #647 removes.
        /// </summary>
        internal static AudioClip ResolvePocketClip(FoleyFamily family)
        {
            AudioClip holster = HolsterClips[(int)family];
            if (holster != null)
                return holster;

            return _loadSettled ? SilentFoleyClip() : null;
        }

        /// <summary>Starts the one-shot decode without applying anything. For
        /// <see cref="AmmoPickupRegistry"/>, which registers pre-host and needs the pool for its
        /// drop and pocket long before the first <c>StartOfRound.Awake</c> reaches
        /// <see cref="TryApplyAll"/>; starting there means the drop and holster clips are decoded
        /// before any item can be dropped or pocketed.</summary>
        internal static void TryBeginFoleyLoad() => TryBeginLoad();

        /// <summary>
        /// Record the vanilla shotgun's two sources as the bus reference. Called on every
        /// <c>StartOfRound.Awake</c> by <see cref="NativeWeaponRegistry.TryApplyWeaponAudio"/>, the
        /// first point that prefab is loaded; a null source leaves every Better Armory source on the
        /// settings it was built with, and says so once.
        /// </summary>
        internal static void CaptureVanillaGunBus(ShotgunItem source)
        {
            _vanillaFoleyBus = source != null ? source.gunAudio : null;
            _vanillaShotBus = source != null ? source.gunShootAudio : null;
            if (!_busLookedUp && (_vanillaFoleyBus == null || _vanillaShotBus == null))
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons] The vanilla shotgun's gunAudio/gunShootAudio could not be found; " +
                    "Better Armory sources keep their built-in routing (no mixer group).");
            _busLookedUp = true;
        }

        /// <summary>Route and attenuate a weapon's Foley source (reload, safety, dry fire, grab,
        /// pocket, drop) exactly like the vanilla shotgun's <c>gunAudio</c>.</summary>
        internal static void ApplyFoleyBus(AudioSource target) => CopyBus(_vanillaFoleyBus, target);

        /// <summary>Mixer group only, for a source whose attenuation is authored for what it plays
        /// (the ammo boxes, the flamethrower stream loop) but which must still sit on the same bus
        /// as every other gun sound.</summary>
        internal static void ApplyFoleyBusGroup(AudioSource target)
        {
            if (target != null && _vanillaFoleyBus != null)
                target.outputAudioMixerGroup = _vanillaFoleyBus.outputAudioMixerGroup;
        }

        /// <summary>
        /// A second source on <paramref name="host"/> for gunshots only, routed and attenuated like
        /// the vanilla shotgun's <c>gunShootAudio</c>. Shots randomise pitch, and a source's pitch
        /// applies to every one-shot it plays: sharing the Foley source carried the last shot's pitch
        /// into the rack, the reload cues and the drop (#473). Vanilla keeps the two apart for the
        /// same reason, and its shot source reaches 60 m where the Foley one stops at 20.5 m.
        /// Added after the Foley source, so <c>GetComponent&lt;AudioSource&gt;()</c> — which vanilla
        /// uses for the drop — still returns the Foley one.
        /// </summary>
        internal static AudioSource AddShotSource(GameObject host)
        {
            if (host == null)
                return null;

            AudioSource source = host.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.dopplerLevel = 0f;
            // What the single shared source was built with (NativeWeaponRegistry.BuildPrefab);
            // replaced below whenever the vanilla shot bus was found.
            source.spatialBlend = 1f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.maxDistance = 60f;
            CopyBus(_vanillaShotBus, source);
            return source;
        }

        private static void CopyBus(AudioSource from, AudioSource to)
        {
            if (from == null || to == null)
                return;

            to.outputAudioMixerGroup = from.outputAudioMixerGroup;
            to.spatialBlend = from.spatialBlend;
            to.rolloffMode = from.rolloffMode;
            if (from.rolloffMode == AudioRolloffMode.Custom)
                to.SetCustomCurve(AudioSourceCurveType.CustomRolloff,
                    from.GetCustomCurve(AudioSourceCurveType.CustomRolloff));
            to.minDistance = from.minDistance;
            to.maxDistance = from.maxDistance;
        }

        /// <summary>
        /// One Info line per weapon or ammo box naming the clips its grab, drop and pocket will play
        /// and the mixer group its item source routes to — the fact a play session could not
        /// establish before #473 (which grabs and drops were silent was not provable from the log).
        /// Written once the pool has settled and the bus has been looked up, and again only if the
        /// reported state changes.
        /// </summary>
        internal static void LogFoley(string prefix, string label, Item item, AudioSource source)
        {
            if (!_loadSettled || !_busLookedUp || item == null)
                return;

            string bus = source != null && source.outputAudioMixerGroup != null
                ? source.outputAudioMixerGroup.name
                : "<none>";
            string line = $"{prefix} {label} foley: grab={ClipName(item.grabSFX)} " +
                $"drop={ClipName(item.dropSFX)} pocket={ClipName(item.pocketSFX)} bus={bus}.";
            if (FoleyLogged.TryGetValue(label, out string previous) && previous == line)
                return;

            FoleyLogged[label] = line;
            Plugin.Log?.LogInfo(line);
        }

        private static string ClipName(AudioClip clip) => clip != null ? "'" + clip.name + "'" : "NULL";

        private static AudioClip SilentFoleyClip()
        {
            if (_silentFoleyClip == null)
            {
                // Unity zero-initializes the sample. A real clip avoids the warning emitted by
                // AudioSource.PlayOneShot(null) on vanilla's unguarded slot-switch/pocket paths.
                _silentFoleyClip = AudioClip.Create("Y4NGZ_SilentFoley", 1, 1, 44100, false);
                _silentFoleyClip.hideFlags = HideFlags.HideAndDontSave;
            }
            return _silentFoleyClip;
        }

        private static void ApplyFoley(Item item, WeaponSoundSet set)
        {
            if (item == null)
                return;

            AudioClip drop = set.Foley.HasValue ? FoleyClip(set.Foley.Value) : null;
            AudioClip holster = set.Foley.HasValue ? ResolvePocketClip(set.Foley.Value) : null;
            // Overrides own the slot even while pending or failed. Never restore family audio
            // over an intentional silence or a missing external file. Grab and pocket take the
            // holster clip, drop takes the drop clip (#647).
            if (set.GrabFoley.HasValue)
                item.grabSFX = set.GrabClip != null ? set.GrabClip : SilentFoleyClip();
            else if (holster != null)
                item.grabSFX = holster;
            if (set.PocketFoley.HasValue)
                item.pocketSFX = set.PocketClip != null ? set.PocketClip : SilentFoleyClip();
            else if (holster != null)
                item.pocketSFX = holster;
            if (set.DropFoley.HasValue)
                item.dropSFX = set.DropClip != null ? set.DropClip : SilentFoleyClip();
            else if (drop != null)
                item.dropSFX = drop;
        }

        private static WeaponSoundSet SetFor(string configId)
        {
            if (string.IsNullOrWhiteSpace(configId))
                return null;

            foreach (WeaponSoundSet set in Sets)
            {
                if (string.Equals(set.ConfigId, configId, StringComparison.OrdinalIgnoreCase))
                    return set;
            }

            return null;
        }

        private static void ApplyToRegisteredItems()
        {
            foreach (WeaponSoundSet set in Sets)
            {
                try
                {
                    Item item = WeaponRuntimeRegistry.ItemFor(set.ConfigId);
                    GameObject template = WeaponRuntimeRegistry.PrefabFor(set.ConfigId);
                    if (set.HasAnyClip)
                    {
                        ApplyFoley(item, set);
                        if (template != null)
                        {
                            ApplyClips(template.GetComponent<ShotgunItem>(), set);
                            ApplyClips(template.GetComponent<Y4NGZWeaponBase>(), set);
                        }
                    }

                    // Logged whether or not anything applied. Once the pool has settled, a missing
                    // holster shows as Y4NGZ_SilentFoley on grab/pocket, while a missing drop clip
                    // leaves dropSFX at its existing value (NULL on a native Item): that is what
                    // this line exists to show.
                    LogFoley("[Y4NGZWeapons]", set.Label, item,
                        template != null ? template.GetComponent<AudioSource>() : null);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {set.Label} sound apply to the registered template failed: {e.Message}");
                }
            }

            // Object.Instantiate copies the AudioClip references, so instances created before the
            // decode finished still hold vanilla clips — sweep them too. Only when new audio or
            // external ownership has arrived since the last sweep: FindObjectsOfTypeAll walks the
            // entire loaded-object table. Later spawns get their clips through ApplyToInstance,
            // so a repeat sweep with unchanged ownership and clips is pure cost.
            if (_sweptRevision == _decodedRevision)
                return;

            try
            {
                foreach (Y4NGZWeaponItem weapon in Resources.FindObjectsOfTypeAll<Y4NGZWeaponItem>())
                {
                    if (weapon == null)
                        continue;

                    WeaponSoundSet set = SetFor(weapon.ConfigId);
                    if (set == null || !set.HasAnyClip)
                        continue;

                    ApplyClips(weapon.Shotgun, set);
                    ApplyFoley(weapon.Shotgun != null ? weapon.Shotgun.itemProperties : null, set);
                }

                foreach (Y4NGZWeaponBase weapon in Resources.FindObjectsOfTypeAll<Y4NGZWeaponBase>())
                {
                    if (weapon == null)
                        continue;

                    WeaponSoundSet set = SetFor(weapon.ConfigId);
                    if (set == null || !set.HasAnyClip)
                        continue;

                    ApplyClips(weapon, set);
                    ApplyFoley(weapon.itemProperties, set);
                }

                // Marked complete only after a successful pass, so a failed sweep retries on the
                // next call instead of silently leaving stale clips behind.
                _sweptRevision = _decodedRevision;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound sweep over spawned instances failed safely: {e.Message}");
            }
        }

        private static void ApplyClips(ShotgunItem shotgun, WeaponSoundSet set)
        {
            if (shotgun == null || set == null)
                return;

            if (set.FireClips != null && set.FireClips.Length > 0)
                shotgun.gunShootSFX = set.FireClips;
            if (set.NoAmmoClip != null)
                shotgun.noAmmoSFX = set.NoAmmoClip;
            if (set.ReloadStartClip != null)
                shotgun.gunReloadSFX = set.ReloadStartClip;
            if (set.ReloadFinishClip != null)
                shotgun.gunReloadFinishSFX = set.ReloadFinishClip;
        }

        private static void ApplyClips(Y4NGZWeaponBase weapon, WeaponSoundSet set)
        {
            if (weapon == null || set == null)
                return;

            if (set.FireClips != null && set.FireClips.Length > 0)
            {
                weapon.FireClips = set.FireClips;
                // These are the already-approved clone mix at unity gain, not the quieter native
                // FPSAnimationPack samples raised by the built-in authored-clip gain.
                weapon.ApplyAuthoredGainToFireClips = false;
            }
            if (set.FireMechanicalClips != null)
            {
                weapon.FireMechanicalClips = set.FireMechanicalClips;
                weapon.FireMechanicalClipDelaySeconds = set.FireMechanicalDelaySeconds;
                // Same exemption again: the Heavy Shotgun's pump is the racking clip its reload
                // already plays at unity gain, and it must not come out louder after a shot.
                weapon.ApplyAuthoredGainToFireMechanicalClips = false;
            }
            if (set.FireFollowThroughClip != null)
            {
                // Additive (#680 D14): the mechanical clips, delays and gain above stay whatever the
                // bundle or the loose set gave them. Loose, so unity gain like the rest of this route.
                weapon.FireFollowThroughClip = set.FireFollowThroughClip;
                weapon.FireFollowThroughDelaySeconds = set.FireFollowThroughDelaySeconds;
            }
            if (set.NoAmmoClip != null)
                weapon.DryFireClip = set.NoAmmoClip;
            if (set.ReloadStartClip != null)
                weapon.ReloadStartClip = set.ReloadStartClip;
            if (set.ReloadFinishClip != null)
                weapon.ReloadFinishClip = set.ReloadFinishClip;
            if (set.ReloadSpinClip != null)
                weapon.ReloadSpinClip = set.ReloadSpinClip;
            if (set.ReloadEjectClip != null)
                weapon.ReloadEjectClip = set.ReloadEjectClip;

            // Same exemption as the fire clips, for the same reason: these are the approved clone
            // mix at unity gain, not the quieter FPSAnimationPack samples Weapons / Authored Audio
            // Gain exists to correct. Claimed whenever this set owns ANY reload slot, because the
            // staged slots below are filled from whichever of the two routes the weapon uses and a
            // per-slot decision cannot tell them apart (#356).
            if (set.ReloadStartClip != null || set.ReloadFinishClip != null
                || set.ReloadStageLoopClip != null || set.ReloadSpinClip != null
                || set.ReloadEjectClip != null)
                weapon.ApplyAuthoredGainToReloadClips = false;

            // Staged reload: the same bracket clips, re-pointed at the staged slots so they are not
            // authored twice and cannot drift apart. A loop, spin or eject slot needs the staged
            // clock; otherwise keep the plain start/finish bracket. A null bracket is intentional for
            // the Heavy Shotgun, which has no opening cue.
            if (set.ReloadStageLoopClip != null || set.ReloadSpinClip != null || set.ReloadEjectClip != null)
            {
                weapon.ReloadStageStartClip = set.ReloadStartClip;
                weapon.ReloadStageLoopClip = set.ReloadStageLoopClip;
                weapon.ReloadStageEndClip = set.ReloadFinishClip;
            }
        }

        private static void TryBeginLoad()
        {
            if (_loadRunning || (_loadStarted && _nextSetToLoad >= Sets.Count))
                return;

            try
            {
                string directory = WeaponAssetLoader.AssetDirectory();
                bool loadPool = !_loadStarted;
                _loadStarted = true;
                _loadRunning = true;
                _loadSettled = false;
                if (loadPool && string.IsNullOrWhiteSpace(directory))
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] WeaponAssets directory is unavailable; built-in loose audio cannot load.");

                // One main-thread coroutine drains the append-only queue. Registrations while it
                // yields join this pass; later registrations start a pass without reloading the pool.
                // The persistent runner survives scene changes (#277).
                if (Y4NGZPersistentRunner.Run(LoadAllSounds(directory, loadPool)) == null && _loadRunning)
                    SettleFailedLoad("Could not start the weapon sound load.");
            }
            catch (Exception e)
            {
                SettleFailedLoad("Weapon sound load could not start: " + e.Message);
            }
        }

        private static void SettleFailedLoad(string reason)
        {
            _loadStarted = true;
            _loadRunning = false;
            _loadSettled = true;
            _nextSetToLoad = Sets.Count;
            Plugin.Log?.LogWarning($"[Y4NGZWeapons] {reason} Unloaded slots keep their current audio.");
        }

        private static IEnumerator LoadAllSounds(string directory, bool loadPool)
        {
            // The pool decodes once, before any set; later external sets do not reload it.
            if (loadPool)
            {
                for (int i = 0; i < FoleyFiles.Length; i++)
                {
                    int slot = i;
                    yield return LoadClip(directory, FoleyFiles[slot], "Drop pool",
                        clip => FoleyClips[slot] = clip);
                }
                for (int i = 0; i < HolsterFiles.Length; i++)
                {
                    int slot = i;
                    yield return LoadClip(directory, HolsterFiles[slot], "Holster pool",
                        clip => HolsterClips[slot] = clip);
                }
                yield return LoadClip(directory, CaseOpenFile, "Wall case", clip => _caseOpenClip = clip);
                for (int i = 0; i < EffectClipManifest.Length; i++)
                {
                    string cue = EffectClipManifest[i].Cue;
                    string file = EffectClipManifest[i].FileName;
                    string fullPath = Path.Combine(directory, file);
                    if (!File.Exists(fullPath))
                        continue;
                    yield return LoadClip(directory, file, "Effect " + cue, clip =>
                    {
                        if (clip != null)
                            EffectClips[cue] = clip;
                    });
                }
            }

            while (_nextSetToLoad < Sets.Count)
            {
                WeaponSoundSet set = Sets[_nextSetToLoad];
                string assetDirectory = set.AssetDirectory ?? directory;
                var fireClips = new List<AudioClip>();
                foreach (string fireFile in set.FireFiles)
                {
                    yield return LoadClip(directory, fireFile, set.Label, clip =>
                    {
                        if (clip != null)
                            fireClips.Add(clip);
                    });
                }

                if (fireClips.Count > 0)
                    set.FireClips = fireClips.ToArray();

                var mechanicalClips = new AudioClip[set.FireMechanicalFiles.Length];
                int mechanicalDecoded = 0;
                for (int i = 0; i < mechanicalClips.Length; i++)
                {
                    int slot = i;
                    yield return LoadClip(directory, set.FireMechanicalFiles[slot], set.Label, clip =>
                    {
                        mechanicalClips[slot] = clip;
                        if (clip != null)
                            mechanicalDecoded++;
                    });
                }

                if (mechanicalDecoded > 0)
                    set.FireMechanicalClips = mechanicalClips;

                yield return LoadClip(directory, set.FireFollowThroughFile, set.Label,
                    clip => set.FireFollowThroughClip = clip);
                yield return LoadClip(directory, set.NoAmmoFile, set.Label, clip => set.NoAmmoClip = clip);
                yield return LoadClip(directory, set.ReloadStartFile, set.Label, clip => set.ReloadStartClip = clip);
                yield return LoadClip(directory, set.ReloadFinishFile, set.Label, clip => set.ReloadFinishClip = clip);
                yield return LoadClip(directory, set.ReloadStageLoopFile, set.Label, clip => set.ReloadStageLoopClip = clip);
                yield return LoadClip(directory, set.ReloadSpinFile, set.Label, clip => set.ReloadSpinClip = clip);
                yield return LoadClip(directory, set.ReloadEjectFile, set.Label, clip => set.ReloadEjectClip = clip);

                if (set.GrabFoley.HasValue)
                    yield return LoadClip(assetDirectory, set.GrabFoley.Value.FileName, set.Label, clip => set.GrabClip = clip);
                if (set.PocketFoley.HasValue)
                    yield return LoadClip(assetDirectory, set.PocketFoley.Value.FileName, set.Label, clip => set.PocketClip = clip);
                if (set.DropFoley.HasValue)
                    yield return LoadClip(assetDirectory, set.DropFoley.Value.FileName, set.Label, clip => set.DropClip = clip);

                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] {set.Label} audio: fire={set.FireClips?.Length ?? 0}, " +
                    $"fireMechanical={mechanicalDecoded}, " +
                    $"fireFollowThrough={(set.FireFollowThroughClip != null ? 1 : 0)}, " +
                    $"dryFire={(set.NoAmmoClip != null ? 1 : 0)}, reloadStart={(set.ReloadStartClip != null ? 1 : 0)}, " +
                    $"reloadFinish={(set.ReloadFinishClip != null ? 1 : 0)}, " +
                    $"reloadPerRound={(set.ReloadStageLoopClip != null ? 1 : 0)}, " +
                    $"reloadSpin={(set.ReloadSpinClip != null ? 1 : 0)}, " +
                    $"reloadEject={(set.ReloadEjectClip != null ? 1 : 0)}, " +
                    $"slots={DescribeAuthoredSlots(set.ConfigId)}. " +
                    "Unloaded fire/reload slots keep their existing clips; external Foley overrides stay silent until decoded.");
                _nextSetToLoad++;
            }

            _loadRunning = false;
            _loadSettled = true;
            ApplyToRegisteredItems();
            // The boxes read the pool but own their own apply pass; without this a pool that
            // landed after their last registration hook would leave them without drop and pocket
            // until the next lobby.
            AmmoPickupRegistry.ApplySoundsToRegisteredItems();
        }

        private static IEnumerator LoadClip(string directory, string fileName, string label, Action<AudioClip> assign)
        {
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
                yield break;

            string path;
            try
            {
                path = Path.GetFullPath(Path.Combine(directory, fileName));
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' path is invalid; that slot is not applied: {e.Message}");
                yield break;
            }
            if (ClipCache.TryGetValue(path, out AudioClip cached) && cached != null)
            {
                assign(cached);
                // A late set can acquire an existing clip after its registration sweep. Its live
                // instances still need another sweep even though no new file was decoded.
                _decodedRevision++;
                yield break;
            }

            if (!File.Exists(path))
            {
                WarnMissingOnce(label, fileName, path);
                yield break;
            }

            UnityWebRequest request = null;
            UnityWebRequestAsyncOperation operation = null;
            try
            {
                request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioType.OGGVORBIS);
                operation = request.SendWebRequest();
            }
            catch (Exception e)
            {
                request?.Dispose();
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' request failed to start; that slot is not applied: {e.Message}");
                yield break;
            }

            yield return operation;

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' failed to load; that slot is not applied: {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' decoded as null; that slot is not applied.");
                    yield break;
                }

                clip.name = "Y4NGZ_" + Path.GetFileNameWithoutExtension(fileName);
                clip.hideFlags = HideFlags.HideAndDontSave;
                ClipCache[path] = clip;
                _decodedRevision++;
                assign(clip);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' processing failed; that slot is not applied: {e.Message}");
            }
            finally
            {
                request?.Dispose();
            }
        }

        private static void WarnMissingOnce(string label, string fileName, string path)
        {
            if (!MissingWarned.Add(path))
                return;

            Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' is missing ({path}); that slot is not applied.");
        }
    }
}
