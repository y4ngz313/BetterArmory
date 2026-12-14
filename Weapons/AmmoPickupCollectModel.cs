using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>What one left-click press does on a Better Armory ammo box on the ground under the crosshair.</summary>
    internal enum AmmoGroundClick : byte
    {
        PassOn,                  // not taken: the held item (or empty hands) gets the press as usual
        Load,                    // taken: the box is loaded through the host; the held item is not used
        Swallow,                 // taken: reserve full, nothing loads, the held item is not used
        SwallowWithSafetyClick,  // as Swallow, and the held Better Armory weapon plays its dry click
    }

    /// <summary>The host's answer to one collect or load request. Travels as the answer's verdict
    /// byte, so values are appended, never renumbered.</summary>
    internal enum AmmoCollectVerdict : byte
    {
        Accepted = 1,
        PickupMissing = 2,
        SenderUnknown = 3,
        SenderNotPlaying = 4,
        AlreadyTaken = 5,
        OutOfReach = 6,

        /// <summary>A load for a box that is not in the sender's own hotbar slots on the host.</summary>
        NotHolder = 7,

        /// <summary>A box whose family the host's <c>[Storage] Mode</c> keeps as inventory items: it is
        /// never banked into a reserve.</summary>
        KeptAsItem = 8,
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

        /// <summary>A Better Armory box whose family the host keeps as inventory items.</summary>
        internal bool KeptAsItem;

        /// <summary>Host-side distance from the sender's camera to the pickup root.</summary>
        internal float Distance;

        /// <summary>The sender's <c>grabDistance</c> as the host sees it.</summary>
        internal float GrabDistance;
    }

    /// <summary>What the host saw for one load request (left click with a carried box).</summary>
    internal struct AmmoLoadFacts
    {
        /// <summary>A spawned NetworkObject carrying both a GrabbableObject and an AmmoPickupItem.</summary>
        internal bool PickupFound;

        /// <summary>A player whose <c>actualClientId</c> is the message's sender.</summary>
        internal bool SenderFound;

        internal bool SenderAlive;
        internal bool SenderControlled;

        /// <summary><c>ConsumptionStarted</c>: a collect or an earlier load already claimed the box.</summary>
        internal bool Consumed;

        /// <summary>The box's family is kept as inventory items under the host's mode.</summary>
        internal bool KeptAsItem;

        /// <summary>The box is in the sender's <c>ItemSlots</c> on the host. Read from the slots, not
        /// <c>playerHeldBy</c>, which goes stale after a disconnect and is never set on a late joiner.</summary>
        internal bool InSenderSlots;
    }

    /// <summary>
    /// Rules for banking an ammo pickup into the reserve. The host arbitrates both ways in: a
    /// collect (left click on a box on the ground, or the grab key on a vanilla shotgun shell) and a
    /// load (left click with a box in hand). The first valid request claims the box and every later
    /// request for it is refused, so one box banks once however many players press.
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
            if (facts.KeptAsItem)
                return AmmoCollectVerdict.KeptAsItem;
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

        /// <summary>The host's rules for a load: the box must exist, the sender must be playing, its
        /// family must be kept in the reserve, nothing may have claimed it, and it must sit in the
        /// sender's own slots.</summary>
        internal static AmmoCollectVerdict JudgeLoad(AmmoLoadFacts facts)
        {
            if (!facts.PickupFound)
                return AmmoCollectVerdict.PickupMissing;
            if (!facts.SenderFound)
                return AmmoCollectVerdict.SenderUnknown;
            if (!facts.SenderAlive || !facts.SenderControlled)
                return AmmoCollectVerdict.SenderNotPlaying;
            if (facts.KeptAsItem)
                return AmmoCollectVerdict.KeptAsItem;
            if (facts.Consumed)
                return AmmoCollectVerdict.AlreadyTaken;
            if (!facts.InSenderSlots)
                return AmmoCollectVerdict.NotHolder;
            return AmmoCollectVerdict.Accepted;
        }

        /// <summary>Scavenger scales bullet, shell and fuel boxes. A throwable or a rocket is one item
        /// and stays one; the hover prompt shows an amount for exactly the boxes that scale.</summary>
        internal static bool ScalesWithUpgrade(bool isThrowable, bool isRocket) => !isThrowable && !isRocket;

        /// <summary>What one full box banks: the configured grant, scaled when the box scales.</summary>
        internal static int BoxGrant(int roundsGranted, bool scales, float multiplier) =>
            scales ? RoundsToBank(roundsGranted, multiplier) : Math.Max(0, roundsGranted);

        /// <summary>The part of a box's grant the reserve can take. The box is used up either way.</summary>
        internal static int RoundsThatFit(int grant, int room) =>
            grant <= 0 || room <= 0 ? 0 : Math.Min(grant, room);

        /// <summary>Vanilla's hover text for a full hotbar (PlayerControllerB.cs:7857).</summary>
        internal const string InventoryFullLine = "Inventory full!";

        /// <summary>Vanilla's hover text for full hands (PlayerControllerB.cs:7826).</summary>
        internal const string HandsFullLine = "[Hands full]";

        /// <summary>What the hover and the held tip say when a family has no room left.</summary>
        internal const string ReserveFullText = "Reserve full";

        /// <summary>A box is loaded only while its family has room. The hover's load line, a left
        /// click on a ground box and a left click with a box in hand all read this one test.</summary>
        internal static bool CanLoad(int room) => room > 0;

        /// <summary>
        /// One left-click press while a Better Armory box on the ground is under the crosshair. Not
        /// taken unless that box is hovered and the game would accept a left click now; then a box
        /// whose family has room loads, and a full reserve swallows the press, with the held Better
        /// Armory weapon's dry click when one is in hand.
        /// </summary>
        internal static AmmoGroundClick GroundClick(bool boxHovered, bool clickAccepted, int room, bool holdingArmoryWeapon)
        {
            if (!boxHovered || !clickAccepted)
                return AmmoGroundClick.PassOn;
            if (CanLoad(room))
                return AmmoGroundClick.Load;
            return holdingArmoryWeapon ? AmmoGroundClick.SwallowWithSafetyClick : AmmoGroundClick.Swallow;
        }

        /// <summary>
        /// The crosshair label on a Better Armory box. The first line is what the grab key does:
        /// <see cref="InventoryFullLine"/> or <see cref="HandsFullLine"/> when vanilla's grab cannot
        /// take the box, else "Grab Rifle Rounds (10) : [<paramref name="grabKey"/>]", the name alone when
        /// <paramref name="showAmount"/> is false. A second line, "Load : [<paramref name="loadKey"/>]", follows while the
        /// family has room (<see cref="CanLoad"/>).
        /// </summary>
        internal static string HoverPrompt(bool hotbarFull, bool handsFull, string name, int grant, bool showAmount,
            int room, string grabKey, string loadKey)
        {
            string first = hotbarFull ? InventoryFullLine
                : handsFull ? HandsFullLine
                : showAmount ? $"Grab {name} ({grant}) : [{grabKey}]" : $"Grab {name} : [{grabKey}]";
            return CanLoad(room) ? $"{first}\nLoad : [{loadKey}]" : first;
        }

        /// <summary>The held box's control tip while the family has room: "Stow grenade : [<paramref name="useKey"/>]" for a
        /// throwable, "Consume ammo : [<paramref name="useKey"/>]" for every other box; else <see cref="ReserveFullText"/>.</summary>
        internal static string HeldTip(int room, bool throwable, string useKey) =>
            !CanLoad(room) ? ReserveFullText
            : throwable ? $"Stow grenade : [{useKey}]"
            : $"Consume ammo : [{useKey}]";

        /// <summary>The held box's control tip while its family is kept as inventory items: "Throw : [<paramref name="useKey"/>]"
        /// for a throwable, "Throw (2) : [...]" while it holds more than one, else "Rounds left: 7".</summary>
        internal static string InventoryHeldTip(int roundsLeft, bool throwable, string useKey) =>
            !throwable ? $"Rounds left: {roundsLeft}"
            : roundsLeft > 1 ? $"Throw ({roundsLeft}) : [{useKey}]"
            : $"Throw : [{useKey}]";

        /// <summary>The crosshair label on a vanilla shotgun shell the grab key banks: "Collect
        /// Shotgun Shells (2)", the number being what fits (<see cref="RoundsThatFit"/>), or
        /// <see cref="ReserveFullText"/> when the family has no room.</summary>
        internal static string ShellPrompt(string name, int grant, int room) =>
            room <= 0 ? ReserveFullText : $"Collect {name} ({RoundsThatFit(grant, room)})";
    }

    internal enum AmmoCollectBegin
    {
        Started,
        Debounced,
        Busy,
    }

    /// <summary>
    /// The local player's single in-flight collect or load request. One request at a time across
    /// both, a short debounce against key repeat, and a timeout so an unanswered request cannot
    /// block the next. Times are whatever clock the caller passes (unscaled seconds in game).
    /// </summary>
    internal sealed class AmmoCollectRequestGate
    {
        private bool _pending;
        private ulong _pendingPickupId;
        private float _pendingSince;
        private float _lastStartedAt = float.NegativeInfinity;

        internal bool HasPending => _pending;

        /// <summary>True while the request for this pickup is in flight: pending and not yet past the
        /// timeout after which the next request may replace it.</summary>
        internal bool IsPendingFor(ulong pickupId, float now) =>
            _pending && _pendingPickupId == pickupId && now - _pendingSince < AmmoPickupCollectModel.PendingTimeoutSeconds;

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
