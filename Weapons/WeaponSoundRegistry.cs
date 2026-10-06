using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Which clip of the shared grab/pocket/drop pool an item plays (#473). Decision 5 of #469
    /// (Lawson, 2026-09-28): fixed per weapon family, never randomised per event.
    /// </summary>
    internal enum FoleyFamily
    {
        /// <summary><c>firearm_drop_ufx_1.ogg</c>, the heavier body: Heavy Shotgun, MX16A4, Kar98K,
        /// Flame Thrower.</summary>
        LongGun,
        /// <summary><c>firearm_drop_ufx_5.ogg</c>, the lighter body: Revolver, X18, and the drop and
        /// pocket of all four ammo boxes.</summary>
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
    /// <c>Item</c>'s <c>grabSFX</c> / <c>dropSFX</c> / <c>pocketSFX</c>, which every weapon and ammo
    /// box takes from the two-clip <see cref="FoleyFamily"/> pool. Migrated sets map onto the
    /// corresponding <see cref="Y4NGZWeaponBase"/> fields, so a migration preserves the same clips
    /// without keeping the vanilla weapon implementation.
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
            public FoleyFamily Foley;
            public string[] FireFiles = Array.Empty<string>();
            /// <summary>Moving-action sounds layered over each shot, index-aligned with
            /// <see cref="FireMechanicalDelaySeconds"/> (seconds from the shot). The loose-.ogg
            /// counterpart of <see cref="WeaponModelAssetSet.FireMechanicalClipNames"/>.</summary>
            public string[] FireMechanicalFiles = Array.Empty<string>();
            public float[] FireMechanicalDelaySeconds;
            public string NoAmmoFile;
            public string ReloadStartFile;
            public string ReloadFinishFile;
            /// <summary>The per-round beat of a staged reload, for a weapon whose native config
            /// declares <see cref="WeaponConfig.HasStagedReload"/>. Native only: the clone
            /// generation rides vanilla's reload, which exposes exactly two audio moments and has
            /// nowhere to hang a third.</summary>
            public string ReloadStageLoopFile;

            public AudioClip[] FireClips;
            /// <summary>Index-aligned with <see cref="FireMechanicalFiles"/>: a clip that fails to
            /// decode stays a null slot instead of shifting the next sound onto the wrong beat.</summary>
            public AudioClip[] FireMechanicalClips;
            public AudioClip NoAmmoClip;
            public AudioClip ReloadStartClip;
            public AudioClip ReloadFinishClip;
            public AudioClip ReloadStageLoopClip;

            public bool HasAnyClip =>
                (FireClips != null && FireClips.Length > 0)
                || FireMechanicalClips != null
                || NoAmmoClip != null
                || ReloadStartClip != null
                || ReloadFinishClip != null
                || ReloadStageLoopClip != null
                || FoleyClip(Foley) != null;
        }

        /// <summary>The shared grab/pocket/drop pool, indexed by <see cref="FoleyFamily"/>. Decoded
        /// through <see cref="ClipCache"/> like every other loose clip.</summary>
        private static readonly string[] FoleyFiles =
        {
            "firearm_drop_ufx_1.ogg", // FoleyFamily.LongGun
            "firearm_drop_ufx_5.ogg", // FoleyFamily.Pistol
        };

        private static readonly AudioClip[] FoleyClips = new AudioClip[FoleyFiles.Length];

        private static readonly WeaponSoundSet[] Sets =
        {
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.HeavyShotgunId,
                Label = "Heavy Shotgun",
                Foley = FoleyFamily.LongGun,
                FireFiles = new[] { "shotgun_fire_ufx_1.ogg", "shotgun_fire_ufx_2.ogg" },
                // The post-shot pump (#473). The authored Fire take racks after every shot, and
                // until now nothing played for it: the 1.2 s pump pose ran in silence. Measured from
                // the accepted bake (Y4NGZ_IKT_HeavyShotgun_Fire_Prop.anim, curve `pump`, 30 fps):
                // the pump leaves rest at frame 18, hits its rear stop at frame 20 (0.666667 s) and
                // is home again at frame 29. The racking clip's rear-stroke clack peaks 0.20 s into
                // the file (10 ms envelope, -21 dBFS at 0.20-0.21 s), so the cue starts 0.466667 s
                // after the shot. The same clip and the same 0.20 s lead the reload's rack uses.
                FireMechanicalFiles = new[] { "shotgun_racking_ufx_3.ogg" },
                FireMechanicalDelaySeconds = new[] { 0.466667f },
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
            },
            // FOLEY ONLY (#284, #473). These three ship their whole fire/reload mix in their own
            // FPSAnimationPack bundles, which the loose-.ogg path must not touch — every other slot
            // is deliberately left null so ApplyClips skips it and the bundled audio survives. The
            // gap this closes is the Item's grab/pocket/drop, which no bundle carries: they are
            // vanilla Item fields, and without the pool these weapons borrowed the vanilla
            // shotgun's.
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
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.X18Id,
                Label = "X18",
                Foley = FoleyFamily.Pistol,
            },
            // The one clone left (#473). Foley only: its shot and stream audio ride
            // FlamethrowerStreamDriver, and no shipped clip — loose, bundled or vanilla-borrowed —
            // is a fuel-tank swap, so its reload stays without a cue rather than taking a shell,
            // magazine or pump sound that would describe the wrong action.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.FlameThrowerId,
                Label = "Flame Thrower",
                Foley = FoleyFamily.LongGun,
            },
        };

        private static readonly Dictionary<string, AudioClip> ClipCache =
            new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> MissingWarned =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool _loadStarted;

        /// <summary>The load pass has finished or given up, so every pool slot holds its final
        /// value. Gates <see cref="LogFoley"/>: a line written before this would report a clip that
        /// is merely still decoding as missing.</summary>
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

        /// <summary>Bumped whenever a NEW clip finishes decoding; compared against
        /// <see cref="_sweptRevision"/> so the <c>Resources.FindObjectsOfTypeAll</c> sweep over
        /// spawned instances only runs when it can actually change something. Without the gate the
        /// sweep ran on EVERY <see cref="TryApplyAll"/> — the ExtremeStep profiler (2026-08-06)
        /// measured it as the 42-117 ms body of each dev-spawn key press, because
        /// <c>WeaponRegistry.TryRegisterAll</c> re-enters here on every spawn.</summary>
        private static int _decodedRevision;
        private static int _sweptRevision = -1;

        /// <summary>
        /// Idempotent. Applies whatever is already decoded to the registered template/item/instances
        /// and kicks the (one-shot) async decode off on the first call. Safe before registration —
        /// the apply pass simply finds nothing yet.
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
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound apply failed safely; keeping vanilla shotgun audio: {e.Message}");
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
            declared++;
            decoded += FoleyClip(set.Foley) != null ? 1 : 0;
            slots.Add($"foley {FoleyFiles[(int)set.Foley]} (grab/pocket/drop)");

            if (declared <= 0)
                return null;

            return $"loose={declared} ({string.Join(", ", slots.ToArray())}; decoded {decoded}/{declared})";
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

        /// <summary>The pool clip for a family, or null until it has decoded.</summary>
        internal static AudioClip FoleyClip(FoleyFamily family) => FoleyClips[(int)family];

        /// <summary>Starts the one-shot decode without applying anything. For
        /// <see cref="AmmoPickupRegistry"/>, which registers pre-host and needs the pool for its
        /// drop and pocket long before the first <c>StartOfRound.Awake</c> reaches
        /// <see cref="TryApplyAll"/>; starting there means the pool is decoded before any item can
        /// be grabbed or pocketed.</summary>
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

        private static void ApplyFoley(Item item, WeaponSoundSet set)
        {
            AudioClip clip = FoleyClip(set.Foley);
            if (item == null || clip == null)
                return;

            item.grabSFX = clip;
            item.dropSFX = clip;
            item.pocketSFX = clip;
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

                    // Logged whether or not anything applied: a Foley-only set whose pool clip
                    // failed has nothing to apply, and that is exactly the NULL this line exists
                    // to show.
                    LogFoley("[Y4NGZWeapons]", set.Label, item,
                        template != null ? template.GetComponent<AudioSource>() : null);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {set.Label} sound apply to the registered template failed: {e.Message}");
                }
            }

            // Object.Instantiate copies the AudioClip references, so instances created before the
            // decode finished still hold vanilla clips — sweep them too. Only when a new clip has
            // decoded since the last sweep: FindObjectsOfTypeAll walks the entire loaded-object
            // table, and instances spawned after the sweep get their clips on equip through
            // ApplyToInstance, so a repeat sweep with unchanged clips is pure cost.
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
                // FPSAnimationPack samples corrected by Weapons / Authored Audio Gain.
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
            if (set.NoAmmoClip != null)
                weapon.DryFireClip = set.NoAmmoClip;
            if (set.ReloadStartClip != null)
                weapon.ReloadStartClip = set.ReloadStartClip;
            if (set.ReloadFinishClip != null)
                weapon.ReloadFinishClip = set.ReloadFinishClip;

            // Same exemption as the fire clips, for the same reason: these are the approved clone
            // mix at unity gain, not the quieter FPSAnimationPack samples Weapons / Authored Audio
            // Gain exists to correct. Claimed whenever this set owns ANY reload slot, because the
            // staged slots below are filled from whichever of the two routes the weapon uses and a
            // per-slot decision cannot tell them apart (#356).
            if (set.ReloadStartClip != null || set.ReloadFinishClip != null
                || set.ReloadStageLoopClip != null)
                weapon.ApplyAuthoredGainToReloadClips = false;

            // Staged reload: the same bracket clips, re-pointed at the staged slots so they are not
            // authored twice and cannot drift apart, plus the per-round beat. Routed only when the
            // loop clip exists, so a weapon with no per-round sound keeps the plain start/finish
            // bracket and Y4NGZWeaponBase.HasStagedReloadAudio stays false for it. A null bracket
            // clip is a legitimate choice, not an oversight — the Heavy Shotgun's tube reload has no
            // opening cue and leaves the start slot empty.
            if (set.ReloadStageLoopClip != null)
            {
                weapon.ReloadStageStartClip = set.ReloadStartClip;
                weapon.ReloadStageLoopClip = set.ReloadStageLoopClip;
                weapon.ReloadStageEndClip = set.ReloadFinishClip;
            }
        }

        private static void TryBeginLoad()
        {
            try
            {
                if (_loadStarted)
                    return;

                string directory = WeaponAssetLoader.AssetDirectory();
                if (string.IsNullOrWhiteSpace(directory))
                {
                    _loadStarted = true;
                    _loadSettled = true;
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] WeaponAssets directory is unavailable; weapons keep vanilla shotgun audio.");
                    return;
                }

                _loadStarted = true;
                // Hosted on the persistent runner rather than the plugin, whose GameObject BepInEx
                // destroys on the first scene load unless HideManagerGameObject is true (#277).
                if (Y4NGZPersistentRunner.Run(LoadAllSounds(directory)) == null)
                {
                    _loadSettled = true;
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] Could not start the weapon sound load; keeping vanilla shotgun audio.");
                }
            }
            catch (Exception e)
            {
                _loadStarted = true;
                _loadSettled = true;
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound load could not start; keeping vanilla shotgun audio: {e.Message}");
            }
        }

        private static IEnumerator LoadAllSounds(string directory)
        {
            // The pool first: it is the only part every weapon and every ammo box shares.
            for (int i = 0; i < FoleyFiles.Length; i++)
            {
                int slot = i;
                yield return LoadClip(directory, FoleyFiles[slot], "Grab/pocket/drop pool",
                    clip => FoleyClips[slot] = clip);
            }

            foreach (WeaponSoundSet set in Sets)
            {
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

                yield return LoadClip(directory, set.NoAmmoFile, set.Label, clip => set.NoAmmoClip = clip);
                yield return LoadClip(directory, set.ReloadStartFile, set.Label, clip => set.ReloadStartClip = clip);
                yield return LoadClip(directory, set.ReloadFinishFile, set.Label, clip => set.ReloadFinishClip = clip);
                yield return LoadClip(directory, set.ReloadStageLoopFile, set.Label, clip => set.ReloadStageLoopClip = clip);

                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] {set.Label} audio: fire={set.FireClips?.Length ?? 0}, " +
                    $"fireMechanical={mechanicalDecoded}, " +
                    $"dryFire={(set.NoAmmoClip != null ? 1 : 0)}, reloadStart={(set.ReloadStartClip != null ? 1 : 0)}, " +
                    $"reloadFinish={(set.ReloadFinishClip != null ? 1 : 0)}, " +
                    $"reloadPerRound={(set.ReloadStageLoopClip != null ? 1 : 0)}, " +
                    $"foley={(FoleyClip(set.Foley) != null ? 1 : 0)}. " +
                    "Empty slots keep the vanilla shotgun clip.");
            }

            _loadSettled = true;
            ApplyToRegisteredItems();
            // The boxes read the pool but own their own apply pass; without this a pool that
            // landed after their last registration hook would leave them without drop and pocket
            // until the next lobby.
            AmmoPickupRegistry.ApplySoundsToRegisteredItems();
        }

        private static IEnumerator LoadClip(string directory, string fileName, string label, Action<AudioClip> assign)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                yield break;

            if (ClipCache.TryGetValue(fileName, out AudioClip cached) && cached != null)
            {
                assign(cached);
                yield break;
            }

            string path = Path.Combine(directory, fileName);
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
                ClipCache[fileName] = clip;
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
            if (!MissingWarned.Add(fileName))
                return;

            Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' is missing ({path}); that slot is not applied.");
        }
    }
}
