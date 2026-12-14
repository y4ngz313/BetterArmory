using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Geometry shared by both views. All positions are in metres.</summary>
    internal static class AmmoPickupPose
    {
        // Vanilla rotates about the floor pivot but adds positionOffset in the holder's
        // frame. Seat the chosen point on the fitted mesh without moving the floor model.
        internal static void OnHolder(AmmoPickupConfig config, Vector3 centre, Vector3 size,
            out Vector3 offset, out Quaternion rotation)
        {
            rotation = Quaternion.Euler(config.HoldRotationOffset);
            if (config.HoldTwoHandedAnimation)
            {
                // Root-relative fallback for rigs without both hands.
                offset = config.HoldPositionOffset;
                return;
            }

            // The bundled canister and procedural flare run along +Z. The bundled flare
            // and procedural canister run along +Y.
            if ((config.Id == AmmoPickupCatalog.CryoGrenadeId || config.Id == AmmoPickupCatalog.FlareId)
                && size.z > size.y)
                rotation *= Quaternion.Euler(-90f, 0f, 0f);

            // With the printed carton face upright the near corner is +X, -Y, +Z.
            Vector3 contact = config.IsThrowable
                ? centre
                : centre + new Vector3(size.x, -size.y, size.z) * 0.5f;
            offset = config.HoldPositionOffset - rotation * contact;
        }

        // Ignore collapsed hands or a rig stretched beyond the span of HoldForward.
        internal static bool BetweenHands(Vector3 left, Vector3 right, Vector3 up, bool tank,
            out Vector3 centre, out Quaternion rotation)
        {
            Vector3 axis = right - left;
            centre = (left + right) * 0.5f;
            rotation = Quaternion.identity;
            if (axis.sqrMagnitude < 0.01f || axis.sqrMagnitude > 0.64f ||
                Vector3.Cross(axis, up).sqrMagnitude < 0.0001f)
                return false;

            rotation = Quaternion.LookRotation(axis, up);
            if (tank)
                rotation *= Quaternion.Euler(90f, 0f, 0f);
            return true;
        }
    }
}
