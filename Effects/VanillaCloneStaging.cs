// COPIED from Y4NGZUpgrades/Effects (#266). Both consumers are split across the two
// plugins - VanillaBurnRigAssets stays in Y4NGZUpgrades, the flamethrower moved here - and
// these are stateless vanilla-asset utilities with no networking and no shared registry, so
// a second copy costs nothing and duplicates no behaviour. Keep in sync by hand.
using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace BetterArmory.Effects
{
    /// <summary>
    /// Shared staging for runtime clones of vanilla VFX subtrees. Clones are built under a
    /// deactivated holder so nothing on them runs Awake before the netcode components are stripped,
    /// which is what keeps a cloned enemy or explosion part from registering with the NetworkManager.
    /// The caller positions, scales and activates what it gets back.
    /// </summary>
    internal static class VanillaCloneStaging
    {
        private static Transform _nursery;
        private static readonly List<NetworkBehaviour> BehaviourBuffer = new List<NetworkBehaviour>();
        private static readonly List<NetworkObject> NetworkObjectBuffer = new List<NetworkObject>();

        internal static GameObject CloneInactive(GameObject template, Transform parent, string name)
        {
            if (template == null || parent == null)
                return null;

            Transform nursery = EnsureNursery();
            if (nursery == null)
                return null;

            GameObject clone;
            try
            {
                clone = UnityEngine.Object.Instantiate(template, nursery, false);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[VanillaClone] cloning '" + template.name + "' failed: " + exception.Message);
                return null;
            }

            clone.name = name;
            clone.SetActive(false);
            StripNetworking(clone);

            clone.transform.SetParent(parent, false);
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            return clone;
        }

        /// <summary>
        /// Removes every NetworkBehaviour, then every NetworkObject, under <paramref name="root"/>
        /// (inactive ones too) and returns how many it removed. Vanilla VFX subtrees are authored as
        /// plain particles, lights and audio, but a future patch or another mod's replacement prefab
        /// could park a NetworkBehaviour under one; stripping a clone while it is still inactive keeps
        /// the spawn warnings out of the log. The native fists strip their first-person model, a copy
        /// of the game's arms, right after the library builds it under the player's camera, since
        /// Netcode's join sync throws on an unspawned NetworkObject under a spawned root.
        /// DestroyImmediate takes the components out before Netcode's next update, and the behaviours
        /// go first so none outlives the object it belongs to.
        /// </summary>
        internal static int StripNetworking(GameObject root)
        {
            int removed = 0;
            root.GetComponentsInChildren(true, BehaviourBuffer);
            for (int i = 0; i < BehaviourBuffer.Count; i++)
            {
                if (BehaviourBuffer[i] == null)
                    continue;
                UnityEngine.Object.DestroyImmediate(BehaviourBuffer[i]);
                removed++;
            }
            BehaviourBuffer.Clear();

            root.GetComponentsInChildren(true, NetworkObjectBuffer);
            for (int i = 0; i < NetworkObjectBuffer.Count; i++)
            {
                if (NetworkObjectBuffer[i] == null)
                    continue;
                UnityEngine.Object.DestroyImmediate(NetworkObjectBuffer[i]);
                removed++;
            }
            NetworkObjectBuffer.Clear();
            return removed;
        }

        private static Transform EnsureNursery()
        {
            if (_nursery != null)
                return _nursery;

            GameObject holder = new GameObject("Y4NGZ_VanillaCloneNursery");
            holder.SetActive(false);
            // DontSave keeps the staging holder alive across scene loads without a DontDestroyOnLoad
            // call on an already-deactivated object.
            holder.hideFlags = HideFlags.HideAndDontSave;
            _nursery = holder.transform;
            return _nursery;
        }
    }
}
