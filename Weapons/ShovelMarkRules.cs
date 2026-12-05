namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One hit of the vanilla shovel's sphere cast, reduced to what
    /// <see cref="ShovelMarkRules.SelectNearest"/> needs. <see cref="Rejected"/> is set by the caller
    /// once the line-of-sight or impact-surface guard refused the hit, so the next selection skips it.
    /// </summary>
    internal struct ShovelHitCandidate
    {
        public float Distance;
        /// <summary><c>hit.transform.gameObject.layer</c>, the layer vanilla tests.</summary>
        public int Layer;
        public bool IsTrigger;
        public bool Rejected;
    }

    /// <summary>
    /// The pure rules of the vanilla shovel's surface mark (#722 W7-D), Unity-free so
    /// <c>verification/MeleeRulesChecks</c> compiles them as they are. The owner's postfix on
    /// <c>Shovel.HitShovel</c> re-runs vanilla's cast, picks the hit the mark lands on, sanitises
    /// it and publishes it on <see cref="HitMessage"/>; the server validates and relays it; every
    /// peer draws it through the same sanitiser, so every peer probes the mark's anchor from
    /// bit-identical floats.
    /// </summary>
    internal static class ShovelMarkRules
    {
        /// <summary>Swinger to server, server to every other client.</summary>
        internal const string HitMessage = "Y4NGZ_Shovel_Hit_v1";

        /// <summary>ulong shovel NetworkObjectId, float point.xyz, float normal.xyz,
        /// float strike.xyz, short surfaceIndex, byte family.</summary>
        internal const int HitPayloadBytes = 47;

        /// <summary>The shovel's mark shape: a blunt hit.</summary>
        internal const WeaponWorldContactKind Kind = WeaponWorldContactKind.MeleeBlunt;

        /// <summary>The two layers vanilla treats as a world surface (<c>Shovel.cs:167</c>).</summary>
        internal const int RoomLayer = 8, CollidersLayer = 11;

        /// <summary>Vanilla's cast, <c>Shovel.cs:162</c>: from the camera shifted along its right
        /// axis by this, a sphere of this radius, along the camera's forward for this far.</summary>
        internal const float CastSideOffsetMetres = -0.35f, CastRadiusMetres = 0.8f, CastDistanceMetres = 1.5f;

        /// <summary>The re-run cast's fixed buffer: the same set as vanilla's
        /// <c>SphereCastAll</c> up to this many hits.</summary>
        internal const int MaxCastHits = 32;

        /// <summary>A collider this close to the end of the camera-to-point line is where the
        /// point lies, not in front of it.</summary>
        internal const float LosToleranceMetres = 0.05f;

        /// <summary>Server plausibility: the cast reaches about 2.7 m from the camera; the rest is
        /// slack for the server's lagged view of the swinger.</summary>
        internal const float MaxReachFromCameraMetres = 4f;

        /// <summary>Server: at most one relayed mark per sender per this long. Vanilla's own swing
        /// cycle is about 0.78 s (<c>Shovel.cs:64-70</c>).</summary>
        internal const float MinRelayIntervalSeconds = 0.25f;

        /// <summary>The world-impact families a hit may carry (Default, Metal, Wood).</summary>
        internal const int WorldFamilyCount = 3;

        /// <summary>The surface index for "unknown".</summary>
        internal const short UnknownSurface = -1;

        /// <summary>The server's per-sender interval table is cleared before it would hold more
        /// senders than this, so departed clients cannot grow it over a long host session.</summary>
        internal const int MaxTrackedSenders = 64;

        /// <summary>
        /// Vanilla's world-surface test (<c>Shovel.cs:167-172</c>) plus the #122 degenerate guard:
        /// a hit already overlapping at the cast's start reports distance 0, point zero and the
        /// cast's reversed direction as its normal, so it marks nothing.
        /// </summary>
        internal static bool IsWorldCandidate(int layer, bool isTrigger, float distance) =>
            (layer == RoomLayer || layer == CollidersLayer) && !isTrigger && distance > 0f;

        /// <summary>
        /// The #122 camera line-of-sight guard. The line runs from the camera to the hit point; it
        /// is blocked only by a collider other than the hit's own that the line reaches more than
        /// <see cref="LosToleranceMetres"/> before its end. A non-finite distance counts as blocked.
        /// </summary>
        internal static bool IsLineOfSightBlocked(bool linecastHit, bool hitIsTarget, float blockDistance, float lineLength)
        {
            if (!linecastHit || hitIsTarget)
                return false;

            return !(blockDistance >= lineLength - LosToleranceMetres);
        }

        /// <summary>
        /// Vanilla's own creature/player filter (<c>Shovel.cs:184-189</c>): a hit off layers 8 and 11
        /// whose transform carries an <c>IHittable</c>, is not the holder's own transform, and is
        /// not occluded: vanilla's <c>Linecast</c> from the camera to <c>hit.point</c> (any hit on
        /// <c>collidersAndRoomMaskAndDefault</c> occludes) runs only when the point is not zero.
        /// Vanilla calls <c>Hit()</c> on such a hit; its return value is not observable from a
        /// postfix, so passing this filter counts as a creature or player hit.
        /// </summary>
        internal static bool IsVanillaHittable(int layer, bool hasHittable, bool isHolder, bool pointIsZero, bool linecastHit) =>
            layer != RoomLayer && layer != CollidersLayer && hasHittable && !isHolder && (pointIsZero || !linecastHit);

        /// <summary>
        /// The shovel marks the world only when the cast hit no creature or player, as the melee
        /// swing does (<c>if (!hit) ServerHitWorld</c>) and as vanilla plays its surface clip only
        /// when no <c>IHittable</c> hit landed (<c>Shovel.cs:237</c>).
        /// </summary>
        internal static bool ShouldMarkWorld(bool worldHitChosen, bool anyVanillaHittable) =>
            worldHitChosen && !anyVanillaHittable;

        /// <summary>
        /// The nearest candidate that passes <see cref="IsWorldCandidate"/> and is not
        /// <see cref="ShovelHitCandidate.Rejected"/>, or -1. Ties go to the lower index, as
        /// vanilla's stable distance sort (<c>Shovel.cs:163</c>) orders them.
        /// </summary>
        internal static int SelectNearest(ShovelHitCandidate[] candidates, int count)
        {
            if (candidates == null)
                return -1;
            if (count > candidates.Length)
                count = candidates.Length;

            int best = -1;
            float bestDistance = 0f;
            for (int i = 0; i < count; i++)
            {
                ShovelHitCandidate candidate = candidates[i];
                if (candidate.Rejected || !IsWorldCandidate(candidate.Layer, candidate.IsTrigger, candidate.Distance))
                    continue;

                if (best < 0 || candidate.Distance < bestDistance)
                {
                    best = i;
                    bestDistance = candidate.Distance;
                }
            }

            return best;
        }

        /// <summary>A resolved surface index as the wire's short; anything a short cannot hold is
        /// unknown.</summary>
        internal static short ToWireSurface(int surfaceIndex) =>
            surfaceIndex >= UnknownSurface && surfaceIndex <= short.MaxValue ? (short)surfaceIndex : UnknownSurface;

        /// <summary>
        /// The one sanitiser the swinger runs before it draws and publishes, and every receiver runs
        /// after it decodes. False (drop) for a non-finite point. A normal goes through
        /// <see cref="MeleeMarkRules.SanitizeStrike"/> and a zero result becomes straight up; the
        /// strike goes through <see cref="MeleeMarkRules.SanitizeStrike"/>; a surface index outside
        /// [-1, <paramref name="surfaceCount"/>) becomes -1; a family at or above
        /// <see cref="WorldFamilyCount"/> becomes 0. Idempotent, so the swinger's sanitised floats
        /// survive every receiver's pass bit for bit.
        /// </summary>
        internal static bool Sanitize(
            ref float px, ref float py, ref float pz,
            ref float nx, ref float ny, ref float nz,
            ref float sx, ref float sy, ref float sz,
            ref short surfaceIndex, ref byte family, int surfaceCount)
        {
            if (!IsFinite(px) || !IsFinite(py) || !IsFinite(pz))
                return false;

            MeleeMarkRules.SanitizeStrike(ref nx, ref ny, ref nz);
            if (nx == 0f && ny == 0f && nz == 0f)
                ny = 1f;

            MeleeMarkRules.SanitizeStrike(ref sx, ref sy, ref sz);

            if (surfaceIndex < UnknownSurface || surfaceIndex >= surfaceCount)
                surfaceIndex = UnknownSurface;
            if (family >= WorldFamilyCount)
                family = 0;
            return true;
        }

        /// <summary>The server relays a mark to every connected client but the swinger, which drew
        /// it, and itself, which drew it on receipt.</summary>
        internal static bool ShouldRelayTo(ulong target, ulong sender, ulong server) =>
            target != sender && target != server;

        /// <summary>Server plausibility: the point lies within <see cref="MaxReachFromCameraMetres"/>
        /// of the swinger's camera. False for anything non-finite.</summary>
        internal static bool IsWithinReach(float px, float py, float pz, float cx, float cy, float cz)
        {
            double dx = (double)px - cx;
            double dy = (double)py - cy;
            double dz = (double)pz - cz;
            double squared = dx * dx + dy * dy + dz * dz;
            return squared <= (double)MaxReachFromCameraMetres * MaxReachFromCameraMetres;
        }

        /// <summary>Server rate limit: a sender's first mark passes; a later one passes once
        /// <see cref="MinRelayIntervalSeconds"/> have gone since the last one accepted.</summary>
        internal static bool IsIntervalElapsed(bool hasPrevious, float previousSeconds, float nowSeconds) =>
            !hasPrevious || nowSeconds - previousSeconds >= MinRelayIntervalSeconds;

        /// <summary>Server: before it records a sender it has no entry for, the table is cleared
        /// when it already holds <see cref="MaxTrackedSenders"/>. The cost is one extra accepted
        /// mark per sender after a clear.</summary>
        internal static bool ShouldClearSenderTable(bool senderKnown, int trackedSenders) =>
            !senderKnown && trackedSenders >= MaxTrackedSenders;

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
