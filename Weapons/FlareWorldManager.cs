using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Owns all settled permanent Road Flares for the current round. Flares burn forever until
    /// round start, ship leave, end of game, or disconnect; late joiners receive all active flares
    /// via <see cref="FlareNet"/>. Keeps HDRP point lights within <see cref="FlareRules.LightBudgetMaxLit"/>
    /// closest to the local camera so scattering many flares never degrades FPS.
    /// </summary>
    internal static class FlareWorldManager
    {
        private sealed class LiveFlare
        {
            internal uint Id;
            internal GameObject Root;
            internal Light RedLight;
            internal AudioSource Audio;
            internal float DistSq;
        }

        private static readonly FlareRegistry HostRegistry = new FlareRegistry();
        private static readonly FlareRegistry ClientRegistry = new FlareRegistry();
        private static readonly List<LiveFlare> Live = new List<LiveFlare>();

        private static FlareBudgetRunner _runner;
        private static float _nextBudgetAt;

        internal static void HostSettle(ulong throwerId, uint throwId, Vector3 position, Vector3 euler)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            FlareRecord rec = HostRegistry.AddHost(
                throwerId, throwId,
                position.x, position.y, position.z,
                euler.x, euler.y, euler.z,
                out uint evictedId);
            if (evictedId != 0u)
                DestroyById(evictedId);

            SpawnSettledVisual(in rec);
            FlareNet.PublishSettled(in rec);
        }

        internal static void OnRemoteSettled(in FlareRecord rec)
        {
            FlareProjectile.RemoveSynced(rec.ThrowerNetworkObjectId, rec.ThrowId);
            if (!ClientRegistry.AddRemote(in rec, out uint evictedId))
                return;
            if (evictedId != 0u)
                DestroyById(evictedId);

            SpawnSettledVisual(in rec);
        }

        internal static void CollectSnapshot(List<FlareRecord> destination)
        {
            HostRegistry.CopySnapshotTo(destination);
        }

        internal static void ClearAll(string reason)
        {
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].Audio != null)
                    Live[i].Audio.Stop();
                if (Live[i].Root != null)
                    Object.Destroy(Live[i].Root);
            }
            Live.Clear();
            HostRegistry.Clear();
            ClientRegistry.Clear();
            FlareProjectile.DestroyAllActive();
        }

        private static void SpawnSettledVisual(in FlareRecord rec)
        {
            EnsureRunner();
            var root = new GameObject("Y4NGZ_SettledFlare_" + rec.Id);
            root.transform.position = new Vector3(rec.X, rec.Y, rec.Z);
            root.transform.rotation = Quaternion.Euler(rec.RotX, rec.RotY, rec.RotZ);

            FlareContentAssets.MountBurningVisual(root.transform);
            Light redLight = FlareContentAssets.AttachBurningRig(root.transform, out AudioSource audio);
            Live.Add(new LiveFlare
            {
                Id = rec.Id,
                Root = root,
                RedLight = redLight,
                Audio = audio,
            });
            _nextBudgetAt = 0f;
        }

        private static void DestroyById(uint id)
        {
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].Id != id)
                    continue;
                if (Live[i].Audio != null)
                    Live[i].Audio.Stop();
                if (Live[i].Root != null)
                    Object.Destroy(Live[i].Root);
                Live.RemoveAt(i);
                return;
            }
        }

        private static void UpdateLightBudget()
        {
            if (Live.Count == 0 || Time.time < _nextBudgetAt)
                return;
            _nextBudgetAt = Time.time + 0.25f;

            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            Vector3 refPos = local != null && local.gameplayCamera != null
                ? local.gameplayCamera.transform.position
                : (local != null ? local.transform.position : Vector3.zero);

            for (int i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].Root == null)
                {
                    Live.RemoveAt(i);
                    continue;
                }
                Live[i].DistSq = (Live[i].Root.transform.position - refPos).sqrMagnitude;
            }

            if (Live.Count <= FlareRules.LightBudgetMaxLit)
            {
                for (int i = 0; i < Live.Count; i++)
                    if (Live[i].RedLight != null)
                        Live[i].RedLight.enabled = true;
                return;
            }

            Live.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
            for (int i = 0; i < Live.Count; i++)
            {
                if (Live[i].RedLight != null)
                    Live[i].RedLight.enabled = i < FlareRules.LightBudgetMaxLit;
            }
        }

        private static void EnsureRunner()
        {
            if (_runner != null)
                return;
            var host = new GameObject("BetterArmoryFlareBudgetRunner");
            Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<FlareBudgetRunner>();
        }

        private sealed class FlareBudgetRunner : MonoBehaviour
        {
            private void Update() => UpdateLightBudget();
        }
    }
}
