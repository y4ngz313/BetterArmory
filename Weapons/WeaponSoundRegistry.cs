using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Y4NGZUpgrades.Weapons
{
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
    /// <c>gunReloadSFX</c> (reload start), <c>gunReloadFinishSFX</c> (reload close/rack), plus
    /// <c>Item.dropSFX</c>. Migrated sets map onto the corresponding <see cref="Y4NGZWeaponBase"/>
    /// fields, so a migration preserves the same clips without keeping the vanilla weapon
    /// implementation.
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
            public string[] FireFiles = Array.Empty<string>();
            public string NoAmmoFile;
            public string ReloadStartFile;
            public string ReloadFinishFile;
            /// <summary>The per-round beat of a staged reload, for a weapon whose native config
            /// declares <see cref="WeaponConfig.HasStagedReload"/>. Native only: the clone
            /// generation rides vanilla's reload, which exposes exactly two audio moments and has
            /// nowhere to hang a third.</summary>
            public string ReloadStageLoopFile;
            public string DropFile;

            public AudioClip[] FireClips;
            public AudioClip NoAmmoClip;
            public AudioClip ReloadStartClip;
            public AudioClip ReloadFinishClip;
            public AudioClip ReloadStageLoopClip;
            public AudioClip DropClip;

            public bool HasAnyClip =>
                (FireClips != null && FireClips.Length > 0)
                || NoAmmoClip != null
                || ReloadStartClip != null
                || ReloadFinishClip != null
                || ReloadStageLoopClip != null
                || DropClip != null;
        }

        private static readonly WeaponSoundSet[] Sets =
        {
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.HeavyShotgunId,
                Label = "Heavy Shotgun",
                FireFiles = new[] { "shotgun_fire_ufx_1.ogg", "shotgun_fire_ufx_2.ogg" },
                NoAmmoFile = "shotgun_no_ammo.ogg",
                ReloadStartFile = "shotgun_reloading_slug_in_ufx_2.ogg",
                ReloadFinishFile = "shotgun_racking_ufx_3.ogg",
                DropFile = "firearm_drop_ufx_1.ogg",
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.RevolverId,
                Label = "Revolver",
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
                DropFile = "firearm_drop_ufx_5.ogg",
            },
            // DROP AUDIO ONLY (#284). These three ship their whole fire/reload mix in their own
            // FPSAnimationPack bundles, which the loose-.ogg path must not touch — every other slot
            // is deliberately left null so ApplyClips skips it and the bundled audio survives. The
            // gap this closes is Item.dropSFX, which no bundle carries: it is a vanilla Item field,
            // and without an authored clip these weapons hit the floor either silently or with the
            // borrowed vanilla shotgun thud. Long guns take the heavier _1 body, the pistol the
            // lighter _5, matching the Heavy Shotgun / Revolver pairing above.
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.MX16A4Id,
                Label = "MX16A4",
                DropFile = "firearm_drop_ufx_1.ogg",
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.Kar98KId,
                Label = "Kar98K",
                DropFile = "firearm_drop_ufx_1.ogg",
            },
            new WeaponSoundSet
            {
                ConfigId = WeaponCatalog.X18Id,
                Label = "X18",
                DropFile = "firearm_drop_ufx_5.ogg",
            },
        };

        private static readonly Dictionary<string, AudioClip> ClipCache =
            new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> MissingWarned =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool _loadStarted;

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
                if (set.DropClip != null && shotgun.itemProperties != null)
                    shotgun.itemProperties.dropSFX = set.DropClip;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound instance apply failed safely: {e.Message}");
            }
        }

        /// <summary>Native counterpart used by migrated weapons. Existing native bundle audio is
        /// untouched because only non-null loose slots are assigned.</summary>
        internal static void ApplyToInstance(Y4NGZWeaponBase weapon)
        {
            try
            {
                if (weapon == null)
                    return;

                WeaponSoundSet set = SetFor(weapon.ConfigId);
                if (set == null || !set.HasAnyClip)
                    return;

                ApplyClips(weapon, set);
                if (set.DropClip != null && weapon.itemProperties != null)
                    weapon.itemProperties.dropSFX = set.DropClip;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Native weapon sound instance apply failed safely: {e.Message}");
            }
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
                if (!set.HasAnyClip)
                    continue;

                try
                {
                    Item item = WeaponRuntimeRegistry.ItemFor(set.ConfigId);
                    if (item != null && set.DropClip != null)
                        item.dropSFX = set.DropClip;

                    GameObject template = WeaponRuntimeRegistry.PrefabFor(set.ConfigId);
                    if (template != null)
                    {
                        ApplyClips(template.GetComponent<ShotgunItem>(), set);
                        ApplyClips(template.GetComponent<Y4NGZWeaponBase>(), set);
                    }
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
                    if (set.DropClip != null && weapon.itemProperties != null)
                        weapon.itemProperties.dropSFX = set.DropClip;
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
            if (set.NoAmmoClip != null)
                weapon.DryFireClip = set.NoAmmoClip;
            if (set.ReloadStartClip != null)
                weapon.ReloadStartClip = set.ReloadStartClip;
            if (set.ReloadFinishClip != null)
                weapon.ReloadFinishClip = set.ReloadFinishClip;

            // Staged reload: the SAME two bracket clips, re-pointed at the staged slots so they
            // are not authored twice and cannot drift apart, plus the per-round beat. Routed only
            // when the loop clip exists, so a weapon with no per-round sound keeps the plain
            // start/finish bracket and Y4NGZWeaponBase.HasStagedReloadAudio stays false for it.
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
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] WeaponAssets directory is unavailable; weapons keep vanilla shotgun audio.");
                    return;
                }

                _loadStarted = true;
                // Hosted on the persistent runner rather than the plugin, whose GameObject BepInEx
                // destroys on the first scene load unless HideManagerGameObject is true (#277).
                if (Y4NGZPersistentRunner.Run(LoadAllSounds(directory)) == null)
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] Could not start the weapon sound load; keeping vanilla shotgun audio.");
            }
            catch (Exception e)
            {
                _loadStarted = true;
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound load could not start; keeping vanilla shotgun audio: {e.Message}");
            }
        }

        private static IEnumerator LoadAllSounds(string directory)
        {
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

                yield return LoadClip(directory, set.NoAmmoFile, set.Label, clip => set.NoAmmoClip = clip);
                yield return LoadClip(directory, set.ReloadStartFile, set.Label, clip => set.ReloadStartClip = clip);
                yield return LoadClip(directory, set.ReloadFinishFile, set.Label, clip => set.ReloadFinishClip = clip);
                yield return LoadClip(directory, set.ReloadStageLoopFile, set.Label, clip => set.ReloadStageLoopClip = clip);
                yield return LoadClip(directory, set.DropFile, set.Label, clip => set.DropClip = clip);

                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] {set.Label} audio: fire={set.FireClips?.Length ?? 0}, " +
                    $"dryFire={(set.NoAmmoClip != null ? 1 : 0)}, reloadStart={(set.ReloadStartClip != null ? 1 : 0)}, " +
                    $"reloadFinish={(set.ReloadFinishClip != null ? 1 : 0)}, " +
                    $"reloadPerRound={(set.ReloadStageLoopClip != null ? 1 : 0)}, " +
                    $"drop={(set.DropClip != null ? 1 : 0)}. " +
                    "Empty slots keep the vanilla shotgun clip.");
            }

            ApplyToRegisteredItems();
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
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' request failed to start; keeping the vanilla clip: {e.Message}");
                yield break;
            }

            yield return operation;

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' failed to load; keeping the vanilla clip: {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' decoded as null; keeping the vanilla clip.");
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
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' processing failed; keeping the vanilla clip: {e.Message}");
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

            Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} sound '{fileName}' is missing ({path}); that slot keeps the vanilla shotgun clip.");
        }
    }
}
