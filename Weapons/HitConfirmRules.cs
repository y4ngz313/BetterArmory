using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Wire byte for the weapon class that landed the hit (#675 W8-K).</summary>
    internal enum HitConfirmKind : byte
    {
        Melee = 1,
        Chainsaw = 2,
        Fire = 3,
        Gun = 4,
    }

    /// <summary>What the host does with one hit it resolved: nothing, pulse its own marker, or
    /// message the attacker's client.</summary>
    internal enum HitConfirmRoute : byte
    {
        Skip = 0,
        PulseLocal = 1,
        SendToAttacker = 2,
    }

    /// <summary>One host-resolved hit, reduced to what <see cref="HitConfirmRules.Decide"/> needs.</summary>
    internal struct HitConfirmContext
    {
        /// <summary><c>NetworkManager.Singleton.IsServer</c> on the deciding machine.</summary>
        public bool IsServer;
        /// <summary><c>NetworkManager.LocalClientId</c>: the host's own id.</summary>
        public ulong LocalClientId;
        /// <summary>The attacking <c>PlayerControllerB</c> is not null.</summary>
        public bool AttackerKnown;
        /// <summary><c>attacker.isPlayerControlled</c>.</summary>
        public bool AttackerControlled;
        /// <summary><c>attacker.isPlayerDead</c>.</summary>
        public bool AttackerDead;
        /// <summary>The attacker is the host's local player controller.</summary>
        public bool AttackerIsLocalPlayer;
        /// <summary><c>attacker.actualClientId</c>.</summary>
        public ulong AttackerClientId;
        /// <summary><c>NetworkManager.ConnectedClients.ContainsKey(AttackerClientId)</c>.</summary>
        public bool AttackerConnected;
        /// <summary>The force passed to <c>EnemyAI.HitEnemy</c> / <c>IHittable.Hit</c>.</summary>
        public int Force;
        /// <summary>True only at the ballistic pellet site: a host shooter was already pulsed by the
        /// <c>HitEnemyOnLocalClient</c> postfix (<c>ArmoryCombatReticlePatch</c>).</summary>
        public bool LocalPulsedByVanillaHook;
    }

    /// <summary>The route for one hit; <see cref="TargetClientId"/> is meaningful only when the route
    /// is not <see cref="HitConfirmRoute.Skip"/>.</summary>
    internal struct HitConfirmDecision
    {
        public HitConfirmRoute Route;
        public ulong TargetClientId;
    }

    /// <summary>
    /// The pure rules of the host-to-attacker hit confirm (#675 W8-K), Unity-free so a
    /// <c>verification/*Checks</c> project compiles this file as it is. Melee, chainsaw and fire hits,
    /// and a remote shooter's pellets, are resolved on the host with <c>EnemyAI.HitEnemy</c> and never
    /// reach the attacker's <c>HitEnemyOnLocalClient</c> postfix, the only other hit-marker trigger.
    /// The host decides here whether to pulse its own marker or to message the attacker's client
    /// (<c>HitConfirmNet</c>), and the receiver gates the pulse with <see cref="ShouldPulseOnReceive"/>.
    /// </summary>
    internal static class HitConfirmRules
    {
        /// <summary>Server to the attacker's own client only.</summary>
        internal const string Message = "Y4NGZ_HitConfirm_v1";

        /// <summary>byte kind, int force.</summary>
        internal const int PayloadBytes = 5;

        /// <summary>At most one confirm per attacker per this many seconds. Equals
        /// <c>CombatReticleHud.HitPulseDuration</c> (<c>Feedback/CombatReticleHud.cs:12</c>, 0.16 s): the
        /// HUD restarts its pulse on every call, so faster confirms would only hold the marker lit.</summary>
        internal const float MinIntervalSeconds = 0.16f;

        private static readonly HitConfirmDecision SkipDecision = default;

        /// <summary>A <see cref="HitConfirmKind"/> this build knows: 1..4.</summary>
        internal static bool IsKnownKind(byte kind) =>
            kind >= (byte)HitConfirmKind.Melee && kind <= (byte)HitConfirmKind.Gun;

        /// <summary>A known kind and a positive force.</summary>
        internal static bool IsValidPayload(byte kind, int force) => IsKnownKind(kind) && force > 0;

        /// <summary>
        /// Decision order: not the server, an unknown, uncontrolled or dead attacker, or a force of 0
        /// or less skips. The host's own local player pulses locally (target
        /// <see cref="HitConfirmContext.LocalClientId"/>) unless the vanilla hook already pulsed it.
        /// An attacker that is not the local player yet carries the host's id is inconsistent and
        /// skips, as does one that is not connected; anyone else is sent the confirm (target
        /// <see cref="HitConfirmContext.AttackerClientId"/>). Only a non-skip route consults
        /// <paramref name="debounce"/>, keyed by the target id; a refused consume skips. A skip never
        /// consumes the debounce. A null <paramref name="debounce"/> applies no rate limit.
        /// </summary>
        internal static HitConfirmDecision Decide(in HitConfirmContext context, HitConfirmDebounce debounce, float now)
        {
            HitConfirmDecision decision = Route(in context);
            if (decision.Route == HitConfirmRoute.Skip)
                return decision;
            if (debounce != null && !debounce.TryConsume(decision.TargetClientId, now))
                return SkipDecision;
            return decision;
        }

        /// <summary>
        /// Receiver gate: true only when the sender is the server, this machine is not the server (the
        /// host never receives its own confirm), the payload is valid and combat feedback is enabled.
        /// </summary>
        internal static bool ShouldPulseOnReceive(
            bool senderIsServer, bool localIsServer, bool payloadValid, bool combatFeedbackEnabled) =>
            senderIsServer && !localIsServer && payloadValid && combatFeedbackEnabled;

        private static HitConfirmDecision Route(in HitConfirmContext context)
        {
            if (!context.IsServer)
                return SkipDecision;
            if (!context.AttackerKnown || !context.AttackerControlled || context.AttackerDead)
                return SkipDecision;
            if (context.Force <= 0)
                return SkipDecision;

            if (context.AttackerIsLocalPlayer)
            {
                return context.LocalPulsedByVanillaHook
                    ? SkipDecision
                    : new HitConfirmDecision { Route = HitConfirmRoute.PulseLocal, TargetClientId = context.LocalClientId };
            }

            if (context.AttackerClientId == context.LocalClientId || !context.AttackerConnected)
                return SkipDecision;

            return new HitConfirmDecision { Route = HitConfirmRoute.SendToAttacker, TargetClientId = context.AttackerClientId };
        }
    }

    /// <summary>
    /// Per-attacker host-side rate limit: at most one confirm per minimum interval per attacker
    /// client id. Transient: the owner clears it on disconnect. An entry is allocated once per id;
    /// a consume on a known id allocates nothing.
    /// </summary>
    internal sealed class HitConfirmDebounce
    {
        private readonly Dictionary<ulong, float> _lastConsumedAt = new Dictionary<ulong, float>();
        private readonly float _minIntervalSeconds;

        internal HitConfirmDebounce(float minIntervalSeconds)
        {
            _minIntervalSeconds = minIntervalSeconds;
        }

        /// <summary>
        /// True, recording <paramref name="now"/>, when the id has no entry, when
        /// <paramref name="now"/> is at least the minimum interval after the recorded time, or when
        /// <paramref name="now"/> is before it (the clock went back). False otherwise, leaving the
        /// recorded time unchanged. A recorded NaN or infinity counts as no entry, so a bad clock
        /// reading cannot lock an attacker out.
        /// </summary>
        internal bool TryConsume(ulong attackerClientId, float now)
        {
            if (_lastConsumedAt.TryGetValue(attackerClientId, out float last)
                && !float.IsNaN(last) && !float.IsInfinity(last)
                && !(now - last >= _minIntervalSeconds) && !(now < last))
            {
                return false;
            }

            _lastConsumedAt[attackerClientId] = now;
            return true;
        }

        internal void Clear()
        {
            _lastConsumedAt.Clear();
        }
    }
}
