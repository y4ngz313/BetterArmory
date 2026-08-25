using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Owns the lingering ground-fire patches the flamethrower leaves behind. The visual is a runtime
    /// clone of the LingeringFire child inside the vanilla explosion prefab - nothing is bundled, and
    /// nothing is network-spawned: the server decides where a patch belongs and broadcasts the spot,
    /// then every client builds its own copy.
    /// </summary>
    internal static class FlamethrowerGroundFire
    {
        internal const float DefaultRadius = 1.6f;
        internal const float DefaultDurationSeconds = 5f;
        internal const float DefaultDwellSeconds = 1f;
        internal const int DefaultMaxPatches = 6;

        private const float SearchRetrySeconds = 2f;
        private const int MinPatches = 1;
        private const int MaxPatches = 24;

        private static readonly List<FlamethrowerGroundFirePatch> Patches =
            new List<FlamethrowerGroundFirePatch>();

        private static GameObject _template;
        private static float _nextSearchTime;
        private static bool _missingLogged;

        /// <summary>Builds one patch locally. The server calls this for itself and broadcasts the same spot.</summary>
        internal static FlamethrowerGroundFirePatch Spawn(
            Vector3 position, float radius, float duration, PlayerControllerB sourcePlayer)
        {
            if (Plugin.GroundFireEnabled != null && !Plugin.GroundFireEnabled.Value)
                return null;

            Transform container = ResolveContainer();
            if (container == null)
                return null;

            ResolveAssets();
            if (_template == null)
                return null;

            Prune();
            EnforceCap();

            GameObject host = new GameObject("Y4NGZ_FlamethrowerGroundFire");
            host.transform.SetParent(container, worldPositionStays: false);
            host.transform.position = position;
            host.transform.rotation = Quaternion.identity;

            FlamethrowerGroundFirePatch patch = host.AddComponent<FlamethrowerGroundFirePatch>();
            Patches.Add(patch);
            patch.Initialize(_template, radius, duration, sourcePlayer);
            return patch;
        }

        /// <summary>Server-side spot test so a held stream tops up one patch instead of stacking them.</summary>
        internal static bool HasPatchNear(Vector3 position, float radius)
        {
            Prune();
            for (int i = 0; i < Patches.Count; i++)
            {
                FlamethrowerGroundFirePatch patch = Patches[i];
                if (patch == null)
                    continue;
                float reach = Mathf.Max(radius, patch.Radius);
                if ((patch.Position - position).sqrMagnitude <= reach * reach)
                    return true;
            }

            return false;
        }

        internal static void Forget(FlamethrowerGroundFirePatch patch)
        {
            if (patch == null)
                return;
            Patches.Remove(patch);
        }

        internal static float ResolveRadius()
        {
            return Plugin.GroundFireRadius != null
                ? Mathf.Clamp(Plugin.GroundFireRadius.Value, 0.3f, 6f)
                : DefaultRadius;
        }

        internal static float ResolveDuration()
        {
            return Plugin.GroundFireDurationSeconds != null
                ? Mathf.Clamp(Plugin.GroundFireDurationSeconds.Value, 0.5f, 30f)
                : DefaultDurationSeconds;
        }

        private static void EnforceCap()
        {
            int cap = Plugin.GroundFireMaxPatches != null
                ? Mathf.Clamp(Plugin.GroundFireMaxPatches.Value, MinPatches, MaxPatches)
                : DefaultMaxPatches;

            // Oldest first, and Extinguish removes it from the list itself.
            while (Patches.Count >= cap)
            {
                FlamethrowerGroundFirePatch oldest = Patches[0];
                if (oldest == null)
                {
                    Patches.RemoveAt(0);
                    continue;
                }

                oldest.Extinguish();
                if (Patches.Count > 0 && Patches[0] == oldest)
                    Patches.RemoveAt(0);
            }
        }

        private static void Prune()
        {
            for (int i = Patches.Count - 1; i >= 0; i--)
            {
                if (Patches[i] == null)
                    Patches.RemoveAt(i);
            }
        }

        /// <summary>
        /// The map props container is rebuilt each round and destroyed with it, so patches parented
        /// under it need no separate round-end teardown.
        /// </summary>
        private static Transform ResolveContainer()
        {
            RoundManager round = RoundManager.Instance;
            GameObject props = round != null ? round.mapPropsContainer : null;
            return props != null ? props.transform : null;
        }

        private static void ResolveAssets()
        {
            if (_template != null)
                return;
            if (Time.unscaledTime < _nextSearchTime)
                return;
            _nextSearchTime = Time.unscaledTime + SearchRetrySeconds;

            GameObject explosion = StartOfRound.Instance != null ? StartOfRound.Instance.explosionPrefab : null;
            if (explosion == null)
            {
                WarnMissingOnce("StartOfRound has no explosionPrefab yet");
                return;
            }

            Transform lingering = FindDescendant(explosion.transform, "LingeringFire");
            if (lingering == null)
            {
                WarnMissingOnce("the vanilla explosion prefab carries no LingeringFire child");
                return;
            }

            _template = lingering.gameObject;
            Plugin.Log?.LogInfo(
                "[GroundFire] resolved the vanilla LingeringFire subtree (particles=" +
                _template.GetComponentsInChildren<ParticleSystem>(true).Length +
                ", lights=" + _template.GetComponentsInChildren<Light>(true).Length + ").");
        }

        private static Transform FindDescendant(Transform root, string name)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform candidate = all[i];
                if (candidate != null && candidate != root &&
                    candidate.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    return candidate;
            }

            return null;
        }

        private static void WarnMissingOnce(string reason)
        {
            if (_missingLogged)
                return;
            _missingLogged = true;
            Plugin.Log?.LogWarning(
                "[GroundFire] " + reason + "; lingering fire stays off and the search retries.");
        }
    }
}
