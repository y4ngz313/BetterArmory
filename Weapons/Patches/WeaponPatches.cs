using System;
using GameNetcodeStuff;
using HarmonyLib;
using Y4NGZUpgrades.Interactive.Feedback;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Harmony hooks for the weapon framework. Auto-applied via the plugin's assembly-wide PatchAll.
    /// Deliberately minimal: fire/reload/networking stay entirely on the cloned vanilla ShotgunItem;
    /// these only layer owner-local feedback and best-effort registration.
    /// </summary>
    [HarmonyPatch]
    internal static class WeaponPatches
    {
        /// <summary>
        /// <b>The magazine survives changing hands.</b> Every client initialises a spawned weapon to
        /// a full magazine (<c>Y4NGZWeaponBase.Start</c> / <c>Y4NGZWeaponItem.Awake</c>) and only
        /// learns the real count by watching the weapon being fired or reloaded. A player who was
        /// not watching — a late joiner, or simply someone across the map — therefore held a stale
        /// "full" value, and the moment they picked the weapon up that value became the truth
        /// everyone adopted. That is the reported "a dropped gun always comes back with 4 or 6
        /// rounds": the spawn magazine size of whichever weapon it was.
        ///
        /// The server is the one machine that has watched the weapon continuously since it spawned,
        /// so on every grab it re-states the count and the new owner adopts it. Patched on
        /// <c>GrabbableObject.GrabItem</c> because neither <c>ShotgunItem</c> nor
        /// <c>Y4NGZWeaponBase</c> overrides it, so this single hook covers both weapon generations,
        /// and because LC runs it on the server for owner-grabs (<c>GrabItemOnClient</c>) and remote
        /// grabs (<c>GrabClientRpc</c>) alike.
        /// </summary>
        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.GrabItem))]
        [HarmonyPostfix]
        private static void GrabItem_Postfix(GrabbableObject __instance)
        {
            try
            {
                if (__instance == null || !__instance.IsServer || !__instance.IsSpawned)
                    return;

                if (__instance is Y4NGZWeaponBase native)
                {
                    Y4NGZWeaponNet.RegisterHandlers();
                    native.PublishAuthoritativeStateFromServer();
                    return;
                }

                Y4NGZWeaponItem legacy = __instance.GetComponent<Y4NGZWeaponItem>();
                ShotgunItem shotgun = legacy != null ? legacy.Shotgun : null;
                if (shotgun == null || legacy.Config == null
                    || legacy.Config.FireMode == WeaponFireMode.ContinuousStream)
                {
                    return; // the flamethrower runs its own server-authoritative fuel sync
                }

                Y4NGZWeaponNet.RegisterHandlers();
                Y4NGZWeaponNet.PublishState(
                    __instance.NetworkObjectId,
                    shotgun.shellsLoaded,
                    shotgun.safetyOn,
                    shotgun.isReloading,
                    authoritative: true);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Grab-time magazine sync failed safely: {e.Message}");
            }
        }

        /// <summary>
        /// Refresh the cloned generation's reload control tip against the live keybind before the
        /// tips are pushed to the HUD, so rebinding the reload key does not need a restart. Vanilla
        /// shotguns are untouched — the clone owns its own tooltip array (Instantiate deep-copies it).
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.SetControlTipsForItem))]
        [HarmonyPrefix]
        private static void SetControlTipsForItem_Prefix(ShotgunItem __instance)
        {
            try
            {
                if (__instance != null && __instance.GetComponent<Y4NGZWeaponItem>() != null)
                    WeaponReloadInput.ApplyReloadTooltips(__instance.itemProperties?.toolTips);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Reload control-tip refresh failed safely: {e.Message}");
            }
        }

        /// <summary>
        /// After any shotgun fires, apply our recoil punch iff the instance is one of our weapons
        /// (has the <see cref="Y4NGZWeaponItem"/> companion). Runs on every client; the recoil helper
        /// filters to the local owner, so remote copies no-op. Vanilla shotguns are untouched.
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ShootGun))]
        [HarmonyPostfix]
        private static void ShootGun_Postfix(ShotgunItem __instance)
        {
            try
            {
                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                WeaponConfig config = weapon != null ? weapon.Config : null;
                bool hasDedicatedFireSignal = config != null
                                              && (config.FireMode == WeaponFireMode.LobbedProjectile
                                                  || config.FireMode == WeaponFireMode.ContinuousStream);

                PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
                if (!hasDedicatedFireSignal
                    && __instance.playerHeldBy != null
                    && __instance.playerHeldBy == localPlayer)
                {
                    CrosshairSignals.RecordCommittedLocalShot();
                }

                if (weapon != null)
                    weapon.OnFired(__instance.playerHeldBy);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] Recoil postfix threw: {e}");
            }
        }

        /// <summary>
        /// Dev convenience mirroring the dev-spawn grant: equipping one of our weapons with an empty
        /// reserve tops it up (config-gated, 0 = off) so weapons spawned by other tools (DebugTools
        /// Items tab) are reload-testable before ammo distribution exists.
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.EquipItem))]
        [HarmonyPostfix]
        private static void EquipItem_Postfix(ShotgunItem __instance)
        {
            // Runs on every client. Instances that spawned before the authored .ogg clips finished
            // decoding still carry the vanilla references, so top them up on equip.
            try
            {
                WeaponSoundRegistry.ApplyToInstance(__instance);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Weapon sound equip apply failed safely: {e.Message}");
            }

            try
            {
                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                if (weapon == null || weapon.Config == null || !__instance.IsOwner)
                    return;

                int grant = Plugin.WeaponsDevGrantShells != null ? Plugin.WeaponsDevGrantShells.Value : 0;
                if (weapon.Config.AmmoType == WeaponAmmoType.Fuel && grant > 0)
                    grant = Math.Max(grant, 200);
                // Once per ammo family per save. Granting on every equip made drop-and-pick-up an
                // ammunition faucet — see AmmoReserve.TryDevGrantOnce.
                if (AmmoReserve.TryDevGrantOnce(weapon.Config.AmmoType, grant))
                {
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] Dev-granted {grant} rounds ({weapon.Config.AmmoType}) on equip (reserve was empty; once per ammo family per save).");
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] EquipItem dev-grant postfix threw: {e}");
            }
        }

        /// <summary>
        /// Earliest pre-host registration attempt: GameNetworkManager.Start is LC's canonical
        /// network-prefab registration point (before StartHost). Succeeds only if the vanilla shotgun
        /// prefab is already loaded here; otherwise the StartOfRound.Awake fallback catches it.
        /// </summary>
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Start))]
        [HarmonyPostfix]
        private static void GameNetworkManagerStart_Postfix()
        {
            try
            {
                WeaponRegistry.TryRegisterAll();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] Weapon registration on GameNetworkManager.Start threw: {e}");
            }

            // Native weapons depend on no vanilla asset, so unlike WeaponRegistry they can always
            // register here — which is the pre-host point DawnLib wants network prefabs registered at.
            try
            {
                NativeWeaponRegistry.TryRegisterAll();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZNative] Registration on GameNetworkManager.Start threw safely: {e}");
            }

            try
            {
                AmmoPickupRegistry.TryRegisterAll();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZAmmo] Registration on GameNetworkManager.Start threw safely: {e}");
            }

            // Proof the pre-host pass ran at all. Once per menu load, three integer reads (#277).
            Plugin.Log?.LogInfo(
                "[Y4NGZWeapons] pre-host registration pass: " +
                $"native={NativeWeaponRegistry.RegisteredCount} " +
                $"ammo={AmmoPickupRegistry.RegisteredCount} clones={WeaponRegistry.RegisteredCount}");
        }

        /// <summary>
        /// Registration fallback: by StartOfRound.Awake the vanilla shotgun prefab is loaded, so a
        /// pre-host attempt that came up empty can succeed here. Idempotent.
        /// </summary>
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.Awake))]
        [HarmonyPostfix]
        private static void StartOfRoundAwake_Postfix(StartOfRound __instance)
        {
            try
            {
                WeaponRegistry.TryRegisterAll();
                NativeWeaponRegistry.TryRegisterAll(); // idempotent; catches a missed pre-host attempt
                // The vanilla shotgun prefab is loaded by now, so its SFX can fill the slots that
                // still have no authored clip.
                NativeWeaponRegistry.TryApplyWeaponAudio();
                WeaponRegistry.DisableConflictingItems(); // other mods' items are registered by now
                AmmoReserve.Reload(); // re-key the persistent reserve to the active save file
                // Move controller/clip/prop bundle IO and deserialization into the round's load
                // phase so the first actual EquipItem cannot stall a rendered gameplay frame.
                WeaponFirstPersonAnimation.PreloadPacks();
                // #385: the VFX bundle open and first clones must also happen here. OnRoundStarted hangs
                // off openingDoorsSequence (ship landed), so a shot fired in orbit still paid the cost.
                WeaponVfxPrewarm.Run();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] Weapon registration on StartOfRound.Awake threw: {e}");
            }

            try
            {
                // No scrap-pool injection here any more (#269). Ammo distribution is DawnLib's
                // weight table now, declared at DefineItem time and recomputed every round; the
                // hand-rolled InjectScrapPools pass would have been silently overwritten by it.
                AmmoPickupRegistry.TryRegisterAll();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZAmmo] Registration on StartOfRound.Awake threw safely: {e}");
            }
        }

        /// <summary>
        /// Native weapons speak over <see cref="Y4NGZWeaponNet"/> named messages, which have to be
        /// registered against the live NetworkManager on every machine. Hooked at the same points
        /// the grenade launcher registers its detonation handler — connect covers a client joining,
        /// StartGame covers the host.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void ConnectClientToPlayerObject_Postfix()
        {
            Y4NGZWeaponNet.RegisterHandlers();
            // Moved off Y4NGZUpgrades' EnemyStatusEffectPatch with the flamethrower (#266); same
            // hook, same moment.
            FlamethrowerStreamDriver.RegisterNetworkHandlers();
        }

        // Per-round reset, dispatched by RoundLifecycle.RoundStarted. It used to postfix
        // StartOfRound.StartGame, which never runs on a client (#214).
        internal static void OnRoundStarted()
        {
            Y4NGZWeaponNet.RegisterHandlers();
            FlamethrowerStreamDriver.ResetEnemyTouches();
            WeaponMuzzleFlash.StopAll();
            WeaponImpactEffects.StopAll();
            WeaponBulletHoleDecals.StopAll();
            WeaponImpactAudio.StopAll();
            WeaponImpactAudio.Prewarm();

            // Same moment, same reason as the audio prewarm and the animation pack preload: the
            // VFX bundle open and the first clone of each flash/burst/decal hierarchy otherwise land
            // on the first shot's rendered frame (#385). After the StopAll calls above, which empty
            // the pools this refills.
            try
            {
                WeaponVfxPrewarm.Run();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponVfx] VFX prewarm threw safely: {e}");
            }

            // One fresh VFX report per round rather than per process: a diagnostic that only ever
            // fires on the first landing of a session is no use on the second.
            WeaponVfxDiagnostics.Reset();
        }

        /// <summary>
        /// Round-end teardown. Individual flashes expire on their own in well under two seconds, so
        /// this is not about ordinary cleanup — it is about the scene transition, where a live
        /// effect parented to a weapon that is about to be destroyed would otherwise be orphaned.
        /// Deliberately global rather than per-weapon: a single player dropping a gun must NOT clear
        /// everyone else's flashes, so drop/swap/death rely on the per-instance lifetime instead.
        /// </summary>
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.EndOfGame))]
        [HarmonyPostfix]
        private static void EndOfGame_Postfix()
        {
            WeaponMuzzleFlash.StopAll();
            WeaponImpactEffects.StopAll();
            WeaponBulletHoleDecals.StopAll();
            WeaponImpactAudio.StopAll();
        }

        /// <summary>Clear the registered flag on disconnect. The next session gets a fresh
        /// NetworkManager, and a stale flag would skip re-registration and silently drop every
        /// weapon message for the rest of the process's life.</summary>
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPostfix]
        private static void Disconnect_Postfix()
        {
            Y4NGZWeaponNet.Reset();
            FlamethrowerStreamDriver.ResetNetworkHandlers();
            FlamethrowerStreamDriver.ResetEnemyTouches();
            WeaponMuzzleFlash.StopAll();
            WeaponImpactEffects.StopAll();
            WeaponBulletHoleDecals.StopAll();
            WeaponImpactAudio.StopAll();
        }
    }
}
