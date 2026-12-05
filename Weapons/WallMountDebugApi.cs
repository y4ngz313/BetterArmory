using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// <b>The public seam for building a wall case on demand</b>, for captures and tests. Debug Tools' Pilot bus reaches
    /// it by reflection. A case built here is a scrap-pass mount to every peer: the same records, the same state message
    /// (so a late joiner's snapshot carries it), and the same round reset. Room gates, reservers and the host's
    /// Wall Mounts setting do not apply.
    ///
    /// House style follows <see cref="WeaponHostingApi"/>: a versioned protocol constant, Try-pattern bools,
    /// delegation-only bodies and BCL types only across the boundary. Every member catches its own exceptions and
    /// returns false with the exception's message; results are plain text in <c>key=value</c> tokens, invariant culture,
    /// and refusals start lower-case and name the cause.
    /// </summary>
    public static class WallMountDebugApi
    {
        /// <summary>See <see cref="WeaponHostingApi.ProtocolVersion"/> for the contract.</summary>
        public const int ProtocolVersion = 1;

        /// <summary>
        /// Host only. One case holding <paramref name="weapon"/> (a display name or config id: exact ignoring case, else
        /// the one display name containing it) on the rule-passing wall spot nearest the world point
        /// (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>). True and one line describing the case, or
        /// false and the refusal.
        /// </summary>
        public static bool TryBuild(string weapon, float x, float y, float z, out string result)
        {
            try
            {
                return WallMountRuntime.DebugBuild(weapon, new Vector3(x, y, z), out result);
            }
            catch (Exception e)
            {
                return Fail("build", e, out result);
            }
        }

        /// <summary>Any peer. True and one line per case this peer shows, each starting <c>id=</c>, or one line saying
        /// there are none.</summary>
        public static bool TryList(out string result)
        {
            try
            {
                result = WallMountRuntime.DebugList();
                return true;
            }
            catch (Exception e)
            {
                return Fail("list", e, out result);
            }
        }

        /// <summary>Host only. Removes every case <see cref="TryBuild"/> made on this host, on every peer, and despawns
        /// each one's weapon nobody has taken. True and one summary line, or false and the refusal.</summary>
        public static bool TryRemove(out string result)
        {
            try
            {
                return WallMountRuntime.DebugRemove(out result);
            }
            catch (Exception e)
            {
                return Fail("remove", e, out result);
            }
        }

        private static bool Fail(string what, Exception e, out string result)
        {
            Plugin.Log?.LogWarning("[WallMount] debug " + what + " failed safely: " + e);
            result = "failed: " + e.Message;
            return false;
        }
    }
}
