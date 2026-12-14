using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The bar the host uses for a damage tick and its world probe (#765).</summary>
    internal enum ChainsawCutAxisSource : byte
    {
        /// <summary>The first-person prop's bar, the one the host's own holder sees.</summary>
        FirstPerson,
        /// <summary>The world model's <c>BarBase</c> to <c>BarTip</c>, as the host sees it: for a
        /// remote holder, the saw in their third-person hands.</summary>
        World,
        /// <summary>No bar: the visible FP bar's world length seated along the holder's view (#765).</summary>
        Eye,
        /// <summary>A fresh, validated bar sent by the remote holder's client (#765).</summary>
        OwnerPose,
    }

    /// <summary>The first failing owner-pose gate, evaluated in declaration order (#765).</summary>
    internal enum ChainsawBarPoseVerdict : byte
    {
        Accepted,
        Missing,
        OtherHolder,
        Stale,
        NonFinite,
        Length,
        FarFromEye,
    }

    /// <summary>The first failing gate on the eye and view a remote holder's client sent with its bar
    /// pose (#765 W10-4), evaluated in declaration order
    /// (<see cref="ChainsawCutAxisRules.JudgeBarPoseEye"/>).</summary>
    internal enum ChainsawBarPoseEyeVerdict : byte
    {
        /// <summary>The sent eye and forward decide the ahead-of-eye and occlusion tests.</summary>
        Accepted,
        /// <summary>The bar pose itself was refused, so its eye is never used.</summary>
        BarRefused,
        /// <summary>The host has no usable copy of the holder's camera to measure against.</summary>
        NoHostEye,
        /// <summary>A sent eye or forward coordinate is NaN or infinite.</summary>
        NonFinite,
        /// <summary>The sent forward is not a unit vector within <see cref="ChainsawCutAxisRules.BarPoseForwardLengthTolerance"/>.</summary>
        BadForward,
        /// <summary>The sent eye is over <see cref="ChainsawCutAxisRules.BarPoseEyeToleranceMetres"/>
        /// from the host's copy of the holder's camera.</summary>
        FarFromHostEye,
        /// <summary>The pose's bar base is over <see cref="ChainsawCutAxisRules.BarPoseEyeToleranceMetres"/>
        /// from the sent eye.</summary>
        FarFromBar,
        /// <summary>The sent forward is turned more than 90 degrees from the host's copy.</summary>
        Turned,
        /// <summary>The world blocks the line from the host's copy of the holder's camera to the sent eye.</summary>
        Hidden,
    }

    /// <summary>Unity-free host cut-axis choice and remote owner-pose validation (#765).</summary>
    internal static class ChainsawCutAxisRules
    {
        /// <summary>The owner-to-host pose message carries a weapon id and twelve world floats: bar
        /// base, bar tip, the holder's camera position and its unit forward (#765, W10-4 v2).</summary>
        internal const string BarPoseMessage = "Y4NGZ_Chainsaw_BarPose_v2";
        internal const int BarPosePayloadBytes = 56;
        /// <summary>Pose send cadence, freshness window and geometric tolerances (#765).</summary>
        internal const float BarPoseSendIntervalSeconds = 0.1f, BarPoseFreshSeconds = 0.25f;
        internal const float BarPoseLengthTolerance = 0.10f, BarPoseEyeToleranceMetres = 1.5f;
        /// <summary>The sent forward is the camera's unit forward: its length may be off by this much
        /// (#765 W10-4).</summary>
        internal const float BarPoseForwardLengthTolerance = 0.10f;
        /// <summary>The least cosine between the sent forward and the host's copy: within 90 degrees
        /// (#765 W10-4).</summary>
        internal const float BarPoseEyeMinForwardDot = 0f;
        /// <summary>A host forward with a squared length at or below this is no view (#765 W10-4).</summary>
        private const double MinHostForwardSqr = 1e-8;

        /// <summary>Only a local holder uses the host's FP bar; only a remote holder uses an
        /// accepted owner pose. Both fall back to the world bar, then the eye-seated bar (#765).</summary>
        internal static ChainsawCutAxisSource SelectCutAxisSource(
            bool holderIsLocalPlayer, bool fpBarVerified, bool ownerPoseAccepted, bool worldBarResolved)
        {
            if (holderIsLocalPlayer && fpBarVerified)
                return ChainsawCutAxisSource.FirstPerson;
            if (!holderIsLocalPlayer && ownerPoseAccepted)
                return ChainsawCutAxisSource.OwnerPose;
            return worldBarResolved ? ChainsawCutAxisSource.World : ChainsawCutAxisSource.Eye;
        }

        /// <summary>Minimum forward alignment (cosine) and tip depth along view for a world-model bar
        /// to be accepted as a fallback cut axis (BetterArmory#11). When the first-person or owner bar
        /// is unavailable, an unposed world chainsaw rides sideways across the chest (nearly perpendicular
        /// to the camera, ~0.63–0.66 m depth); rejecting it sends ResolveCutAxis cleanly to the
        /// view-aligned Eye bar instead of cutting empty air to the player's side.</summary>
        internal const float WorldBarMinForwardDot = 0.4f;
        internal const float WorldBarMinTipDepthMetres = 0.85f;

        internal static bool IsWorldBarUsableForCut(
            float eyeX, float eyeY, float eyeZ,
            float fx, float fy, float fz,
            float sx, float sy, float sz,
            float ex, float ey, float ez)
        {
            if (!ChainsawRules.IsFinite(eyeX) || !ChainsawRules.IsFinite(eyeY) || !ChainsawRules.IsFinite(eyeZ)
                || !ChainsawRules.IsFinite(fx) || !ChainsawRules.IsFinite(fy) || !ChainsawRules.IsFinite(fz)
                || !ChainsawRules.IsFinite(sx) || !ChainsawRules.IsFinite(sy) || !ChainsawRules.IsFinite(sz)
                || !ChainsawRules.IsFinite(ex) || !ChainsawRules.IsFinite(ey) || !ChainsawRules.IsFinite(ez))
            {
                return false;
            }

            double fLen = Math.Sqrt((double)fx * fx + (double)fy * fy + (double)fz * fz);
            double bdx = (double)ex - sx, bdy = (double)ey - sy, bdz = (double)ez - sz;
            double bLen = Math.Sqrt(bdx * bdx + bdy * bdy + bdz * bdz);
            if (!(fLen > 1e-6) || !(bLen > 1e-6) || double.IsInfinity(fLen) || double.IsInfinity(bLen))
                return false;

            double nfx = fx / fLen, nfy = fy / fLen, nfz = fz / fLen;
            double dot = (bdx * nfx + bdy * nfy + bdz * nfz) / bLen;
            if (!(dot >= WorldBarMinForwardDot))
                return false;

            double tipDepth = ((double)ex - eyeX) * nfx + ((double)ey - eyeY) * nfy + ((double)ez - eyeZ) * nfz;
            return tipDepth >= WorldBarMinTipDepthMetres;
        }

        /// <summary>The periodic owner-pose send: only a client (never the server) whose local
        /// holder is valid and revving, once the scheduled time is reached; a NaN clock never
        /// sends (#765). The rev-on pre-request send does not pass through this gate.</summary>
        internal static bool ShouldSendBarPose(bool isServer, bool holderIsLocalAndValid, bool revving, float now, float nextSendAt) =>
            !isServer && holderIsLocalAndValid && revving && now >= nextSendAt;

        /// <summary>When the next periodic owner pose is due after a send at <paramref name="now"/> (#765).</summary>
        internal static float NextBarPoseSendAt(float now) => now + BarPoseSendIntervalSeconds;

        /// <summary>A remote pose must belong to this holder, be younger than 0.25 s, finite,
        /// within 10% of the visible FP bar's world length and with its base within 1.5 m of the
        /// host's copy of the holder's eye (#765). Length and eye boundaries are inclusive; gates
        /// run in that order.</summary>
        internal static ChainsawBarPoseVerdict JudgeBarPose(
            bool havePose, bool sameHolder, float ageSeconds,
            float bx, float by, float bz, float tx, float ty, float tz,
            float eyeX, float eyeY, float eyeZ)
        {
            if (!havePose)
                return ChainsawBarPoseVerdict.Missing;
            if (!sameHolder)
                return ChainsawBarPoseVerdict.OtherHolder;
            if (float.IsNaN(ageSeconds) || ageSeconds < 0f || ageSeconds >= BarPoseFreshSeconds)
                return ChainsawBarPoseVerdict.Stale;
            if (!ChainsawRules.IsFinite(bx) || !ChainsawRules.IsFinite(by) || !ChainsawRules.IsFinite(bz)
                || !ChainsawRules.IsFinite(tx) || !ChainsawRules.IsFinite(ty) || !ChainsawRules.IsFinite(tz)
                || !ChainsawRules.IsFinite(eyeX) || !ChainsawRules.IsFinite(eyeY) || !ChainsawRules.IsFinite(eyeZ))
                return ChainsawBarPoseVerdict.NonFinite;

            double dx = (double)tx - bx, dy = (double)ty - by, dz = (double)tz - bz;
            double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            // Float endpoints keep an exactly represented +/-10% boundary inclusive.
            float minimum = ChainsawRules.FpBarWorldLengthMetres * (1f - BarPoseLengthTolerance);
            float maximum = ChainsawRules.FpBarWorldLengthMetres * (1f + BarPoseLengthTolerance);
            if (length < minimum || length > maximum)
                return ChainsawBarPoseVerdict.Length;
            dx = (double)bx - eyeX; dy = (double)by - eyeY; dz = (double)bz - eyeZ;
            if (dx * dx + dy * dy + dz * dz > (double)BarPoseEyeToleranceMetres * BarPoseEyeToleranceMetres)
                return ChainsawBarPoseVerdict.FarFromEye;
            return ChainsawBarPoseVerdict.Accepted;
        }

        /// <summary>
        /// The eye and view a remote holder's client sent with its bar pose (#765 W10-4), judged
        /// against the host's copy of their camera. The first failing gate, in this order: the bar
        /// pose itself refused; no host camera, or a host eye or forward that is non-finite or zero;
        /// a non-finite sent eye or forward; a sent forward whose length is outside
        /// 1 +/- <see cref="BarPoseForwardLengthTolerance"/>; a sent eye more than
        /// <see cref="BarPoseEyeToleranceMetres"/> from the host's eye; a bar base more than that
        /// from the sent eye; a sent forward more than 90 degrees from the host's
        /// (<see cref="BarPoseEyeMinForwardDot"/>); a sent eye the world hides from the host's eye
        /// (<paramref name="visibleFromHostEye"/>, the caller's ray). Length, distance and angle
        /// boundaries are inclusive. Pure and allocation-free.
        /// </summary>
        internal static ChainsawBarPoseEyeVerdict JudgeBarPoseEye(
            ChainsawBarPoseVerdict bar, bool hasHostEye, bool visibleFromHostEye,
            float ex, float ey, float ez, float fx, float fy, float fz,
            float hex, float hey, float hez, float hfx, float hfy, float hfz,
            float bx, float by, float bz)
        {
            if (bar != ChainsawBarPoseVerdict.Accepted)
                return ChainsawBarPoseEyeVerdict.BarRefused;
            double hostForwardSqr = (double)hfx * hfx + (double)hfy * hfy + (double)hfz * hfz;
            if (!hasHostEye
                || !ChainsawRules.IsFinite(hex) || !ChainsawRules.IsFinite(hey) || !ChainsawRules.IsFinite(hez)
                || !ChainsawRules.IsFinite(hfx) || !ChainsawRules.IsFinite(hfy) || !ChainsawRules.IsFinite(hfz)
                || !(hostForwardSqr > MinHostForwardSqr))
                return ChainsawBarPoseEyeVerdict.NoHostEye;
            if (!ChainsawRules.IsFinite(ex) || !ChainsawRules.IsFinite(ey) || !ChainsawRules.IsFinite(ez)
                || !ChainsawRules.IsFinite(fx) || !ChainsawRules.IsFinite(fy) || !ChainsawRules.IsFinite(fz))
                return ChainsawBarPoseEyeVerdict.NonFinite;

            double forwardLength = Math.Sqrt((double)fx * fx + (double)fy * fy + (double)fz * fz);
            // Float endpoints keep an exactly represented +/-10% boundary inclusive.
            float minimum = 1f - BarPoseForwardLengthTolerance;
            float maximum = 1f + BarPoseForwardLengthTolerance;
            if (!(forwardLength >= minimum && forwardLength <= maximum))
                return ChainsawBarPoseEyeVerdict.BadForward;
            double limit = (double)BarPoseEyeToleranceMetres * BarPoseEyeToleranceMetres;
            double dx = (double)ex - hex, dy = (double)ey - hey, dz = (double)ez - hez;
            if (!(dx * dx + dy * dy + dz * dz <= limit))
                return ChainsawBarPoseEyeVerdict.FarFromHostEye;
            dx = (double)bx - ex; dy = (double)by - ey; dz = (double)bz - ez;
            if (!(dx * dx + dy * dy + dz * dz <= limit))
                return ChainsawBarPoseEyeVerdict.FarFromBar;
            double dot = ((double)fx * hfx + (double)fy * hfy + (double)fz * hfz)
                / (forwardLength * Math.Sqrt(hostForwardSqr));
            if (!(dot >= BarPoseEyeMinForwardDot))
                return ChainsawBarPoseEyeVerdict.Turned;
            return visibleFromHostEye ? ChainsawBarPoseEyeVerdict.Accepted : ChainsawBarPoseEyeVerdict.Hidden;
        }

        /// <summary>Whether a cut takes its eye and view from the camera the remote holder's client
        /// sent (#765 W10-4): the sent camera decides the ahead-of-eye and occlusion tests only for an
        /// accepted owner pose (<see cref="ChainsawCutAxisSource.OwnerPose"/>) with an accepted eye
        /// (<see cref="ChainsawBarPoseEyeVerdict.Accepted"/>); every other source, and an owner pose
        /// whose eye is refused, keeps the host's camera.</summary>
        internal static bool UsesOwnerEye(ChainsawCutAxisSource source, ChainsawBarPoseEyeVerdict eye) =>
            source == ChainsawCutAxisSource.OwnerPose && eye == ChainsawBarPoseEyeVerdict.Accepted;

        /// <summary>Owner-pose rejection names are literals, with no tick-path allocation (#765).</summary>
        internal static string BarPoseVerdictLogName(ChainsawBarPoseVerdict verdict)
        {
            switch (verdict)
            {
                case ChainsawBarPoseVerdict.Accepted: return "accepted";
                case ChainsawBarPoseVerdict.Missing: return "missing";
                case ChainsawBarPoseVerdict.OtherHolder: return "other-holder";
                case ChainsawBarPoseVerdict.Stale: return "stale";
                case ChainsawBarPoseVerdict.NonFinite: return "non-finite";
                case ChainsawBarPoseVerdict.Length: return "length";
                case ChainsawBarPoseVerdict.FarFromEye: return "far-from-eye";
                default: return "unknown";
            }
        }

        /// <summary>Owner-eye rejection names are literals, with no tick-path allocation (#765 W10-4).</summary>
        internal static string BarPoseEyeVerdictLogName(ChainsawBarPoseEyeVerdict verdict)
        {
            switch (verdict)
            {
                case ChainsawBarPoseEyeVerdict.Accepted: return "accepted";
                case ChainsawBarPoseEyeVerdict.BarRefused: return "bar-refused";
                case ChainsawBarPoseEyeVerdict.NoHostEye: return "no-host-eye";
                case ChainsawBarPoseEyeVerdict.NonFinite: return "non-finite";
                case ChainsawBarPoseEyeVerdict.BadForward: return "bad-forward";
                case ChainsawBarPoseEyeVerdict.FarFromHostEye: return "far-from-host-eye";
                case ChainsawBarPoseEyeVerdict.FarFromBar: return "far-from-bar";
                case ChainsawBarPoseEyeVerdict.Turned: return "turned";
                case ChainsawBarPoseEyeVerdict.Hidden: return "hidden";
                default: return "unknown";
            }
        }

        /// <summary>Literal axis log names; an eye fallback without a camera is body (#765).</summary>
        internal static string LogName(ChainsawCutAxisSource source, bool bodyView)
        {
            switch (source)
            {
                case ChainsawCutAxisSource.FirstPerson:
                    return "fp";
                case ChainsawCutAxisSource.World:
                    return "world";
                case ChainsawCutAxisSource.OwnerPose:
                    return "owner";
                default:
                    return bodyView ? "body" : "eye";
            }
        }
    }
}
