using System;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// The vanilla shovel's surface mark (#722 W7-D). A postfix on <c>Shovel.HitShovel</c>
    /// (<c>Shovel.cs:147</c>) on the shovel's owner only: <c>HitShovel</c> also runs on every
    /// other peer when <c>syncUseFunction</c> replays <c>ItemActivate</c> through
    /// <c>ActivateItemRpc</c> (<c>GrabbableObject.cs:815-845</c>), and each of those would draw
    /// the same mark again. It re-runs vanilla's cast with vanilla's arguments, takes the nearest
    /// world hit vanilla would, behind the two #122 guards (no degenerate zero-distance overlap; a
    /// clear camera line to the point), skips the mark when the same cast holds a creature or
    /// player vanilla's own filter would hit, draws the burst and the Blunt mark and publishes them
    /// through <see cref="ShovelNet"/>. Vanilla's damage, sounds, noise and RPC run untouched
    /// before it; no prefix.
    /// </summary>
    [HarmonyPatch]
    internal static class ShovelImpactPatch
    {
        private static readonly RaycastHit[] Hits = new RaycastHit[ShovelMarkRules.MaxCastHits];
        private static readonly ShovelHitCandidate[] Candidates = new ShovelHitCandidate[ShovelMarkRules.MaxCastHits];
        private static bool _failureLogged;

        // Harmony field injection (___previousPlayerHeldBy, ___shovelMask): zero reflection per swing.
        [HarmonyPatch(typeof(Shovel), nameof(Shovel.HitShovel))]
        [HarmonyPostfix]
        private static void HitShovel_Postfix(
            Shovel __instance, bool cancel, PlayerControllerB ___previousPlayerHeldBy, int ___shovelMask)
        {
            try
            {
                if (cancel || __instance == null || Plugin.WeaponsVanillaShovelMarks == null
                    || !Plugin.WeaponsVanillaShovelMarks.Value || !__instance.IsOwner)
                    return;

                PlayerControllerB holder = ___previousPlayerHeldBy;
                if (holder == null || holder != LocalPlayerLookup.Resolve())
                    return;

                StartOfRound round = StartOfRound.Instance;
                Camera camera = holder.gameplayCamera;
                if (round == null || camera == null)
                    return;

                Transform view = camera.transform;
                Vector3 eye = view.position;

                // Vanilla's cast, Shovel.cs:162, with the same arguments, into a fixed buffer.
                int count = Physics.SphereCastNonAlloc(
                    eye + view.right * ShovelMarkRules.CastSideOffsetMetres,
                    ShovelMarkRules.CastRadiusMetres,
                    view.forward,
                    Hits,
                    ShovelMarkRules.CastDistanceMetres,
                    ___shovelMask,
                    QueryTriggerInteraction.Collide);
                if (count <= 0)
                    return;

                for (int i = 0; i < count; i++)
                {
                    Collider hitCollider = Hits[i].collider;
                    Transform hitTransform = Hits[i].transform;
                    Candidates[i] = new ShovelHitCandidate
                    {
                        Distance = Hits[i].distance,
                        Layer = hitTransform != null ? hitTransform.gameObject.layer : -1,
                        IsTrigger = hitCollider != null && hitCollider.isTrigger,
                        Rejected = hitCollider == null,
                    };
                }

                int chosen = -1;
                for (int attempt = 0; attempt < count; attempt++)
                {
                    int index = ShovelMarkRules.SelectNearest(Candidates, count);
                    if (index < 0)
                        return;

                    Vector3 point = Hits[index].point;
                    Collider target = Hits[index].collider;
                    bool linecastHit = Physics.Linecast(
                        eye, point, out RaycastHit block, round.collidersAndRoomMaskAndDefault, QueryTriggerInteraction.Ignore);
                    bool blocked = ShovelMarkRules.IsLineOfSightBlocked(
                        linecastHit, linecastHit && block.collider == target, block.distance, Vector3.Distance(eye, point));
                    if (blocked || !WeaponImpactEffects.IsImpactSurface(target))
                    {
                        Candidates[index].Rejected = true;
                        continue;
                    }

                    chosen = index;
                    break;
                }

                // Parity with the melee swing (world only when nothing living was hit) and with
                // vanilla's surface clip (Shovel.cs:237): any hit vanilla's IHittable filter accepts
                // suppresses the mark. Vanilla's Hit() return value is not observable from a postfix.
                bool anyHittable = chosen >= 0
                    && AnyVanillaHittable(count, eye, holder.transform, round.collidersAndRoomMaskAndDefault);
                if (!ShovelMarkRules.ShouldMarkWorld(chosen >= 0, anyHittable))
                    return;

                RaycastHit hit = Hits[chosen];
                Collider collider = hit.collider;
                int surface = WeaponSurfaceClassifier.ResolveSurfaceIndex(collider);
                WeaponWorldImpactFamily worldFamily = WeaponImpactEffects.WorldFamilyFor(surface, collider);
                MeleeMarkRules.StrikeLocal(ShovelMarkRules.Kind, out float lx, out float ly, out float lz);
                Vector3 strike = view.rotation * new Vector3(lx, ly, lz);

                // The receivers' sanitiser, before drawing and publishing, so every peer probes the
                // mark's anchor from these exact floats.
                float px = hit.point.x, py = hit.point.y, pz = hit.point.z;
                float nx = hit.normal.x, ny = hit.normal.y, nz = hit.normal.z;
                float sx = strike.x, sy = strike.y, sz = strike.z;
                short wireSurface = ShovelMarkRules.ToWireSurface(surface);
                byte family = (byte)worldFamily;
                int surfaceCount = round.footstepSurfaces != null ? round.footstepSurfaces.Length : 0;
                if (!ShovelMarkRules.Sanitize(
                        ref px, ref py, ref pz, ref nx, ref ny, ref nz, ref sx, ref sy, ref sz,
                        ref wireSurface, ref family, surfaceCount))
                    return;

                var sanitisedPoint = new Vector3(px, py, pz);
                var sanitisedNormal = new Vector3(nx, ny, nz);
                var sanitisedStrike = new Vector3(sx, sy, sz);
                ShovelNet.Draw(sanitisedPoint, sanitisedNormal, sanitisedStrike, wireSurface, family, collider);
                ShovelNet.Publish(
                    __instance.NetworkObjectId, sanitisedPoint, sanitisedNormal, sanitisedStrike, wireSurface, family);
            }
            catch (Exception e)
            {
                if (_failureLogged)
                    return;

                _failureLogged = true;
                Plugin.Log?.LogWarning($"[Y4NGZMelee] Shovel mark postfix threw safely (logged once): {e}");
            }
        }

        /// <summary>
        /// Whether the cast holds a hit vanilla's own filter (<c>Shovel.cs:186</c>) would call
        /// <c>Hit()</c> on, evaluated in vanilla's order: its <c>Linecast</c> runs only when the
        /// transform carries an <c>IHittable</c>, is not the holder's and the point is not zero.
        /// </summary>
        private static bool AnyVanillaHittable(int count, Vector3 eye, Transform holderTransform, int occluderMask)
        {
            for (int i = 0; i < count; i++)
            {
                Transform hitTransform = Hits[i].transform;
                if (hitTransform == null)
                    continue;

                Vector3 point = Hits[i].point;
                bool hasHittable = hitTransform.TryGetComponent(out IHittable _);
                bool isHolder = hitTransform == holderTransform;
                bool pointIsZero = point == Vector3.zero;
                bool linecastHit = hasHittable && !isHolder && !pointIsZero
                    && Physics.Linecast(eye, point, out RaycastHit _, occluderMask, QueryTriggerInteraction.Ignore);
                if (ShovelMarkRules.IsVanillaHittable(
                        hitTransform.gameObject.layer, hasHittable, isHolder, pointIsZero, linecastHit))
                    return true;
            }

            return false;
        }
    }
}
