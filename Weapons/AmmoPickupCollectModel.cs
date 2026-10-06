using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The host's answer to one collect request. Travels as the ack's verdict byte, so
    /// values are appended, never renumbered.</summary>
    internal enum AmmoCollectVerdict : byte
    {
        Accepted = 1,
        PickupMissing = 2,
        SenderUnknown = 3,
        SenderNotPlaying = 4,
        AlreadyTaken = 5,
        OutOfReach = 6,
    }

    /// <summary>What the host saw for one request. <see cref="AmmoPickupNet"/> gathers it from the
    /// live objects so the rules below stay free of Unity and can be checked offline.</summary>
    internal struct AmmoCollectFacts
    {
        /// <summary>A spawned NetworkObject carrying both a GrabbableObject and an AmmoPickupItem.</summary>
        internal bool PickupFound;

        /// <summary>A player whose <c>actualClientId</c> is the message's sender.</summary>
        internal bool SenderFound;

        internal bool SenderAlive;
        internal bool SenderControlled;

        /// <summary><c>isHeld</c> or <c>isPocketed</c>: someone's vanilla grab already has it.</summary>
        internal bool Held;

        /// <summary><c>heldByPlayerOnServer</c> or <c>ConsumptionStarted</c>: the host has already
        /// promised it to a grab or a collect.</summary>
        internal bool ClaimedOnServer;

        /// <summary>Host-side distance from the sender's camera to the pickup root.</summary>
        internal float Distance;

        /// <summary>The sender's <c>grabDistance</c> as the host sees it.</summary>
        internal float GrabDistance;
    }

    /// <summary>
    /// Rules for collecting an ammo pickup straight into the reserve (#472). The host arbitrates:
    /// the first valid request claims the box and despawns it, and every later request for the same
    /// box is refused, so two players pressing E on one box bank it once.
    /// </summary>
    internal static class AmmoPickupCollectModel
    {
        /// <summary>Vanilla <c>PlayerControllerB.grabDistance</c>. Y4NGZUpgrades' reach upgrade
        /// raises it on the owner only, so the host cannot read a remote player's real reach.</summary>
        internal const float VanillaGrabDistance = 5f;

        /// <summary>Covers that upgrade (+3 m at its cap) plus the sender's movement during the
        /// request's flight. The client raycast is the real reach check; this only refuses a
        /// request for a box across the map.</summary>
        internal const float ReachSlackMeters = 4f;

        /// <summary>Repeat presses inside this window after a request are ignored locally.</summary>
        internal const float DebounceSeconds = 0.2f;

        /// <summary>A request the host has not answered by now is forgotten, so a host without the
        /// handler (an older Better Armory) cannot wedge the local collect path.</summary>
        internal const float PendingTimeoutSeconds = 3f;

        internal static AmmoCollectVerdict Judge(AmmoCollectFacts facts)
        {
            if (!facts.PickupFound)
                return AmmoCollectVerdict.PickupMissing;
            if (!facts.SenderFound)
                return AmmoCollectVerdict.SenderUnknown;
            if (!facts.SenderAlive || !facts.SenderControlled)
                return AmmoCollectVerdict.SenderNotPlaying;
            if (facts.Held || facts.ClaimedOnServer)
                return AmmoCollectVerdict.AlreadyTaken;
            // Written as !(a <= b) so a NaN distance is refused rather than waved through.
            if (!(facts.Distance <= ReachLimit(facts.GrabDistance)))
                return AmmoCollectVerdict.OutOfReach;
            return AmmoCollectVerdict.Accepted;
        }

        internal static float ReachLimit(float grabDistance)
        {
            float reach = float.IsNaN(grabDistance) || float.IsInfinity(grabDistance)
                ? VanillaGrabDistance
                : Math.Max(grabDistance, VanillaGrabDistance);
            return reach + ReachSlackMeters;
        }

        /// <summary>Scavenger scales a box up, never down: the same rule the consume-after-grab
        /// path applied (<c>Max(rounds, RoundToInt(rounds * multiplier))</c>, banker's rounding).</summary>
        internal static int RoundsToBank(int granted, float multiplier)
        {
            if (granted <= 0)
                return 0;
            if (!(multiplier > 1f) || float.IsInfinity(multiplier))
                return granted;

            double scaled = Math.Round((double)(granted * multiplier));
            return scaled >= int.MaxValue ? int.MaxValue : Math.Max(granted, (int)scaled);
        }
    }

    internal enum AmmoCollectBegin
    {
        Started,
        Debounced,
        Busy,
    }

    /// <summary>
    /// The local player's single in-flight collect request. One request at a time, a short
    /// debounce against key repeat, and a timeout so an unanswered request cannot block the next.
    /// Times are whatever clock the caller passes (unscaled seconds in game).
    /// </summary>
    internal sealed class AmmoCollectRequestGate
    {
        private bool _pending;
        private ulong _pendingPickupId;
        private float _pendingSince;
        private float _lastStartedAt = float.NegativeInfinity;

        internal bool HasPending => _pending;

        /// <param name="expiredPickupId">Set when a previous request timed out and was dropped to
        /// make room for this one, so the caller can say so in the log.</param>
        internal AmmoCollectBegin TryBegin(ulong pickupId, float now, out ulong? expiredPickupId)
        {
            expiredPickupId = null;
            if (now - _lastStartedAt < AmmoPickupCollectModel.DebounceSeconds)
                return AmmoCollectBegin.Debounced;

            if (_pending)
            {
                if (now - _pendingSince < AmmoPickupCollectModel.PendingTimeoutSeconds)
                    return AmmoCollectBegin.Busy;
                expiredPickupId = _pendingPickupId;
            }

            _pending = true;
            _pendingPickupId = pickupId;
            _pendingSince = now;
            _lastStartedAt = now;
            return AmmoCollectBegin.Started;
        }

        /// <summary>Clears the pending request when the host's answer is for it. An answer for any
        /// other pickup (a late one after a timeout) leaves the current request pending.</summary>
        internal bool Complete(ulong pickupId)
        {
            if (!_pending || _pendingPickupId != pickupId)
                return false;
            _pending = false;
            return true;
        }

        internal void Clear()
        {
            _pending = false;
            _pendingPickupId = 0;
            _pendingSince = 0f;
            _lastStartedAt = float.NegativeInfinity;
        }
    }
}
