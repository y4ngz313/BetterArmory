using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One melee swing weapon's tuning (#675). Null on every weapon whose fire mode is not
    /// <c>WeaponFireMode.MeleeSwing</c>. The presentation timings come from the weapon's asset
    /// report; the combat numbers bind keys in its config section (<c>ArmoryContentConfig</c>), and
    /// <see cref="MeleeSwingRules.ClampProfile"/> runs on the catalog default and again after the
    /// config is applied. The server's copy decides cadence and every hit; a client's copy only
    /// gates its own presses and times its presentation. Primitives only: the verification
    /// projects compile this file without Unity.
    /// </summary>
    internal sealed class MeleeSwingProfile
    {
        /// <summary>Length of the whole first- and third-person swing clip, seconds (the asset
        /// report's <c>swingClipSeconds</c>). A remote swing state older than this is stale.</summary>
        public float SwingClipSeconds;

        /// <summary>Seconds from the swing's start to its hit frame (the asset report's
        /// <c>contactSeconds</c>): the server sweeps once, this long after it accepts the swing.</summary>
        public float ContactSeconds;

        /// <summary>Shortest time between two swing starts, seconds (config).</summary>
        public float CadenceSeconds;

        /// <summary>Length of the hit sweep from the holder's eyes along the view, metres (config).</summary>
        public float ReachMetres;

        /// <summary>Radius of the hit sweep, metres (config).</summary>
        public float RadiusMetres;

        /// <summary>Enemy damage per hit in shovel blows (a shovel hit is 1), in steps of 0.5
        /// (config). Half units carry over between hits: 0.5 lands one damage every second hit.</summary>
        public float EnemyForce;

        /// <summary>Health taken from another player per hit; 0 never hurts players (config).</summary>
        public int PlayerDamage;

        /// <summary>0 plays one swing clip; 2 alternates the A and B clips.</summary>
        public int AlternateClips;

        /// <summary>The hitID passed to <c>EnemyAI.HitEnemy</c>; 1 is vanilla's shovel.</summary>
        public int HitId = 1;

        /// <summary>The swing's first- and third-person trigger names. "A" or "B" is appended
        /// when <see cref="AlternateClips"/> is 2 (<see cref="MeleeSwingRules.ResolveTrigger"/>).</summary>
        public string FpSwingTrigger, TpSwingTrigger;

        /// <summary>The weapon's hit volume (#722 W7-S), built in at 1 (#820): scales the
        /// creature/player hit clip and the world hit clip, the latter on top of the built-in impact
        /// volume. The swing clip keeps full volume.</summary>
        public float HitAudioVolume = 1f;

        /// <summary>What this weapon's world hit leaves behind (#722): <c>Melee</c> a burst and a
        /// clip only, the other melee kinds also a directional mark of that shape. A blade swing
        /// never leaves a bullet hole, so <c>Shot</c> is not a valid value here.</summary>
        public WeaponWorldContactKind WorldContactKind = WeaponWorldContactKind.Melee;
    }

    /// <summary>The server's answer to one swing request (#675).</summary>
    internal enum MeleeSwingVerdict : byte
    {
        Accepted,
        /// <summary>The sender does not hold this weapon.</summary>
        NotHolder,
        /// <summary>The holder cannot swing now (dead, pocketed, not the item in hand).</summary>
        HolderInvalid,
        /// <summary>The request's eye or view direction is not finite, not a unit vector, or the
        /// eye is too far from where the server sees the holder's.</summary>
        BadAim,
        /// <summary>The previous swing's hit has not landed yet.</summary>
        Busy,
        /// <summary>Too soon after the last accepted swing.</summary>
        Cadence,
    }

    /// <summary>Why a pending swing is dropped outside a request (#675). The round boundaries,
    /// a disconnect and a despawn also forget the cadence and the enemy-force carry
    /// (<see cref="MeleeSwingRules.Cancel"/>); the rest keep the cadence, so dropping the weapon
    /// and grabbing it again cannot skip it.</summary>
    internal enum MeleeCancelReason : byte
    {
        Drop,
        Pocket,
        Death,
        Despawn,
        HolderInvalid,
        HolderChanged,
        RoundReset,
        ShipLeave,
        Disconnect,
    }

    /// <summary>What one swing hit, as carried on the Hit message (#675). Values are wire bytes.</summary>
    internal enum MeleeHitKind : byte
    {
        None = 0,
        Enemy = 1,
        Player = 2,
        World = 3,
    }

    /// <summary>A position or direction without Unity (#675), for the aim check.</summary>
    internal readonly struct MeleeVec3
    {
        public readonly float X, Y, Z;

        public MeleeVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        /// <summary>Length, in double so a finite vector cannot overflow on the way.</summary>
        public float Magnitude => (float)Math.Sqrt((double)X * X + (double)Y * Y + (double)Z * Z);

        /// <summary>No component is NaN or infinite.</summary>
        public bool IsFinite =>
            MeleeSwingRules.IsFinite(X) && MeleeSwingRules.IsFinite(Y) && MeleeSwingRules.IsFinite(Z);

        public static float Distance(MeleeVec3 a, MeleeVec3 b)
        {
            double dx = (double)a.X - b.X;
            double dy = (double)a.Y - b.Y;
            double dz = (double)a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    /// <summary>One weapon's swing state on the server (#675): the cadence and the one pending
    /// hit. Never sent or saved; a late joiner has nothing to restore.</summary>
    internal sealed class MeleeSwingServerState
    {
        /// <summary>A swing has been accepted since creation or the last round-boundary cancel,
        /// so <see cref="LastAcceptedStart"/> gates the cadence.</summary>
        public bool HasAccepted;
        /// <summary>Server <c>Time.time</c> of the last accepted swing.</summary>
        public float LastAcceptedStart;
        /// <summary>An accepted swing's hit has not landed or been cancelled yet.</summary>
        public bool HitPending;
        /// <summary>Server <c>Time.time</c> at which the pending hit lands.</summary>
        public float PendingHitAt;
        public ushort PendingSerial;
        public byte PendingVariant;
        /// <summary>The <c>actualClientId</c> that swung; a different holder at the contact frame
        /// cancels the hit.</summary>
        public ulong PendingHolderClientId;
        /// <summary>The fraction of a shovel blow owed from earlier hits
        /// (<see cref="MeleeSwingRules.ConsumeEnemyForce"/>).</summary>
        public float EnemyForceCarry;
    }

    /// <summary>The holder's own client-side swing state (#675): it gates presses and numbers
    /// requests.</summary>
    internal sealed class MeleeSwingOwnerState
    {
        public bool HasStarted;
        /// <summary>Local <c>Time.time</c> of the last started swing.</summary>
        public float LastLocalStart;
        /// <summary>The serial the next swing request carries (wraps).</summary>
        public ushort NextSerial;
        /// <summary>The clip the next swing plays (<see cref="MeleeSwingRules.VariantA"/> or
        /// <see cref="MeleeSwingRules.VariantB"/>).</summary>
        public byte NextVariant;
    }

    /// <summary>One collider the server's hit sweep found (#675), reduced to what target selection
    /// needs.</summary>
    internal struct MeleeCandidate
    {
        public MeleeHitKind Kind;
        /// <summary>Metres along the sweep.</summary>
        public float Distance;
        /// <summary>Identifies the target (an enemy's instance id), so several colliders of one
        /// target are recognised as one.</summary>
        public int TargetKey;
        /// <summary>A live, hittable target (alive, controlled, not in an enemy's animation).</summary>
        public bool Eligible;
        /// <summary>Something solid lies between the eye and the target.</summary>
        public bool Occluded;
        /// <summary>The player swinging: never hit by their own swing.</summary>
        public bool IsHolder;
    }

    /// <summary>The swing's targets as indices into the candidate list (#675); -1 is none.</summary>
    internal struct MeleeSelection
    {
        public int EnemyIndex;
        public int PlayerIndex;
    }

    /// <summary>
    /// The melee swing's rules (#675): config clamps, request validation, the server's cadence and
    /// pending hit, the owner's press gate, clip alternation, the enemy-force carry, target
    /// selection and the wire sanitiser. Pure C# (no Unity, Netcode or game types), so a console
    /// project can link and exercise it. The host is the authority: the owner predicts only its
    /// own presentation, and the server's state decides every hit.
    /// </summary>
    internal static class MeleeSwingRules
    {
        /// <summary>Owner to server: one swing request.</summary>
        internal const string SwingMessage = "Y4NGZ_Melee_Swing_v1";
        /// <summary>Server to all: an accepted swing, for remote presentation.</summary>
        internal const string SwingStateMessage = "Y4NGZ_Melee_SwingState_v1";
        /// <summary>Server to all: what a swing hit, for impact effects. v2 (#722) adds the strike
        /// direction; a new host sends only this.</summary>
        internal const string HitMessage = "Y4NGZ_Melee_Hit_v2";
        /// <summary>The v1 Hit, without the strike: decoded only, so an old host's hits still draw,
        /// a world hit as its burst and clip with no mark (<see cref="HitDrawKind"/>). Never sent.</summary>
        internal const string HitMessageV1 = "Y4NGZ_Melee_Hit_v1";

        /// <summary>
        /// What one World hit draws (#722): the host's own hit and a v2 Hit the weapon's
        /// <paramref name="profileKind"/> (its mark, oriented by the strike); an old host's v1 Hit
        /// the plain <see cref="WeaponWorldContactKind.Melee"/> kind, the burst and the surface clip
        /// with no mark, as that host and its own players drew it, and as the chainsaw's v1
        /// WorldContact does.
        /// </summary>
        internal static WeaponWorldContactKind HitDrawKind(bool isV2, WeaponWorldContactKind profileKind) =>
            isV2 ? profileKind : WeaponWorldContactKind.Melee;

        /// <summary>Swing: ulong weaponId, ushort serial, byte variant, float eye.xyz, float forward.xyz.</summary>
        internal const int SwingPayloadBytes = 35;
        /// <summary>SwingState: ulong weaponId, ulong holderActualClientId, ushort serial, byte variant,
        /// float acceptedServerTime.</summary>
        internal const int SwingStatePayloadBytes = 23;
        /// <summary>Hit v2: the v1 fields in the v1 order, then float strike.xyz (the world direction
        /// the weapon travelled, zero for none; #722).</summary>
        internal const int HitPayloadBytes = 58;
        /// <summary>Hit v1: ulong weaponId, ushort serial, byte kind, ulong targetId, float point.xyz,
        /// float normal.xyz, short surfaceIndex, byte family.</summary>
        internal const int HitPayloadBytesV1 = 46;

        internal const byte VariantA = 0, VariantB = 1;

        /// <summary>The server accepts a start at or after last + EffectiveCadence - min(this,
        /// 0.25 * EffectiveCadence), so network jitter between two presses the owner timed exactly
        /// is not refused.</summary>
        internal const float CadenceToleranceSeconds = 0.1f;
        /// <summary>Largest gap between the request's eye and the server's view of the holder's eye.</summary>
        internal const float AimOriginToleranceMetres = 3f;
        /// <summary>AI noise per hit: vanilla <c>Shovel</c>'s range and loudness.</summary>
        internal const float NoiseRange = 17f, NoiseLoudness = 0.8f;
        /// <summary>Slack either side of a swing state's age before it is stale.</summary>
        internal const float StaleSlackSeconds = 0.25f;
        internal const int MaxEnemiesPerSwing = 1, MaxPlayersPerSwing = 1;
        /// <summary>The hit sweep's layer mask, the Lethal Hands punch's and the shovel family's.</summary>
        internal const int WorldMaskFists = 11012424;

        /// <summary>The cadence never lets a swing start before the previous hit can land.</summary>
        private const float ContactCadenceMarginSeconds = 0.05f;
        /// <summary>A swing counts as a unit view direction within this of length 1.</summary>
        private const float MinForwardLength = 0.9f, MaxForwardLength = 1.1f;
        /// <summary>Absorbs float error so 0.5 + 0.5 lands a whole blow.</summary>
        private const double ForceCarryEpsilon = 1e-4;

        // Config ranges, enforced by ClampProfile and the matching AcceptableValueRange keys.
        internal const float MinCadenceSeconds = 0.2f, MaxCadenceSeconds = 10f;
        internal const float MinReachMetres = 0.5f, MaxReachMetres = 4f;
        internal const float MinRadiusMetres = 0.05f, MaxRadiusMetres = 1.5f;
        internal const float MinEnemyForce = 0f, MaxEnemyForce = 20f;
        internal const int MinPlayerDamage = 0, MaxPlayerDamage = 100;
        internal const float MinContactSeconds = 0.05f, MaxContactSeconds = 3f;
        internal const float MinHitAudioVolume = 0f, MaxHitAudioVolume = 2f, DefaultHitAudioVolume = 1f;

        /// <summary>max(<see cref="MeleeSwingProfile.CadenceSeconds"/>, contact + 0.05 s).</summary>
        internal static float EffectiveCadence(MeleeSwingProfile p) =>
            Math.Max(p.CadenceSeconds, p.ContactSeconds + ContactCadenceMarginSeconds);

        /// <summary>
        /// Clamps a profile in place: cadence [0.2, 10], reach [0.5, 4], radius [0.05, 1.5], enemy
        /// force [0, 20] rounded to the nearest 0.5, player damage [0, 100], contact [0.05, 3], the
        /// clip at least the contact (a non-finite clip becomes the contact), hit audio volume
        /// [0, 2] (a non-finite volume becomes the default 1, never silence), alternate clips 2 or
        /// 0, null names empty, a world contact kind outside the melee kinds (a shot, or no member
        /// at all) the plain melee kind. NaN otherwise takes the range's minimum. A null profile is
        /// left alone.
        /// </summary>
        internal static void ClampProfile(MeleeSwingProfile p)
        {
            if (p == null)
                return;

            p.CadenceSeconds = Clamp(p.CadenceSeconds, MinCadenceSeconds, MaxCadenceSeconds);
            p.ReachMetres = Clamp(p.ReachMetres, MinReachMetres, MaxReachMetres);
            p.RadiusMetres = Clamp(p.RadiusMetres, MinRadiusMetres, MaxRadiusMetres);
            p.EnemyForce = RoundToHalf(Clamp(p.EnemyForce, MinEnemyForce, MaxEnemyForce));
            p.PlayerDamage = p.PlayerDamage < MinPlayerDamage
                ? MinPlayerDamage
                : (p.PlayerDamage > MaxPlayerDamage ? MaxPlayerDamage : p.PlayerDamage);
            p.ContactSeconds = Clamp(p.ContactSeconds, MinContactSeconds, MaxContactSeconds);
            if (!IsFinite(p.SwingClipSeconds) || p.SwingClipSeconds < p.ContactSeconds)
                p.SwingClipSeconds = p.ContactSeconds;
            p.HitAudioVolume = IsFinite(p.HitAudioVolume)
                ? Clamp(p.HitAudioVolume, MinHitAudioVolume, MaxHitAudioVolume)
                : DefaultHitAudioVolume;
            p.AlternateClips = p.AlternateClips >= 2 ? 2 : 0;
            p.FpSwingTrigger = p.FpSwingTrigger ?? string.Empty;
            p.TpSwingTrigger = p.TpSwingTrigger ?? string.Empty;
            if (p.WorldContactKind < WeaponWorldContactKind.Melee || p.WorldContactKind > WeaponWorldContactKind.MeleeBlunt)
                p.WorldContactKind = WeaponWorldContactKind.Melee;
        }

        /// <summary>The value rounded to the nearest 0.5 (halves away from zero).</summary>
        internal static float RoundToHalf(float value) =>
            (float)(Math.Round(value * 2.0, MidpointRounding.AwayFromZero) / 2.0);

        /// <summary>
        /// The request's aim is usable: every component finite, <paramref name="forward"/> of length
        /// 0.9 to 1.1, and <paramref name="eye"/> within <see cref="AimOriginToleranceMetres"/> of
        /// <paramref name="serverEye"/>, where the server sees the holder's eye.
        /// </summary>
        internal static bool ValidateAim(MeleeVec3 eye, MeleeVec3 forward, MeleeVec3 serverEye)
        {
            if (!eye.IsFinite || !forward.IsFinite || !serverEye.IsFinite)
                return false;

            float length = forward.Magnitude;
            if (!(length >= MinForwardLength) || !(length <= MaxForwardLength))
                return false;

            return MeleeVec3.Distance(eye, serverEye) <= AimOriginToleranceMetres;
        }

        /// <summary>
        /// The server's verdict on one swing request; the first failing check names it: not the
        /// holder, holder invalid, bad aim, a hit still pending, then the cadence (with
        /// <see cref="CadenceToleranceSeconds"/>, at most a quarter of the cadence).
        /// </summary>
        internal static MeleeSwingVerdict EvaluateRequest(
            MeleeSwingServerState s, MeleeSwingProfile p, float now, bool senderIsHolder, bool holderValid, bool aimValid)
        {
            if (!senderIsHolder)
                return MeleeSwingVerdict.NotHolder;
            if (!holderValid)
                return MeleeSwingVerdict.HolderInvalid;
            if (!aimValid)
                return MeleeSwingVerdict.BadAim;
            if (s.HitPending)
                return MeleeSwingVerdict.Busy;

            if (s.HasAccepted)
            {
                float cadence = EffectiveCadence(p);
                float tolerance = Math.Min(CadenceToleranceSeconds, 0.25f * cadence);
                if (now - s.LastAcceptedStart < cadence - tolerance)
                    return MeleeSwingVerdict.Cadence;
            }

            return MeleeSwingVerdict.Accepted;
        }

        /// <summary>Records an accepted swing: the cadence restarts at <paramref name="now"/> and its
        /// hit lands <see cref="MeleeSwingProfile.ContactSeconds"/> later.</summary>
        internal static void Accept(
            MeleeSwingServerState s, MeleeSwingProfile p, float now, ushort serial, byte variant, ulong holderClientId)
        {
            s.HasAccepted = true;
            s.LastAcceptedStart = now;
            s.HitPending = true;
            s.PendingHitAt = now + p.ContactSeconds;
            s.PendingSerial = serial;
            s.PendingVariant = SanitizeVariant(variant, p.AlternateClips);
            s.PendingHolderClientId = holderClientId;
        }

        /// <summary>The pending hit's contact frame has come.</summary>
        internal static bool IsHitDue(MeleeSwingServerState s, float now) =>
            s.HitPending && now >= s.PendingHitAt;

        /// <summary>The pending hit has been swept; the next request may be accepted.</summary>
        internal static void CompleteHit(MeleeSwingServerState s) =>
            s.HitPending = false;

        /// <summary>
        /// Drops the pending hit. True only when a hit was pending. A round boundary, a disconnect
        /// or a despawn also forgets the cadence and the enemy-force carry; a drop, pocket, death or
        /// holder change keeps the cadence, so dropping the weapon and grabbing it again cannot
        /// skip it.
        /// </summary>
        internal static bool Cancel(MeleeSwingServerState s, MeleeCancelReason r)
        {
            bool cancelled = s.HitPending;
            s.HitPending = false;
            switch (r)
            {
                case MeleeCancelReason.RoundReset:
                case MeleeCancelReason.ShipLeave:
                case MeleeCancelReason.Disconnect:
                case MeleeCancelReason.Despawn:
                    s.HasAccepted = false;
                    s.EnemyForceCarry = 0f;
                    break;
            }

            return cancelled;
        }

        /// <summary>
        /// The owner's press gate. False, and nothing changes, inside
        /// <see cref="EffectiveCadence"/> of the last local start (no tolerance: the server's
        /// tolerance absorbs the jitter). Otherwise the swing starts: the serial is the next one
        /// (wrapping) and the variant the next clip, which then alternates when the weapon has two.
        /// </summary>
        internal static bool OwnerTryStart(
            MeleeSwingOwnerState o, MeleeSwingProfile p, float now, out ushort serial, out byte variant)
        {
            if (o.HasStarted && now - o.LastLocalStart < EffectiveCadence(p))
            {
                serial = 0;
                variant = VariantA;
                return false;
            }

            serial = o.NextSerial;
            unchecked
            {
                o.NextSerial++;
            }
            variant = SanitizeVariant(o.NextVariant, p.AlternateClips);
            o.NextVariant = NextVariantAfter(variant, p.AlternateClips);
            o.HasStarted = true;
            o.LastLocalStart = now;
            return true;
        }

        /// <summary>A round reset: the next press starts at once, on the A clip. The serial keeps
        /// counting so a late message from the old round can never match a new swing.</summary>
        internal static void OwnerReset(MeleeSwingOwnerState o)
        {
            o.HasStarted = false;
            o.NextVariant = VariantA;
        }

        /// <summary>An equip: the next swing opens on the A clip (SwingL). The cadence gate and the
        /// serial carry over, so a pocket and re-equip can never skip the cadence or reuse a
        /// serial.</summary>
        internal static void OwnerEquipped(MeleeSwingOwnerState o)
        {
            o.NextVariant = VariantA;
        }

        /// <summary>A received or stored variant: its low bit on an alternating weapon, else A.</summary>
        internal static byte SanitizeVariant(byte v, int alternateClips) =>
            alternateClips >= 2 ? (byte)(v & 1) : VariantA;

        /// <summary>The clip after <paramref name="v"/>: the other one on an alternating weapon, else A.</summary>
        internal static byte NextVariantAfter(byte v, int alternateClips) =>
            alternateClips >= 2 ? (v == VariantA ? VariantB : VariantA) : VariantA;

        /// <summary>The trigger a swing fires: empty for an empty base, the base plus "A" or "B" on
        /// an alternating weapon, else the base itself.</summary>
        internal static string ResolveTrigger(string baseTrigger, int alternateClips, byte variant)
        {
            if (string.IsNullOrEmpty(baseTrigger))
                return string.Empty;
            if (alternateClips >= 2)
                return baseTrigger + (variant == VariantB ? "B" : "A");
            return baseTrigger;
        }

        /// <summary>
        /// Whole shovel blows this hit deals: <paramref name="force"/> is added to the carry, the
        /// whole part is dealt and the fraction kept, so 0.5 deals 0, 1, 0, 1 and 2 deals 2, 2.
        /// A non-finite or non-positive force deals 0 and leaves the carry alone.
        /// </summary>
        internal static int ConsumeEnemyForce(MeleeSwingServerState s, float force) =>
            ConsumeCarry(ref s.EnemyForceCarry, force);

        /// <summary>
        /// The carry formula behind <see cref="ConsumeEnemyForce"/> and the per-creature firearm
        /// carry (<see cref="EnemyForceCarry{TKey}"/>): <paramref name="force"/> is added to
        /// <paramref name="carry"/>, the whole part is returned and the fraction kept. A non-finite
        /// or non-positive force returns 0 and leaves the carry alone.
        /// </summary>
        internal static int ConsumeCarry(ref float carry, float force)
        {
            if (!(force > 0f) || !IsFinite(force))
                return 0;

            double sum = (double)carry + force;
            double whole = Math.Floor(sum + ForceCarryEpsilon);
            carry = (float)(sum - whole);
            return (int)whole;
        }

        /// <summary>
        /// The swing's targets: the nearest eligible, unoccluded enemy that is not the holder, and
        /// the nearest such player when <paramref name="playersEnabled"/>. Equal distances keep the
        /// earlier candidate (a stable ascending sort's first). World and None candidates, and a
        /// NaN distance, are never selected. Allocates nothing.
        /// </summary>
        internal static MeleeSelection SelectTargets(IReadOnlyList<MeleeCandidate> c, bool playersEnabled)
        {
            var selection = new MeleeSelection { EnemyIndex = -1, PlayerIndex = -1 };
            if (c == null)
                return selection;

            float enemyDistance = 0f;
            float playerDistance = 0f;
            for (int i = 0; i < c.Count; i++)
            {
                MeleeCandidate candidate = c[i];
                if (!candidate.Eligible || candidate.Occluded || candidate.IsHolder || float.IsNaN(candidate.Distance))
                    continue;

                if (candidate.Kind == MeleeHitKind.Enemy)
                {
                    if (selection.EnemyIndex < 0 || candidate.Distance < enemyDistance)
                    {
                        selection.EnemyIndex = i;
                        enemyDistance = candidate.Distance;
                    }
                }
                else if (candidate.Kind == MeleeHitKind.Player && playersEnabled)
                {
                    if (selection.PlayerIndex < 0 || candidate.Distance < playerDistance)
                    {
                        selection.PlayerIndex = i;
                        playerDistance = candidate.Distance;
                    }
                }
            }

            return selection;
        }

        /// <summary>A swing state is worth presenting while its age on the server clock lies within
        /// [-<see cref="StaleSlackSeconds"/>, clip + <see cref="StaleSlackSeconds"/>].</summary>
        internal static bool IsFreshSwingState(float acceptedServerTime, float localServerTime, float swingClipSeconds)
        {
            float age = localServerTime - acceptedServerTime;
            return age >= -StaleSlackSeconds && age <= swingClipSeconds + StaleSlackSeconds;
        }

        /// <summary>A normal whose length is within this of 1 is already unit and is left as it is,
        /// so <see cref="SanitizeHit"/> run twice gives the bits it gave once (#722): the server
        /// sanitises its own hit before publishing, and every receiver sanitises it again. Exactly
        /// <c>MeleeMarkRules.UnitTolerance</c> (the float 1e-6f widened to double, as
        /// <c>SanitizeStrike</c> compares it), written out rather than referenced because some
        /// projects that link this file do not link that one.</summary>
        private const double UnitNormalTolerance = 1e-6f;

        /// <summary>
        /// The Hit reader's sanitiser, which the server also runs on its own hit before drawing and
        /// publishing it (#722). False (drop the message) when the kind is not Enemy, Player or
        /// World, or the point is not finite. Otherwise a non-finite or zero normal becomes
        /// straight up, a unit one (within <see cref="UnitNormalTolerance"/>) is kept bit for bit
        /// and any other is normalised, a surface index outside
        /// [-1, <paramref name="surfaceCount"/>) becomes -1 (unknown), and a family at or above
        /// <paramref name="familyCount"/> becomes 0 (default). Idempotent.
        /// </summary>
        internal static bool SanitizeHit(
            ref MeleeHitKind kind,
            ref float px, ref float py, ref float pz,
            ref float nx, ref float ny, ref float nz,
            ref short surfaceIndex, ref byte family,
            int surfaceCount, int familyCount)
        {
            if (kind != MeleeHitKind.Enemy && kind != MeleeHitKind.Player && kind != MeleeHitKind.World)
                return false;
            if (!IsFinite(px) || !IsFinite(py) || !IsFinite(pz))
                return false;

            // In double: a finite float squared cannot overflow it, so any finite normal keeps its
            // direction.
            double length = IsFinite(nx) && IsFinite(ny) && IsFinite(nz)
                ? Math.Sqrt((double)nx * nx + (double)ny * ny + (double)nz * nz)
                : 0.0;
            if (length > 1e-6)
            {
                if (Math.Abs(length - 1.0) > UnitNormalTolerance)
                {
                    nx = (float)(nx / length);
                    ny = (float)(ny / length);
                    nz = (float)(nz / length);
                }
            }
            else
            {
                nx = 0f;
                ny = 1f;
                nz = 0f;
            }

            if (surfaceIndex < -1 || surfaceIndex >= surfaceCount)
                surfaceIndex = -1;
            if (family >= familyCount)
                family = 0;
            return true;
        }

        /// <summary>Neither NaN nor infinite.</summary>
        internal static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>[min, max], with NaN taking min.</summary>
        private static float Clamp(float value, float min, float max)
        {
            if (!(value >= min))
                return min;
            return value > max ? max : value;
        }
    }
}
