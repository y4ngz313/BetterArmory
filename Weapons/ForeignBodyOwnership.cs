using System;
using System.Collections.Generic;
using GameNetcodeStuff;

namespace Y4NGZUpgrades.Weapons
{
    // An emote can run straight into a catch, ladder, or another mod's claim without
    // an owner-free frame. The last owner determines the delay, but we must still
    // clear the emote once. Never save a held item here: it can change mid-action.
    internal sealed class ForeignYield
    {
        public string Reason { get; private set; }
        private float _clearSince = -1f;
        public float ReadyAt => _clearSince + ForeignBodyOwnership.ResolveSettleSeconds(Reason);
        private bool _emotePending;

        public void Observe(string reason, bool performingEmote)
        {
            Reason = reason;
            _clearSince = -1f;
            _emotePending |= performingEmote || reason == ForeignBodyOwnership.ReasonEmote;
        }

        public bool Settled(float now, out bool clearEmote)
        {
            clearEmote = _emotePending;
            _emotePending = false;
            if (_clearSince < 0f)
                _clearSince = now;
            return now >= ReadyAt;
        }

        public void DelayRetry(float now) => _clearSince = now;
    }

    /// <summary>
    /// <b>Who else is driving this player's body right now</b> (#660).
    ///
    /// Better Armory's first- and third-person presentations swap <c>playerBodyAnimator</c> to a
    /// weapon shell controller. Anything else that animates the body while that shell is live
    /// writes into the wrong controller: vanilla's <c>InteractTrigger</c> fires its
    /// <c>animationString</c> trigger into the shell (the cruiser seat never sits, the lever ends
    /// broken), and Contracted's payload cart lays its arm IK over the weapon pose. The fix is
    /// ownership, not repair: the presentation yields BEFORE the foreign owner writes and takes
    /// the body back by itself once the owner is gone.
    ///
    /// A foreign owner is, in precedence order: an explicit claim through
    /// <see cref="ArmoryPresentationApi.ClaimPlayerBody"/>, then vanilla's
    /// <c>inVehicleAnimation</c>, <c>inAnimationWithEnemy</c> (a dead or destroyed enemy is not an
    /// owner, #746, and an Eyeless Dog never is, #866), <c>isClimbingLadder</c>,
    /// <c>inSpecialInteractAnimation</c> and <c>performingEmote</c> (#866). Claims are per player
    /// and per client: purely local presentation state, never networked.
    /// </summary>
    internal static class ForeignBodyOwnership
    {
        /// <summary>How long the predicate must stay false before a yielded presentation is
        /// re-acquired. Long enough for vanilla's exit transition (seat, lever, ladder dismount) to
        /// leave the base layer, short enough to read as "the gun came back".</summary>
        internal const float ForeignOwnerSettleSeconds = 0.4f;

        /// <summary>Fast re-acquire window for explicit body claims, special interacts, and emotes
        /// whose exit pose does not require waiting out a 400 ms dismount.</summary>
        internal const float FastForeignOwnerSettleSeconds = 0.03f;

        /// <summary>Settle duration after <paramref name="reason"/> releases the body, shared by
        /// both first-person and third-person weapon presentations.</summary>
        internal static float ResolveSettleSeconds(string reason)
        {
            if (string.IsNullOrEmpty(reason))
                return ForeignOwnerSettleSeconds;

            if (string.Equals(reason, ReasonEmote, StringComparison.Ordinal) ||
                string.Equals(reason, ReasonSpecialInteract, StringComparison.Ordinal) ||
                reason.StartsWith("claim:", StringComparison.Ordinal) ||
                reason.StartsWith("interactions-claim:", StringComparison.Ordinal))
            {
                return FastForeignOwnerSettleSeconds;
            }

            return ForeignOwnerSettleSeconds;
        }

        internal const string KindFirstPerson = "fp";
        internal const string KindThirdPerson = "tp";

        internal const string ReasonVehicle = "vehicle";
        internal const string ReasonEnemy = "enemy";
        internal const string ReasonPossession = "passenger-possession";
        internal const string ReasonLadder = "ladder";
        internal const string ReasonSpecialInteract = "special-interact";
        internal const string ReasonEmote = "emote";

        private const string LogPrefix = "[BA.BodyOwner]";

        private sealed class ClaimEntry
        {
            public string OwnerId;

            /// <summary><c>claim:&lt;id&gt;</c>, built once when the claim is taken so the per-frame
            /// predicate never formats a string.</summary>
            public string Reason;
        }

        /// <summary>Claims in the order they were taken; the first one names the owner.
        /// PlayerControllerB is the identity, as in the third-person session table: unassigned
        /// slots can share a default client id.</summary>
        private static readonly Dictionary<PlayerControllerB, List<ClaimEntry>> Claims =
            new Dictionary<PlayerControllerB, List<ClaimEntry>>();

        private static readonly List<PlayerControllerB> PruneScratch = new List<PlayerControllerB>();

        /// <summary>
        /// Optional external body-claim probe (wired by BetterArmory to Y4NGZInteractions'
        /// <c>IsPlayerBodyClaimed</c> so this file stays standalone for headless ownership checks).
        /// </summary>
        internal static Func<PlayerControllerB, string> ExternalBodyClaimProbe { get; set; }

        internal static bool IsCurrentItem(PlayerControllerB player, GrabbableObject item)
        {
            return player != null && !player.isPlayerDead && item != null &&
                player.currentlyHeldObjectServer == item && item.playerHeldBy == player &&
                item.isHeld && !item.isPocketed;
        }

        // A late cleanup may see the old slot after another player already took the item.
        // Leave the new holder's renderer decisions alone. A real drop still needs its mesh.
        internal static bool CanRestoreWorldVisuals(PlayerControllerB player, GrabbableObject item)
        {
            if (player == null || item == null || item.isPocketed || item.isHeldByEnemy ||
                player.isPlayerDead || player.performingEmote)
                return false;
            if (item.playerHeldBy != null && item.playerHeldBy != player)
                return false;
            return !item.isHeld || IsCurrentItem(player, item);
        }

        /// <summary>
        /// True while something other than Better Armory owns <paramref name="player"/>'s body.
        /// Runs every frame per player: no allocation, no formatting.
        /// </summary>
        internal static bool TryGetOwner(PlayerControllerB player, out string reason)
        {
            reason = null;
            if (player == null)
                return false;

            if (Claims.Count != 0 &&
                Claims.TryGetValue(player, out List<ClaimEntry> claims) &&
                claims.Count != 0)
            {
                reason = claims[0].Reason;
                return true;
            }

            if (ExternalBodyClaimProbe != null)
            {
                string externalClaim = ExternalBodyClaimProbe(player);
                if (!string.IsNullOrEmpty(externalClaim))
                {
                    reason = externalClaim;
                    return true;
                }
            }

            if (PassengerPossession.Holds(player))
            {
                reason = ReasonPossession;
                return true;
            }

            if (player.inVehicleAnimation)
            {
                reason = ReasonVehicle;
                return true;
            }

            // Unity's == also catches a destroyed enemy. A dead one drives nothing, and vanilla
            // leaves the flag behind on some interrupted kills (#746). An Eyeless Dog never drives
            // a living body: its bite kills, and the flag only marks the up to 2 s it waits for the
            // corpse, so a player who survives the bite keeps the weapon (#866).
            EnemyAI enemy = player.inAnimationWithEnemy;
            if (enemy != null && !enemy.isEnemyDead && !(enemy is MouthDogAI))
            {
                reason = ReasonEnemy;
                return true;
            }

            if (player.isClimbingLadder)
            {
                reason = ReasonLadder;
                return true;
            }

            if (player.inSpecialInteractAnimation)
            {
                reason = ReasonSpecialInteract;
                return true;
            }

            // An emote poses the whole body, a vanilla one through the body animator and
            // TooManyEmotes through its own rig. A session left running under it is stopped by
            // the camera guard and restarted by the self-heal while the arms are still in the
            // emote's pose, which the restart then keeps as the pose to return to (#866).
            if (player.performingEmote)
            {
                reason = ReasonEmote;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Records <paramref name="ownerId"/>'s claim and stops both presentations for the player
        /// before returning. Idempotent per (player, owner); only a new claim is logged.
        /// </summary>
        internal static void Claim(PlayerControllerB player, string ownerId)
        {
            if (player == null || string.IsNullOrEmpty(ownerId))
                return;

            ClaimEntry entry = FindClaim(player, ownerId);
            if (entry == null)
            {
                PruneDestroyedPlayers();
                if (!Claims.TryGetValue(player, out List<ClaimEntry> claims))
                {
                    claims = new List<ClaimEntry>(1);
                    Claims[player] = claims;
                }

                entry = new ClaimEntry { OwnerId = ownerId, Reason = "claim:" + ownerId };
                claims.Add(entry);
                Plugin.Log?.LogInfo($"{LogPrefix} claim owner={ownerId} player={Label(player)}");
            }

            // Every call, not only the first: the contract is "stopped when this returns", and a
            // repeated claim costs two dictionary lookups when nothing is presented.
            YieldNow(player, entry.Reason, "claim");
        }

        /// <summary>
        /// Drops <paramref name="ownerId"/>'s claim. The presentations re-acquire on their own
        /// ticks once no owner remains for <see cref="ForeignOwnerSettleSeconds"/>.
        /// </summary>
        internal static void Release(PlayerControllerB player, string ownerId)
        {
            if (player == null || string.IsNullOrEmpty(ownerId))
                return;

            if (!Claims.TryGetValue(player, out List<ClaimEntry> claims))
                return;

            for (int i = 0; i < claims.Count; i++)
            {
                if (!string.Equals(claims[i].OwnerId, ownerId, StringComparison.Ordinal))
                    continue;

                claims.RemoveAt(i);
                if (claims.Count == 0)
                    Claims.Remove(player);
                Plugin.Log?.LogInfo($"{LogPrefix} release owner={ownerId} player={Label(player)}");
                break;
            }

            PruneDestroyedPlayers();
        }

        /// <summary>Round end and disconnect safety net: callers still release on every teardown
        /// path, this only stops a missed release outliving the round.</summary>
        internal static void ClearAll()
        {
            PassengerPossession.Clear();
            if (Claims.Count == 0)
                return;

            Plugin.Log?.LogInfo($"{LogPrefix} drop players={Claims.Count} cause=round-reset");
            Claims.Clear();
        }

        /// <summary>A disconnecting player's slot is reused by the next joiner, so a claim left on
        /// it would hold that joiner's weapon presentation back.</summary>
        internal static void RemovePlayer(PlayerControllerB player)
        {
            if (player == null)
                return;
            PassengerPossession.Remove(player);
            if (!Claims.TryGetValue(player, out List<ClaimEntry> claims))
                return;

            Plugin.Log?.LogInfo(
                $"{LogPrefix} drop claims={claims.Count} cause=disconnect player={Label(player)}");
            Claims.Remove(player);
        }

        /// <summary>
        /// Stops the first-person (local player only) and third-person presentations for
        /// <paramref name="player"/> synchronously, logging each one actually stopped. Both mark
        /// themselves for re-acquire.
        /// </summary>
        internal static void YieldNow(PlayerControllerB player, string reason, string source)
        {
            if (player == null)
                return;

            if (WeaponFirstPersonAnimation.StopForForeignOwner(player, reason))
                LogYield(KindFirstPerson, reason, source, player);
            if (WeaponThirdPersonAnimation.StopForForeignOwner(player, reason))
                LogYield(KindThirdPerson, reason, source, player);
        }

        internal static void LogYield(string kind, string reason, string source, PlayerControllerB player)
        {
            Plugin.Log?.LogInfo(
                $"{LogPrefix} yield kind={kind} reason={reason} source={source} player={Label(player)}");
        }

        internal static void LogReacquire(string kind, string after, PlayerControllerB player)
        {
            Plugin.Log?.LogInfo(
                $"{LogPrefix} reacquire kind={kind} after={after} player={Label(player)}");
        }

        /// <summary>A pending yield whose owner still holds the body long after it began, while a
        /// weapon is in hand. Once per yield, never per frame: a stuck owner is otherwise
        /// invisible in the log (#746).</summary>
        internal static void LogYieldHeld(string reason, float seconds, PlayerControllerB player)
        {
            EnemyAI enemy = player != null ? player.inAnimationWithEnemy : null;
            if (string.Equals(reason, ReasonEnemy, StringComparison.Ordinal) && enemy != null)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} yield held reason={reason} seconds={seconds:F0} player={Label(player)} " +
                    $"enemy={enemy.GetType().Name} enemyDead={enemy.isEnemyDead}");
                return;
            }

            Plugin.Log?.LogWarning(
                $"{LogPrefix} yield held reason={reason} seconds={seconds:F0} player={Label(player)}");
        }

        /// <summary>Vanilla left <paramref name="player"/>'s <c>inAnimationWithEnemy</c> pointing at
        /// an enemy whose kill was interrupted; the caller has just cleared it (#746).</summary>
        internal static void LogStaleEnemyFlagCleared(string enemy, PlayerControllerB player)
        {
            Plugin.Log?.LogInfo(
                $"{LogPrefix} cleared stale enemy animation flag enemy={enemy} player={Label(player)}");
        }

        private static ClaimEntry FindClaim(PlayerControllerB player, string ownerId)
        {
            if (!Claims.TryGetValue(player, out List<ClaimEntry> claims))
                return null;

            for (int i = 0; i < claims.Count; i++)
            {
                if (string.Equals(claims[i].OwnerId, ownerId, StringComparison.Ordinal))
                    return claims[i];
            }

            return null;
        }

        /// <summary>Removes keys whose player object Unity has destroyed (leaving to the menu tears
        /// the player prefabs down). Claim/release paths only, never per frame.</summary>
        private static void PruneDestroyedPlayers()
        {
            if (Claims.Count == 0)
                return;

            foreach (PlayerControllerB key in Claims.Keys)
            {
                if (key == null)
                    PruneScratch.Add(key);
            }

            for (int i = 0; i < PruneScratch.Count; i++)
                Claims.Remove(PruneScratch[i]);
            PruneScratch.Clear();
        }

        private static string Label(PlayerControllerB player)
        {
            if (player == null)
                return "<none>";

            return player.playerUsername + "#" + player.playerClientId;
        }
    }
}
