using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Cached zero-dependency reflection bridge from BetterArmory to <c>ModelReplacementAPI</c>
    /// and <c>Y4NGZInteractions</c>'s <c>ExternalPlayerModelBridge</c>.
    /// </summary>
    internal static class ExternalPlayerModelSyncBridge
    {
        private const BindingFlags AllInstanceFlags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AllStaticFlags =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly (string lcName, HumanBodyBones humanBone)[] FingerBoneMap =
        {
            ("finger1.L", HumanBodyBones.LeftThumbProximal),
            ("finger1.L.001", HumanBodyBones.LeftThumbDistal),
            ("finger2.L", HumanBodyBones.LeftIndexProximal),
            ("finger2.L.001", HumanBodyBones.LeftIndexIntermediate),
            ("finger3.L", HumanBodyBones.LeftMiddleProximal),
            ("finger3.L.001", HumanBodyBones.LeftMiddleIntermediate),
            ("finger4.L", HumanBodyBones.LeftRingProximal),
            ("finger4.L.001", HumanBodyBones.LeftRingIntermediate),
            ("finger5.L", HumanBodyBones.LeftLittleProximal),
            ("finger5.L.001", HumanBodyBones.LeftLittleIntermediate),
            ("finger1.R", HumanBodyBones.RightThumbProximal),
            ("finger1.R.001", HumanBodyBones.RightThumbDistal),
            ("finger2.R", HumanBodyBones.RightIndexProximal),
            ("finger2.R.001", HumanBodyBones.RightIndexIntermediate),
            ("finger3.R", HumanBodyBones.RightMiddleProximal),
            ("finger3.R.001", HumanBodyBones.RightMiddleIntermediate),
            ("finger4.R", HumanBodyBones.RightRingProximal),
            ("finger4.R.001", HumanBodyBones.RightRingIntermediate),
            ("finger5.R", HumanBodyBones.RightLittleProximal),
            ("finger5.R.001", HumanBodyBones.RightLittleIntermediate),
        };

        private sealed class CachedPlayerReplacement
        {
            public Component BodyComponent;
            public GameObject ReplacementRoot;
            public Transform RightHand;
            public Transform LeftHand;
            public (Transform vanillaFinger, Transform customFinger, Quaternion rotOffset)[] FingerPairs;
            public int LastCheckedFrame = -1;
        }

        private static readonly Dictionary<PlayerControllerB, CachedPlayerReplacement> PlayerCaches =
            new Dictionary<PlayerControllerB, CachedPlayerReplacement>();

        private static bool _interactionsProbed;
        private static Func<PlayerControllerB, bool> _syncCustomViewModelDelegate;
        private static Func<PlayerControllerB, bool> _trySyncExternalAvatarDelegate;

        private static bool _mrapiProbed;
        private static Type _mrBodyType;
        private static Type _mrRotationOffsetType;
        private static FieldInfo _mrIsActiveField;
        private static FieldInfo _mrReplacementModelField;
        private static FieldInfo _mrReplacementViewModelField;
        private static PropertyInfo _mrAvatarProp;
        private static PropertyInfo _mrShadowAvatarProp;
        private static PropertyInfo _mrViewModelAvatarProp;
        private static MethodInfo _mrAvatarUpdateMethod;
        private static MethodInfo _mrViewModelUpdateMethod;
        private static FieldInfo _mrRotationOffsetQuatField;

        internal static bool HasActiveBodyReplacement(PlayerControllerB player)
        {
            return TryGetReplacementHands(player, out _, out _, out _);
        }

        internal static bool HasActiveCustomViewModel(PlayerControllerB player)
        {
            if (player == null)
                return false;

            EnsureMrapiResolved();
            if (_mrBodyType == null || _mrReplacementViewModelField == null)
                return false;

            try
            {
                Component body = FindActiveBodyReplacementComponent(player);
                if (body == null)
                    return false;

                GameObject vm = _mrReplacementViewModelField.GetValue(body) as GameObject;
                return vm != null;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryGetReplacementHands(
            PlayerControllerB player,
            out GameObject replacementRoot,
            out Transform rightHand,
            out Transform leftHand)
        {
            replacementRoot = null;
            rightHand = null;
            leftHand = null;
            if (player == null)
                return false;

            EnsureMrapiResolved();
            if (_mrBodyType == null || _mrReplacementModelField == null)
                return false;

            try
            {
                CachedPlayerReplacement cache = RefreshPlayerCache(player);
                if (cache == null ||
                    cache.ReplacementRoot == null ||
                    cache.RightHand == null ||
                    cache.LeftHand == null)
                {
                    return false;
                }

                replacementRoot = cache.ReplacementRoot;
                rightHand = cache.RightHand;
                leftHand = cache.LeftHand;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static void SyncCustomViewModelFromVanillaArms(PlayerControllerB player)
        {
            if (player == null || player.isPlayerDead)
                return;

            EnsureInteractionsResolved();
            if (_syncCustomViewModelDelegate != null)
            {
                try
                {
                    if (_syncCustomViewModelDelegate(player))
                        return;
                }
                catch
                {
                }
            }

            EnsureMrapiResolved();
            if (_mrBodyType == null || _mrViewModelAvatarProp == null || _mrViewModelUpdateMethod == null)
                return;

            try
            {
                Component body = FindActiveBodyReplacementComponent(player);
                if (body == null)
                    return;

                object vmAvatar = _mrViewModelAvatarProp.GetValue(body, null);
                if (vmAvatar != null)
                    _mrViewModelUpdateMethod.Invoke(vmAvatar, null);
            }
            catch
            {
            }
        }

        internal static void SyncExternalAvatarFromVanillaBody(PlayerControllerB player)
        {
            if (player == null || player.isPlayerDead)
                return;

            EnsureInteractionsResolved();
            if (_trySyncExternalAvatarDelegate != null)
            {
                try
                {
                    if (_trySyncExternalAvatarDelegate(player))
                        return;
                }
                catch
                {
                }
            }

            EnsureMrapiResolved();
            if (_mrBodyType == null)
                return;

            try
            {
                CachedPlayerReplacement cache = RefreshPlayerCache(player);
                if (cache?.BodyComponent == null)
                    return;

                object avatar = _mrAvatarProp?.GetValue(cache.BodyComponent, null);
                if (avatar != null)
                    _mrAvatarUpdateMethod?.Invoke(avatar, null);

                object shadowAvatar = _mrShadowAvatarProp?.GetValue(cache.BodyComponent, null);
                if (shadowAvatar != null)
                    _mrAvatarUpdateMethod?.Invoke(shadowAvatar, null);

                if (cache.FingerPairs != null)
                {
                    for (int i = 0; i < cache.FingerPairs.Length; i++)
                    {
                        var pair = cache.FingerPairs[i];
                        if (pair.vanillaFinger != null && pair.customFinger != null)
                            pair.customFinger.rotation = pair.vanillaFinger.rotation * pair.rotOffset;
                    }
                }
            }
            catch
            {
            }
        }

        internal static void ClearCache()
        {
            PlayerCaches.Clear();
        }

        private static CachedPlayerReplacement RefreshPlayerCache(PlayerControllerB player)
        {
            if (!PlayerCaches.TryGetValue(player, out CachedPlayerReplacement cache))
            {
                cache = new CachedPlayerReplacement();
                PlayerCaches[player] = cache;
            }

            int frame = Time.frameCount;
            if (cache.LastCheckedFrame == frame)
                return cache;
            cache.LastCheckedFrame = frame;

            Component body = cache.BodyComponent;
            if (body == null || !IsBodyReplacementComponentActive(body))
            {
                body = FindActiveBodyReplacementComponent(player);
                cache.BodyComponent = body;
            }

            if (body == null)
            {
                cache.ReplacementRoot = null;
                cache.RightHand = null;
                cache.LeftHand = null;
                cache.FingerPairs = null;
                return cache;
            }

            GameObject model = _mrReplacementModelField.GetValue(body) as GameObject;
            if (model == null)
            {
                cache.ReplacementRoot = null;
                cache.RightHand = null;
                cache.LeftHand = null;
                cache.FingerPairs = null;
                return cache;
            }

            if (!ReferenceEquals(cache.ReplacementRoot, model) || cache.RightHand == null || cache.LeftHand == null)
            {
                cache.ReplacementRoot = model;
                Animator animator = model.GetComponentInChildren<Animator>(true);
                if (animator != null && animator.isHuman)
                {
                    cache.RightHand = animator.GetBoneTransform(HumanBodyBones.RightHand);
                    cache.LeftHand = animator.GetBoneTransform(HumanBodyBones.LeftHand);
                    cache.FingerPairs = BuildFingerPairs(player, animator);
                }
                else
                {
                    cache.RightHand = null;
                    cache.LeftHand = null;
                    cache.FingerPairs = null;
                }
            }

            return cache;
        }

        private static (Transform vanillaFinger, Transform customFinger, Quaternion rotOffset)[] BuildFingerPairs(
            PlayerControllerB player,
            Animator customAnimator)
        {
            Transform bodyRoot = player.playerBodyAnimator != null
                ? player.playerBodyAnimator.transform
                : player.transform;
            Transform leftHand = bodyRoot.Find("spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L");
            Transform rightHand = bodyRoot.Find("spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R");
            if (leftHand == null && rightHand == null)
                return Array.Empty<(Transform, Transform, Quaternion)>();

            var list = new List<(Transform, Transform, Quaternion)>(FingerBoneMap.Length);
            for (int i = 0; i < FingerBoneMap.Length; i++)
            {
                string lcName = FingerBoneMap[i].lcName;
                HumanBodyBones humanBone = FingerBoneMap[i].humanBone;
                Transform customFinger = customAnimator.GetBoneTransform(humanBone);
                if (customFinger == null)
                    continue;

                Transform searchHand = lcName.IndexOf(".L", StringComparison.Ordinal) >= 0 ? leftHand : rightHand;
                Transform vanillaFinger = FindDeepChildByName(searchHand, lcName);
                if (vanillaFinger == null)
                    continue;

                Quaternion offset = ReadRotationOffset(customFinger);
                list.Add((vanillaFinger, customFinger, offset));
            }
            return list.ToArray();
        }

        private static Quaternion ReadRotationOffset(Transform bone)
        {
            if (bone == null || _mrRotationOffsetType == null || _mrRotationOffsetQuatField == null)
                return Quaternion.identity;

            try
            {
                Component comp = bone.GetComponent(_mrRotationOffsetType);
                if (comp != null && _mrRotationOffsetQuatField.GetValue(comp) is Quaternion q)
                    return q;
            }
            catch
            {
            }
            return Quaternion.identity;
        }

        private static Transform FindDeepChildByName(Transform root, string exactName)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, exactName, StringComparison.Ordinal))
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDeepChildByName(root.GetChild(i), exactName);
                if (found != null)
                    return found;
            }
            return null;
        }

        private static Component FindActiveBodyReplacementComponent(PlayerControllerB player)
        {
            if (player == null || _mrBodyType == null)
                return null;

            Component[] candidates = player.GetComponents(_mrBodyType);
            for (int i = 0; i < candidates.Length; i++)
            {
                Component c = candidates[i];
                if (c != null && IsBodyReplacementComponentActive(c))
                    return c;
            }
            return null;
        }

        private static bool IsBodyReplacementComponentActive(Component c)
        {
            if (c == null)
                return false;
            if (_mrIsActiveField == null)
                return true;

            try
            {
                return !(_mrIsActiveField.GetValue(c) is bool flag) || flag;
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureInteractionsResolved()
        {
            if (_interactionsProbed)
                return;
            _interactionsProbed = true;

            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly asm = assemblies[i];
                    if (!string.Equals(asm.GetName().Name, "Y4NGZInteractions", StringComparison.Ordinal))
                        continue;

                    Type bridgeType = asm.GetType(
                        "Y4NGZInteractions.InteractionAnimationApi.Presenters.ExternalPlayerModelBridge",
                        false);
                    if (bridgeType == null)
                        break;

                    MethodInfo syncVm = bridgeType.GetMethod(
                        "SyncCustomViewModelFromVanillaArms",
                        AllStaticFlags,
                        null,
                        new[] { typeof(PlayerControllerB) },
                        null);
                    if (syncVm != null && syncVm.ReturnType == typeof(bool))
                    {
                        _syncCustomViewModelDelegate = (Func<PlayerControllerB, bool>)Delegate.CreateDelegate(
                            typeof(Func<PlayerControllerB, bool>), syncVm);
                    }

                    MethodInfo syncBody = bridgeType.GetMethod(
                        "TrySyncExternalAvatar",
                        AllStaticFlags,
                        null,
                        new[] { typeof(PlayerControllerB) },
                        null);
                    if (syncBody != null && syncBody.ReturnType == typeof(bool))
                    {
                        _trySyncExternalAvatarDelegate = (Func<PlayerControllerB, bool>)Delegate.CreateDelegate(
                            typeof(Func<PlayerControllerB, bool>), syncBody);
                    }
                    break;
                }
            }
            catch
            {
            }
        }

        private static void EnsureMrapiResolved()
        {
            if (_mrapiProbed)
                return;
            _mrapiProbed = true;

            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly asm = assemblies[i];
                    string name = asm.GetName().Name ?? string.Empty;
                    if (name.IndexOf("ModelReplacementAPI", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    _mrBodyType = asm.GetType("ModelReplacement.BodyReplacementBase", false);
                    _mrRotationOffsetType =
                        asm.GetType("ModelReplacement.AvatarBodyUpdater.RotationOffset", false) ??
                        asm.GetType("ModelReplacement.Scripts.RotationOffset", false);

                    if (_mrBodyType != null)
                    {
                        _mrIsActiveField = _mrBodyType.GetField("IsActive", AllInstanceFlags);
                        _mrReplacementModelField = _mrBodyType.GetField("replacementModel", AllInstanceFlags);
                        _mrReplacementViewModelField = _mrBodyType.GetField("replacementViewModel", AllInstanceFlags);
                        _mrAvatarProp = _mrBodyType.GetProperty("avatar", AllInstanceFlags);
                        _mrShadowAvatarProp = _mrBodyType.GetProperty("shadowAvatar", AllInstanceFlags);
                        _mrViewModelAvatarProp = _mrBodyType.GetProperty("viewModelAvatar", AllInstanceFlags);

                        Type avatarUpdaterType = asm.GetType("ModelReplacement.AvatarBodyUpdater.AvatarUpdater", false);
                        _mrAvatarUpdateMethod = avatarUpdaterType?.GetMethod("Update", AllInstanceFlags, null, Type.EmptyTypes, null);

                        Type vmUpdaterType = asm.GetType("ModelReplacement.Scripts.Player.ViewModelUpdater", false);
                        _mrViewModelUpdateMethod =
                            vmUpdaterType?.GetMethod("UpdateViewModel", AllInstanceFlags, null, Type.EmptyTypes, null) ??
                            vmUpdaterType?.GetMethod("Update", AllInstanceFlags, null, Type.EmptyTypes, null);
                    }

                    if (_mrRotationOffsetType != null)
                        _mrRotationOffsetQuatField = _mrRotationOffsetType.GetField("offset", AllInstanceFlags);

                    break;
                }
            }
            catch
            {
            }
        }
    }
}
