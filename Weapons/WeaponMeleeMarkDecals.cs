using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The directional surface marks a melee weapon leaves on world geometry (#722), drawn through
    /// the bullet holes' shared cache (<see cref="WeaponBulletHoleDecals"/>): one cap, one lifetime,
    /// one fade, one scale, one stack-offset rule. The pure rules (names, orientation, the anchor
    /// verdict and probe, the strike sanitiser) are <see cref="MeleeMarkRules"/>; this is the Unity
    /// half.
    ///
    /// <b>A mark is parented only to a static world collider.</b> A bullet hole rides the collider
    /// it struck, and #680 found a hole parented to a creature floating where the creature died. A
    /// blade also lands on creatures' corpses, held items, turrets and doors, so the hit's own
    /// collider is never trusted: every peer, the hitting one included, probes the surface from the
    /// (point, normal) that travels on the wire (<see cref="TryResolveAnchor"/>) and decides the same
    /// way. No static anchor means no mark: it is skipped, never placed unparented, so it can never
    /// float.
    /// </summary>
    internal static class WeaponMeleeMarkDecals
    {
        private const int FamilyCount = 3;

        /// <summary>The loadable prefab names of every (kind, family) pair, resolved once. Indexed
        /// by <see cref="SlotIndex"/>; null until first asked.</summary>
        private static readonly string[][] ResolvedPrefabs = new string[5 * FamilyCount][];

        private static readonly bool[] FallbackWarned = new bool[5];

        /// <summary>
        /// Draw the mark of a melee world contact. Does nothing unless <paramref name="kind"/> leaves
        /// a mark and marks are enabled on this peer, and nothing when no static world anchor lies at
        /// the contact. <paramref name="strikeDirection"/> is the sanitised world direction the
        /// weapon travelled; when it lies along the surface, the mark's long axis (+Y) follows it,
        /// otherwise the mark takes the bullet hole's random roll about the normal.
        /// </summary>
        internal static void PlayWorldHit(
            Vector3 point,
            Vector3 normal,
            WeaponWorldImpactFamily family,
            WeaponWorldContactKind kind,
            Vector3 strikeDirection)
        {
            if (!WeaponWorldImpactFamilies.LeavesMark(kind) || !WeaponBulletHoleDecals.MarksEnabled)
                return;

            if (!IsUsableNormal(normal))
                return;

            if (!TryResolveAnchor(point, normal, out Collider anchor))
                return;

            // One normal for the probe, the orientation's forward and the strike projection: the
            // one the anchor probe normalises to (minus its direction).
            MeleeMarkRules.AnchorProbe(
                point.x, point.y, point.z, normal.x, normal.y, normal.z,
                out _, out _, out _, out float nx, out float ny, out float nz);
            Vector3 unitNormal = new Vector3(-nx, -ny, -nz);
            Quaternion orientation = MeleeMarkRules.TryProjectStrike(
                unitNormal.x, unitNormal.y, unitNormal.z,
                strikeDirection.x, strikeDirection.y, strikeDirection.z,
                out float ux, out float uy, out float uz)
                ? Quaternion.LookRotation(unitNormal, new Vector3(ux, uy, uz))
                : WeaponBulletHoleDecals.RandomRollOrientation(unitNormal);

            WeaponBulletHoleDecals.PlaceMark(
                anchor,
                point,
                unitNormal,
                orientation,
                kind,
                ResolvePrefabs(kind, family));
        }

        /// <summary>A normal the probe can use: finite and at least the rules' minimum length.</summary>
        private static bool IsUsableNormal(Vector3 normal)
        {
            double length = System.Math.Sqrt(
                (double)normal.x * normal.x + (double)normal.y * normal.y + (double)normal.z * normal.z);
            return !double.IsNaN(length) && !double.IsInfinity(length) && length >= MeleeMarkRules.MinStrikeLength;
        }

        /// <summary>
        /// Find the static world collider a mark at (<paramref name="point"/>,
        /// <paramref name="normal"/>) would stick to: the probe of <see cref="MeleeMarkRules.AnchorProbe"/>
        /// into the world mask, whose first hit must pass <see cref="IsStaticWorldAnchor"/>. The
        /// answer depends only on those two inputs and the scene, so every peer that puts the same
        /// floats through it gets the same decision.
        /// </summary>
        internal static bool TryResolveAnchor(Vector3 point, Vector3 normal, out Collider anchor)
        {
            anchor = null;
            MeleeMarkRules.AnchorProbe(
                point.x, point.y, point.z, normal.x, normal.y, normal.z,
                out float ox, out float oy, out float oz, out float dx, out float dy, out float dz);

            if (StartOfRound.Instance == null)
                return false;

            int mask = StartOfRound.Instance.collidersAndRoomMaskAndDefault;
            if (!Physics.Raycast(
                    new Vector3(ox, oy, oz),
                    new Vector3(dx, dy, dz),
                    out RaycastHit hit,
                    MeleeMarkRules.AnchorProbeLengthMetres,
                    mask,
                    QueryTriggerInteraction.Ignore))
                return false;

            if (!IsStaticWorldAnchor(hit.collider))
                return false;

            anchor = hit.collider;
            return true;
        }

        /// <summary>
        /// Whether <paramref name="collider"/> is part of the static world: an impact surface (not a
        /// player, creature or item) that is not a rigidbody, an item, a creature, a player or a
        /// hazard (turret, landmine, spike roof trap). Cached per collider beside
        /// <see cref="WeaponImpactEffects.IsImpactSurface"/>'s answer.
        /// </summary>
        internal static bool IsStaticWorldAnchor(Collider collider)
        {
            if (collider == null)
                return false;

            if (WeaponImpactEffects.TryGetCachedAnchor(collider, out bool cached))
                return cached;

            MarkAnchorTraits traits = MarkAnchorTraits.None;
            if (WeaponImpactEffects.IsImpactSurface(collider))
                traits |= MarkAnchorTraits.ImpactSurface;
            if (collider.attachedRigidbody != null)
                traits |= MarkAnchorTraits.Rigidbody;
            if (collider.GetComponentInParent<GrabbableObject>() != null)
                traits |= MarkAnchorTraits.Grabbable;
            if (collider.GetComponentInParent<EnemyAICollisionDetect>() != null)
                traits |= MarkAnchorTraits.Enemy;
            if (collider.GetComponentInParent<PlayerControllerB>() != null)
                traits |= MarkAnchorTraits.Player;
            if (ImpactMaterialCatalog.IsMetalHazard(collider)
                || collider.GetComponentInParent<SpikeRoofTrap>() != null)
                traits |= MarkAnchorTraits.Hazard;

            bool isAnchor = MeleeMarkRules.IsStaticWorldAnchor(traits);
            WeaponImpactEffects.StoreAnchor(collider, isAnchor);
            return isAnchor;
        }

        /// <summary>
        /// Bank the mark prefabs that exist in the bundle, for the round-start prewarm
        /// (<see cref="WeaponBulletHoleDecals.Prewarm"/>). A shape whose art is not shipped yet is
        /// skipped quietly: it draws bullet-hole art, which the same prewarm already banked.
        /// </summary>
        internal static int PrewarmExisting(Transform stagingParent)
        {
            int warmed = 0;
            for (int kind = (int)WeaponWorldContactKind.MeleeChop; kind <= (int)WeaponWorldContactKind.MeleeBlunt; kind++)
            {
                for (int family = 0; family < FamilyCount; family++)
                {
                    WeaponWorldContactKind contactKind = (WeaponWorldContactKind)kind;
                    WeaponWorldImpactFamily impactFamily = (WeaponWorldImpactFamily)family;
                    string[] resolved = ResolvePrefabs(contactKind, impactFamily);
                    if (ReferenceEquals(
                            resolved,
                            WeaponBulletHoleDecals.PrefabsFor(
                                MeleeMarkRules.FallbackBulletHoleFamily(contactKind, impactFamily))))
                        continue;

                    warmed += WeaponBulletHoleDecals.PrewarmFamily(resolved, stagingParent);
                }
            }

            return warmed;
        }

        /// <summary>
        /// The prefab names a (kind, family) mark draws, resolved once: the mark prefabs when they
        /// load, else the bullet-hole prefabs of the same family
        /// (<see cref="MeleeMarkRules.FallbackBulletHoleFamily"/>), with one warning per shape.
        /// </summary>
        private static string[] ResolvePrefabs(WeaponWorldContactKind kind, WeaponWorldImpactFamily family)
        {
            // The slot clamps an out-of-range family to Default; the names must come from the same
            // family, or the slot would cache another family's (or an empty) list.
            if ((int)family < 0 || (int)family >= FamilyCount)
                family = WeaponWorldImpactFamily.Default;

            int slot = SlotIndex(kind, family);
            string[] resolved = ResolvedPrefabs[slot];
            if (resolved != null)
                return resolved;

            string[] names = MeleeMarkRules.PrefabNames(kind, family);
            int loadable = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (WeaponVfxRuntimeAssets.TryLoadPrefabQuiet(names[i]) != null)
                    loadable++;
            }

            // An empty name list (a kind with no mark) is never a loadable list: it takes the fallback.
            if (names.Length > 0 && loadable == names.Length)
            {
                resolved = names;
            }
            else if (loadable > 0)
            {
                resolved = new string[loadable];
                int next = 0;
                for (int i = 0; i < names.Length; i++)
                {
                    if (WeaponVfxRuntimeAssets.TryLoadPrefabQuiet(names[i]) != null)
                        resolved[next++] = names[i];
                }
            }
            else
            {
                int kindIndex = (int)kind;
                if (!FallbackWarned[kindIndex])
                {
                    FallbackWarned[kindIndex] = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeaponVfx] Melee mark prefabs for {MeleeMarkRules.ShapeName(kind)} are not in " +
                        $"{WeaponVfxRuntimeAssets.BundleName}; using bullet-hole prefabs until W7-A ships them.");
                }

                resolved = WeaponBulletHoleDecals.PrefabsFor(MeleeMarkRules.FallbackBulletHoleFamily(kind, family));
            }

            ResolvedPrefabs[slot] = resolved;
            return resolved;
        }

        private static int SlotIndex(WeaponWorldContactKind kind, WeaponWorldImpactFamily family)
        {
            int familyIndex = (int)family;
            if (familyIndex < 0 || familyIndex >= FamilyCount)
                familyIndex = 0;
            return (int)kind * FamilyCount + familyIndex;
        }
    }
}
