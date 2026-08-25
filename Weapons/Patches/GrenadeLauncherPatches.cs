using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.Interactive.Feedback;

#pragma warning disable Harmony003

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Grenade-launcher presentation and server-authoritative impact synchronization. Fire transport
    /// remains the vanilla ShotgunItem RPC; AmmoReloadPatches replaces only its hitscan body.
    /// </summary>
    [HarmonyPatch]
    internal static class GrenadeLauncherPatches
    {
        private const string DetonationMessage = "Y4NGZ_GrenadeLauncher_Detonate_v1";

        private static readonly Dictionary<ulong, uint> NextShotByWeapon =
            new Dictionary<ulong, uint>();
        private static bool _handlersRegistered;

        internal static void FireLocal(
            ShotgunItem shotgun,
            Vector3 shotgunPosition,
            Vector3 shotgunForward)
        {
            if (shotgun == null)
                return;

            RegisterNetworkHandlers();
            shotgun.isReloading = false;

            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (shotgun.isHeld && shotgun.playerHeldBy != null && shotgun.playerHeldBy == localPlayer)
                shotgun.playerHeldBy.playerBodyAnimator?.SetTrigger("ShootShotgun");

            if (shotgun.gunShootAudio != null &&
                shotgun.gunShootSFX != null &&
                shotgun.gunShootSFX.Length > 0)
            {
                RoundManager.PlayRandomClip(
                    shotgun.gunShootAudio,
                    shotgun.gunShootSFX,
                    true,
                    1f,
                    1840);
                WalkieTalkie.TransmitOneShotAudio(
                    shotgun.gunShootAudio,
                    shotgun.gunShootSFX[0]);
            }
            if (shotgun.gunShootParticle != null)
                shotgun.gunShootParticle.Play(withChildren: true);

            TriggerWorldProp(shotgun, "Y4NGZ_GrenadeLauncherProp_Fire");

            ulong weaponNetworkObjectId = shotgun.NetworkObjectId;
            uint shotId = NextShotId(weaponNetworkObjectId);
            bool authoritative = NetworkManager.Singleton == null ||
                NetworkManager.Singleton.IsServer;
            GameObject projectile = GrenadeLauncherProjectile.Spawn(
                shotgunPosition,
                shotgunForward,
                weaponNetworkObjectId,
                shotId,
                authoritative);
            if (projectile != null
                && shotgun.playerHeldBy != null
                && shotgun.playerHeldBy == localPlayer)
                CrosshairSignals.RecordCommittedLocalShot();
        }

        internal static void OnReloadStarted(ShotgunItem shotgun)
        {
            if (!IsGrenadeLauncher(shotgun))
                return;
            TriggerWorldProp(shotgun, "Y4NGZ_GrenadeLauncherProp_Reload");
        }

        internal static void PublishDetonation(
            ulong weaponNetworkObjectId,
            uint shotId,
            Vector3 position)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            GrenadeLauncherProjectile.DetonateSynced(
                weaponNetworkObjectId,
                shotId,
                position);

            if (manager?.CustomMessagingManager == null)
                return;

            int payloadSize = sizeof(ulong) + sizeof(uint) + sizeof(float) * 3;
            var writer = new FastBufferWriter(payloadSize, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(shotId);
                writer.WriteValueSafe(position.x);
                writer.WriteValueSafe(position.y);
                writer.WriteValueSafe(position.z);
                manager.CustomMessagingManager.SendNamedMessageToAll(
                    DetonationMessage,
                    writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void ConnectClientToPlayerObject_Postfix()
        {
            RegisterNetworkHandlers();
        }

        // Per-round reset, dispatched by RoundLifecycle.RoundStarted. It used to postfix
        // StartOfRound.StartGame, which never runs on a client (#214).
        internal static void OnRoundStarted()
        {
            NextShotByWeapon.Clear();
            GrenadeLauncherProjectile.DestroyAllActive();
            RegisterNetworkHandlers();
        }

        [HarmonyPatch(typeof(StartOfRound), "EndOfGame")]
        [HarmonyPostfix]
        private static void EndOfGame_Postfix()
        {
            NextShotByWeapon.Clear();
            GrenadeLauncherProjectile.DestroyAllActive();
        }

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void Disconnect_Postfix()
        {
            _handlersRegistered = false;
            NextShotByWeapon.Clear();
            GrenadeLauncherProjectile.DestroyAllActive();
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ReloadGunEffectsClientRpc))]
        [HarmonyPostfix]
        private static void ReloadGunEffectsClientRpc_Postfix(ShotgunItem __instance, bool start)
        {
            if (start && IsGrenadeLauncher(__instance) && !__instance.IsOwner)
                TriggerWorldProp(__instance, "Y4NGZ_GrenadeLauncherProp_Reload");
        }

        private static void RegisterNetworkHandlers()
        {
            if (_handlersRegistered ||
                NetworkManager.Singleton?.CustomMessagingManager == null)
                return;

            try
            {
                NetworkManager.Singleton.CustomMessagingManager.RegisterNamedMessageHandler(
                    DetonationMessage,
                    OnReceiveDetonation);
                _handlersRegistered = true;
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning(
                    "[GrenadeLauncher] detonation handler registration failed: " + e.Message);
            }
        }

        private static void OnReceiveDetonation(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
                    return;

                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out uint shotId);
                reader.ReadValueSafe(out float x);
                reader.ReadValueSafe(out float y);
                reader.ReadValueSafe(out float z);
                GrenadeLauncherProjectile.DetonateSynced(
                    weaponNetworkObjectId,
                    shotId,
                    new Vector3(x, y, z));
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning(
                    "[GrenadeLauncher] malformed detonation sync: " + e.Message);
            }
        }

        private static uint NextShotId(ulong weaponNetworkObjectId)
        {
            NextShotByWeapon.TryGetValue(weaponNetworkObjectId, out uint current);
            current = current == uint.MaxValue ? 1u : current + 1u;
            NextShotByWeapon[weaponNetworkObjectId] = current;
            return current;
        }

        private static bool IsGrenadeLauncher(ShotgunItem shotgun)
        {
            Y4NGZWeaponItem weapon = shotgun != null
                ? shotgun.GetComponent<Y4NGZWeaponItem>()
                : null;
            return weapon?.Config?.FireMode == WeaponFireMode.LobbedProjectile;
        }

        private static void TriggerWorldProp(ShotgunItem shotgun, string trigger)
        {
            if (shotgun == null || string.IsNullOrEmpty(trigger))
                return;
            Transform visual = shotgun.transform.Find(WeaponVisuals.GrenadeLauncherVisualChildName);
            Animator animator = visual != null ? visual.GetComponent<Animator>() : null;
            if (animator != null)
                animator.SetTrigger(trigger);
        }
    }
}

#pragma warning restore Harmony003
