using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Why a bore could not be resolved. Returned rather than logged, so each consumer
    /// reports the failure in its own words — a muzzle flash and a tracer suppressed by the same
    /// cause are still two different sentences to whoever reads the log.</summary>
    internal enum WeaponVisualBoreFailure
    {
        None,
        MissingArguments,
        /// <summary>The instance has no child named <see cref="WeaponLandmarks.VisualRootName"/>, so
        /// every landmark on it would resolve somewhere plausible and wrong.</summary>
        NonAuthoritativeHost,
        BoreUnresolved,
    }

    /// <summary>
    /// <b>Where the gun is on this viewer's screen.</b> One authority, so muzzle flash, shell
    /// ejection, barrel smoke and any future tracer can never disagree about which of a held
    /// weapon's two models the viewer is actually looking at.
    ///
    /// <b>This is NOT a shot origin, and nothing in ballistics may call it.</b> That is the whole
    /// reason the routing was pulled out of <see cref="WeaponMuzzleFlash"/> and given a name:
    /// <c>Y4NGZWeaponBase.TryGetShotRay</c> used to take its origin from the world model's muzzle
    /// while taking its direction from the camera, and two parallel lines never meet — every impact
    /// landed off the crosshair by a constant world-space perpendicular offset, MEASURED IN GAME at
    /// 0.774 m on the Kar98K (2026-08-01, issue #111). The shot ray comes from the camera, position
    /// and direction, one ray. The bore is cosmetic: it says where to draw a flash, never where a
    /// bullet starts.
    ///
    /// <b>Which model.</b> A held weapon exists twice — the networked world-model item, and the
    /// local player's first-person prop under <c>hand.R</c> — and the same landmark resolves to two
    /// places metres apart. Only the local player with FP animation running is looking at the prop;
    /// everyone else, including the local player without it, is looking at the world model.
    ///
    /// Nothing here allocates or logs, so it is safe on a per-shot path.
    /// </summary>
    internal static class WeaponVisualBore
    {
        /// <summary>
        /// Resolve the bore on whichever model this viewer has on screen.
        /// </summary>
        /// <param name="worldInstance">The networked world-model item.</param>
        /// <param name="fpWeapon">The weapon as the first-person system knows it, or null.</param>
        /// <param name="fpHeldBy">Who is holding it. Only the LOCAL player can be looking at a
        /// first-person prop; for everyone else this resolves to the world model, which is correct.
        /// Both this and <paramref name="fpWeapon"/> null means "world model", so a caller with no
        /// first-person concept keeps world-model behaviour by passing nothing.</param>
        /// <param name="firstPerson">True when the resolved bore is the FP prop's. Callers use this
        /// to decide questions that only apply to the viewmodel — which layer to draw on, whose
        /// authoritative-host guard applies — not to decide where the shot goes.</param>
        internal static bool TryResolve(
            GameObject worldInstance,
            WeaponLandmarks landmarks,
            IY4NGZFpWeapon fpWeapon,
            PlayerControllerB fpHeldBy,
            out Vector3 origin,
            out Vector3 direction,
            out Transform host,
            out bool firstPerson,
            out WeaponVisualBoreFailure failure)
        {
            origin = Vector3.zero;
            direction = Vector3.forward;
            host = null;
            firstPerson = false;
            failure = WeaponVisualBoreFailure.None;

            if (worldInstance == null || landmarks == null)
            {
                failure = WeaponVisualBoreFailure.MissingArguments;
                return false;
            }

            firstPerson = WeaponFirstPersonAnimation.TryGetFirstPersonBore(
                fpWeapon, fpHeldBy, landmarks, out origin, out direction, out host);
            if (firstPerson)
                return true;

            // The contract's own guard, and it belongs to the world-model branch alone. The FP prop
            // is a different object with no VisualRootName child of its own; running this against it
            // would reject a bore that is correctly placed.
            if (!WeaponLandmarkResolver.ResolvedHostIsAuthoritative(worldInstance, landmarks))
            {
                failure = WeaponVisualBoreFailure.NonAuthoritativeHost;
                return false;
            }

            if (!WeaponLandmarkResolver.TryGetBore(worldInstance, landmarks, out origin, out direction))
            {
                failure = WeaponVisualBoreFailure.BoreUnresolved;
                return false;
            }

            host = WeaponLandmarkResolver.HostFor(worldInstance, landmarks);
            return true;
        }
    }
}
