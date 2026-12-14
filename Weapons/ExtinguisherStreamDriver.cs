using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.Interactive.Feedback;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Extinguisher's runtime (#675), on the extinguisher's prefab next to its
    /// <see cref="Y4NGZWeaponBase"/> (<see cref="NativeWeaponRegistry"/> adds it for
    /// <see cref="WeaponFireMode.ExtinguisherStream"/>): held left mouse sprays the flame thrower's
    /// cone, which slows the enemies in it and puts out what burns. Every decision is
    /// <see cref="ExtinguisherRules"/>'.
    ///
    /// <b>Authority.</b> The server owns the charge and the spray. It judges every Use and Aim from
    /// the holder (sender = the holder's <c>actualClientId</c>, never <c>playerClientId</c>, #390),
    /// drains the charge (the weapon's <see cref="Y4NGZWeaponBase.Magazine"/>, in charge units, so
    /// drop, pocket and save keep it), stops the spray on every loss, sweeps the cone and publishes
    /// <see cref="ExtinguisherNet"/> State on every edge and as a heartbeat for every spawned
    /// extinguisher, held or not, which is also the late-join path. Nothing here ever refills the
    /// charge. A host holding the extinguisher is the server: its input reaches the server path
    /// directly and nothing travels.
    ///
    /// <b>Holder.</b> The holder's client sends a start on the press and a stop on the release
    /// (vanilla delivers the release because the Item sets <c>holdButtonUse</c>), and Aim every
    /// <see cref="ExtinguisherRules.AimSendIntervalSeconds"/> while it holds. Vanilla swallows the
    /// release when the use button comes up inside a menu, the terminal, chat or a special
    /// animation (<c>PlayerControllerB.CanUseItem</c>), so the holder also stops the moment it
    /// enters one of those (<see cref="ChainsawInput.CanRevNow"/>, the same gate). It may show its
    /// own cloud from the press for <see cref="OwnerPredictionSeconds"/> while the server answers,
    /// and then follows the server: a refused start shows nothing more, and a server stop ends the
    /// hold.
    ///
    /// <b>Holder disconnect.</b> No <c>OnClientDisconnectCallback</c>: vanilla's
    /// <c>StartOfRound.OnPlayerDC</c> clears <c>isPlayerControlled</c> and drops every held item,
    /// so the server's per-frame holder check stops the spray (reason Disconnect) on the next frame
    /// without a subscription to track across sessions.
    ///
    /// <b>Presentation.</b> One <see cref="ExtinguisherSprayEffects"/> per driver on every peer,
    /// driven from the replicated state, posed at the nozzle the viewer is looking at
    /// (<see cref="WeaponVisualBore"/>: the local holder's first-person prop, else the world model),
    /// falling back to the holder's eye. The holder's spray bools follow the same value: third
    /// person on every peer, first person on the local holder (<see cref="ApplySprayAnimation"/>).
    /// Every stop clears them except a disconnect, which writes nothing (the third-person layer's
    /// <c>StopAll</c> clears its records); a holder lost inside an item switch or a drop gets its third-person
    /// false on the next frame (<see cref="SprayAnimationStop"/>).
    /// </summary>
    internal sealed class ExtinguisherStreamDriver : MonoBehaviour, IChainsawHudSource
    {
        private const string LogPrefix = "[Extinguisher] ";

        /// <summary>How long the holder's client shows its own cloud after sending a start, while
        /// the server's answer is on its way. Long enough for a slow round trip; after it, only the
        /// server's spraying keeps the cloud.</summary>
        private const float OwnerPredictionSeconds = 0.5f;
        /// <summary>The holder's client spaces its Use messages at twice the server's minimum, so
        /// network jitter cannot turn a quick re-press into a <c>RateLimited</c> refusal.</summary>
        private const float OwnerUseGapSeconds = ExtinguisherRules.MinUseMessageSeconds * 2f;
        /// <summary>A client re-press waits for the server's stop State of the previous spray, so a
        /// stale spraying State can never confirm the new one; this long at most.</summary>
        private const float StopAckTimeoutSeconds = 0.5f;
        /// <summary>The nozzle's model (first-person prop or world model) is looked up this often;
        /// in between, the cached host transform carries it.</summary>
        private const float BoreResolveIntervalSeconds = 0.25f;
        /// <summary>A first-person session can start after the spray's edge (an equip, an
        /// Interactions self-heal, a camera switch, a pack load) with its spray bool false, and the
        /// third-person record of the spray is not durable (it is never written for a local holder
        /// in first person, the third-person tick drops it while the holder is not presentable, end
        /// of game clears it), so while the spray presents both are written again at this cadence,
        /// the chainsaw's.</summary>
        private const float SprayAnimationReassertSeconds = 0.5f;
        /// <summary>A player's sweep points: feet, chest (and the eye, from the camera).</summary>
        private const float PlayerFeetHeight = 0.3f, PlayerChestHeight = 1.0f;
        /// <summary>An enemy with no enabled overlap collider is tested at this height.</summary>
        private const float EnemyFallbackHeight = 0.8f;
        /// <summary>A player with no gameplay camera is seen from this height.</summary>
        private const float EyeFallbackHeight = 1.5f;

        /// <summary>Every initialised, not yet despawned driver, for <see cref="CancelAll"/>.</summary>
        private static readonly List<ExtinguisherStreamDriver> Live = new List<ExtinguisherStreamDriver>();
        /// <summary>Overlap scratch for the cone's capsule, shared by every extinguisher (sized for
        /// crowded hordes so dead enemies on layer 19 never starve live ones).</summary>
        private static readonly Collider[] SweepColliders = new Collider[256];
        /// <summary>Per-sweep dedupe: an enemy with several colliders in the cone is marked once.
        /// Cleared around every sweep.</summary>
        private static readonly HashSet<EnemyAI> SweepEnemies = new HashSet<EnemyAI>();
        /// <summary>Stands in for an extinguisher config that somehow lost its tuning.</summary>
        private static readonly ExtinguisherTuning FallbackTuning = new ExtinguisherTuning();
        private static int _enemiesLayerMask;

        private Y4NGZWeaponBase _weapon;
        private WeaponLandmarks _landmarks;
        private ExtinguisherSprayEffects _effects;
        private float _effectsRange;

        // Client: the server's last State.
        private bool _replicatedSpraying;
        private Vector3 _replicatedDirection = Vector3.forward;
        /// <summary>A State that arrived before <see cref="Initialize"/>, applied there.</summary>
        private ExtinguisherSnapshot _pendingState;
        private bool _hasPendingState;

        // Holder (owner) input, on the holder's own peer. Times are unscaled.
        private bool _localSpraying;
        private bool _startSent;
        /// <summary>Client: a spraying State arrived for this hold's start.</summary>
        private bool _confirmed;
        private float _startSentAt = float.NegativeInfinity;
        private float _lastStopSentAt = float.NegativeInfinity;
        private float _nextUseAllowedAt = float.NegativeInfinity;
        private float _nextAimSendAt;

        // Server. Aim and Use times are unscaled (the holder sends on an unscaled cadence); the
        // drain and the sweep run on game time.
        private bool _serverSpraying;
        private ulong _sprayerClientId = ulong.MaxValue;
        /// <summary>The charge in exact units; the magazine is its ceiling
        /// (<see cref="ExtinguisherRules.ToMagazine"/>).</summary>
        private float _exact;
        private Vector3 _serverOrigin;
        private Vector3 _serverDirection = Vector3.forward;
        private float _lastAimTime = float.NegativeInfinity;
        private float _lastAimMessageTime = float.NegativeInfinity;
        private float _lastUseMessageTime = float.NegativeInfinity;
        private float _nextSweepAt;
        private float _nextHeartbeatAt;
        private bool _stateDirty;
        private float _nextRefusalLog;

        // Presentation.
        private bool _presented;
        private bool _crosshairOn;
        private Transform _boreHost;
        private bool _boreValid;
        private PlayerControllerB _boreHolder;
        private float _nextBoreResolveAt;
        /// <summary>The holder whose third-person spray bool this peer last wrote, and whether that
        /// write was true (<see cref="ApplySprayAnimation"/>). Kept after <c>playerHeldBy</c> moves on,
        /// so the false reaches that player.</summary>
        private PlayerControllerB _tpHolder;
        private bool _tpSpraying;
        /// <summary>The same for the local holder's first-person bool; null on every other peer.</summary>
        private PlayerControllerB _fpHolder;
        private bool _fpSpraying;
        private float _nextSprayAnimationAt;

        private ExtinguisherTuning Tuning
        {
            get
            {
                WeaponConfig config = _weapon != null ? _weapon.Config : null;
                return config != null && config.Extinguisher != null ? config.Extinguisher : FallbackTuning;
            }
        }

        private float RangeMetres => ExtinguisherRules.ClampRangeMetres(Tuning.RangeMetres);

        // -----------------------------------------------------------------------------------------
        // Weapon hooks (called by Y4NGZWeaponBase)
        // -----------------------------------------------------------------------------------------

        /// <summary>Once, from <see cref="Y4NGZWeaponBase.Start"/> after the base has set a fresh
        /// item's full charge: joins the live set, builds the spray presentation at this peer's
        /// range, and applies a State that arrived first.</summary>
        internal void Initialize(Y4NGZWeaponBase weapon)
        {
            if (weapon == null || _weapon != null)
                return;

            _weapon = weapon;
            _landmarks = weapon.Landmarks;
            BuildEffects();
            if (!Live.Contains(this))
                Live.Add(this);

            if (_hasPendingState)
            {
                _hasPendingState = false;
                ApplyState(_pendingState);
            }
        }

        /// <summary>Every peer runs <c>EquipItem</c>. Nothing transitions here: the nozzle is looked
        /// up again on the new hold, and a hold left over from an earlier equip is forgotten.</summary>
        internal void OnEquipped()
        {
            if (_weapon == null)
                return;

            ForgetBore();
            if (_localSpraying)
                ResetLocalInput();
        }

        /// <summary>
        /// Pocket, drop or death, on every peer (death drops through <c>DiscardItem</c> everywhere,
        /// <c>PlayerControllerB.cs:7281</c>). Each peer stops its cloud at once and forgets the hold;
        /// the server stops the spray and broadcasts, so every peer agrees. A drop by a holder who
        /// is no longer controlled (vanilla's <c>OnPlayerDC</c> drop) is a disconnect. This runs
        /// inside vanilla's <c>SwitchToItemSlot</c> and <c>DiscardItem</c>, so the third-person spray
        /// bool goes false on the next frame (<see cref="SprayAnimationStop.ThirdPersonNextFrame"/>).
        /// </summary>
        internal void OnHolderLost(ExtinguisherStopReason reason)
        {
            if (_weapon == null)
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            if (reason == ExtinguisherStopReason.Drop && holder != null && !holder.isPlayerControlled
                && !holder.isPlayerDead)
            {
                reason = ExtinguisherStopReason.Disconnect;
            }

            StopEverything(reason, broadcast: true, SprayAnimationStop.ThirdPersonNextFrame);
        }

        /// <summary>The weapon is leaving the network on this peer: silence it, forget the spray and
        /// leave the live set. Every peer runs this, so nothing is broadcast.</summary>
        internal void OnDespawned()
        {
            StopEverything(ExtinguisherStopReason.Despawn, broadcast: false, SprayAnimationStop.Now);
            Live.Remove(this);
        }

        /// <summary>
        /// Round boundaries and disconnect (<see cref="Patches.ExtinguisherPatches"/>), on every
        /// peer: every hold is forgotten, every cloud stops at once, and the server stops every spray
        /// and broadcasts so every peer agrees (not on a disconnect, whose session is going away).
        /// The spray bools go false at once, except on a disconnect, which writes none
        /// (<see cref="SprayAnimationStop.Forget"/>). The charge is untouched: nothing refills an
        /// extinguisher.
        /// </summary>
        internal static void CancelAll(ExtinguisherStopReason reason)
        {
            bool disconnect = reason == ExtinguisherStopReason.Disconnect;
            SprayAnimationStop animation = disconnect ? SprayAnimationStop.Forget : SprayAnimationStop.Now;
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                ExtinguisherStreamDriver driver = Live[i];
                if (driver == null)
                {
                    Live.RemoveAt(i);
                    continue;
                }

                if (driver._weapon != null)
                    driver.StopEverything(reason, broadcast: !disconnect, animation);
            }
        }

        private void StopEverything(ExtinguisherStopReason reason, bool broadcast, SprayAnimationStop animation)
        {
            ResetLocalInput();
            ReleaseCrosshair();
            _replicatedSpraying = false;
            StopPresentation(animation);
            ForgetBore();

            if (!IsServerAuthority())
            {
                // Despawn clears the server's flag too; IsServerAuthority is already false then.
                _serverSpraying = false;
                return;
            }

            ServerStop(reason);
            if (broadcast && _stateDirty)
                ServerBroadcast(Time.unscaledTime);
        }

        private void OnDestroy()
        {
            Live.Remove(this);
            ReleaseCrosshair();
            StopSprayAnimation(SprayAnimationStop.Now);
            if (_effects != null)
                _effects.Dispose();
        }

        // -----------------------------------------------------------------------------------------
        // Holder input
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The use button on the holder's own client, from <see cref="Y4NGZWeaponBase.ItemActivate"/>
        /// (owner only): a press starts a hold when the local player holds this extinguisher in hand,
        /// alive, with charge left; a release ends it.
        /// </summary>
        internal void LocalUse(bool buttonDown)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
                return;

            if (!buttonDown)
            {
                if (_localSpraying)
                    LocalStop(send: true);
                return;
            }

            if (_localSpraying)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            if (holder == null || local == null || holder != local)
            {
                NetworkManager manager = NetworkManager.Singleton;
                WeaponHolderReconciliation.LogRejectedUse(
                    weapon, manager != null ? manager.LocalClientId : ulong.MaxValue, "extinguisher-local-holder");
                return;
            }

            if (!HolderValid(holder))
                return;
            if (weapon.Magazine <= 0)
            {
                _effects?.PlayEmptySputter();
                return;
            }

            _localSpraying = true;
            _startSent = false;
            _confirmed = false;
            TrySendStart(holder, IsServerPeer(), Time.unscaledTime);
        }

        /// <summary>The holder's per-frame input: the stop gates, the deferred start, the host's
        /// refusal and the Aim cadence.</summary>
        private void OwnerUpdate(PlayerControllerB holder, bool isLocalHolder, bool isServer, float now)
        {
            if (!isLocalHolder)
            {
                // The weapon changed hands without a hook reaching this peer: only the local input
                // goes; the new holder's replicated spray is untouched.
                ResetLocalInput();
                return;
            }

            if (!HolderValid(holder))
            {
                // Dead, pocketed or switched away: the server's own holder check stops the spray.
                ResetLocalInput();
                return;
            }

            if (!ChainsawInput.CanRevNow(holder))
            {
                // A menu, the terminal, chat or a special animation: vanilla would swallow the
                // release there, so the hold ends now.
                LocalStop(send: true);
                return;
            }

            if (!_startSent)
            {
                TrySendStart(holder, isServer, now);
                return;
            }

            // The host's start was refused or its spray stopped (empty, holder loss): follow it.
            if (isServer && !_serverSpraying)
            {
                ResetLocalInput();
                return;
            }

            if (now < _nextAimSendAt)
                return;

            _nextAimSendAt = now + ExtinguisherRules.AimSendIntervalSeconds;
            ResolveAim(holder, out Vector3 origin, out Vector3 direction);
            if (isServer)
                ServerOnAim(holder.actualClientId, origin, direction);
            else
                ExtinguisherNet.SendAim(_weapon, origin, direction);
        }

        /// <summary>Sends this hold's start once the holder's own spacing allows it and, on a
        /// client, once the server has acknowledged the previous stop (or the wait timed out).</summary>
        private void TrySendStart(PlayerControllerB holder, bool isServer, float now)
        {
            if (now < _nextUseAllowedAt)
                return;
            if (!isServer && _replicatedSpraying && now - _lastStopSentAt < StopAckTimeoutSeconds)
                return;
            if (_weapon.Magazine <= 0)
            {
                ResetLocalInput();
                return;
            }

            ResolveAim(holder, out Vector3 origin, out Vector3 direction);
            _startSent = true;
            _confirmed = false;
            _startSentAt = now;
            _nextUseAllowedAt = now + OwnerUseGapSeconds;
            _nextAimSendAt = now + ExtinguisherRules.AimSendIntervalSeconds;
            if (isServer)
                ServerOnUse(holder.actualClientId, spraying: true, origin, direction);
            else
                ExtinguisherNet.SendUse(_weapon, spraying: true, origin, direction);
        }

        /// <summary>Ends the hold; sends the stop when a start went out for it.</summary>
        private void LocalStop(bool send)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (send && _startSent && weapon != null && weapon.IsSpawned)
            {
                PlayerControllerB holder = weapon.playerHeldBy;
                Vector3 origin = Vector3.zero;
                Vector3 direction = Vector3.zero;
                if (holder != null)
                    ResolveAim(holder, out origin, out direction);

                float now = Time.unscaledTime;
                _lastStopSentAt = now;
                _nextUseAllowedAt = now + OwnerUseGapSeconds;
                if (IsServerPeer())
                {
                    if (holder != null)
                        ServerOnUse(holder.actualClientId, spraying: false, origin, direction);
                }
                else
                {
                    ExtinguisherNet.SendUse(weapon, spraying: false, origin, direction);
                }
            }

            ResetLocalInput();
        }

        private void ResetLocalInput()
        {
            _localSpraying = false;
            _startSent = false;
            _confirmed = false;
        }

        // -----------------------------------------------------------------------------------------
        // Server
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Server: one Use, from <see cref="ExtinguisherNet"/> or the host's own input. The sender
        /// must be the current holder and the holder valid; a start also needs an aim near the
        /// server's view of the holder's eye, charge left and the message spacing
        /// (<see cref="ExtinguisherRules.EvaluateUse"/>). A stop from the valid holder always stops.
        /// </summary>
        internal void ServerOnUse(ulong senderClientId, bool spraying, Vector3 origin, Vector3 direction)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (!IsServerAuthority())
                return;

            ResyncCharge();
            PlayerControllerB holder = weapon.playerHeldBy;
            bool senderIsHolder = holder != null && holder.actualClientId == senderClientId;
            bool holderValid = HolderValid(holder);
            bool aimValid = holder != null
                && ExtinguisherRules.ValidateAim(ToRules(origin), ToRules(direction), ToRules(EyeOf(holder)));
            float now = Time.unscaledTime;

            ExtinguisherUseVerdict verdict = ExtinguisherRules.EvaluateUse(
                senderIsHolder, holderValid, aimValid, spraying, weapon.Magazine, now, _lastUseMessageTime);
            if (verdict != ExtinguisherUseVerdict.Accepted)
            {
                LogRefusal(verdict, senderClientId, spraying);
                return;
            }

            _lastUseMessageTime = now;
            if (!spraying)
            {
                ServerStop(ExtinguisherStopReason.Release);
                return;
            }

            _serverOrigin = origin;
            _serverDirection = direction.normalized;
            _lastAimTime = now;
            _lastAimMessageTime = now;
            if (_serverSpraying)
                return;

            _serverSpraying = true;
            _sprayerClientId = senderClientId;
            _stateDirty = true;
            Plugin.Log?.LogDebug(
                $"{LogPrefix}{weapon.NetworkObjectId} spray started by {senderClientId} (charge {weapon.Magazine}).");
        }

        /// <summary>Server: one Aim from the spraying holder, from <see cref="ExtinguisherNet"/> or
        /// the host's own cadence. Anything else, or an aim the server cannot believe, is dropped
        /// and the spray times out on its own (<see cref="ExtinguisherRules.AimTimeoutSeconds"/>).</summary>
        internal void ServerOnAim(ulong senderClientId, Vector3 origin, Vector3 direction)
        {
            if (!_serverSpraying || !IsServerAuthority() || senderClientId != _sprayerClientId)
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            if (holder == null || holder.actualClientId != senderClientId || !HolderValid(holder))
                return;

            float now = Time.unscaledTime;
            if (now - _lastAimMessageTime < ExtinguisherRules.MinUseMessageSeconds)
                return;
            if (!ExtinguisherRules.ValidateAim(ToRules(origin), ToRules(direction), ToRules(EyeOf(holder))))
                return;

            _lastAimMessageTime = now;
            _lastAimTime = now;
            _serverOrigin = origin;
            _serverDirection = direction.normalized;
        }

        /// <summary>
        /// Server, every frame: take any outside change of the magazine as the charge, stop a spray
        /// whose holder, charge or aim is gone, drain it, sweep the cone on its cadence, and publish
        /// on every edge and heartbeat.
        /// </summary>
        private void ServerUpdate(PlayerControllerB holder, float now)
        {
            Y4NGZWeaponBase weapon = _weapon;
            ResyncCharge();

            if (_serverSpraying)
            {
                bool holderValid = HolderValid(holder) && holder.actualClientId == _sprayerClientId;
                ExtinguisherStopReason lost = holderValid ? ExtinguisherStopReason.None : HolderLostReason(holder);
                ExtinguisherStopReason stop = ExtinguisherRules.ServerTickStop(
                    true, weapon.Magazine, holderValid, lost, now, _lastAimTime);

                if (stop == ExtinguisherStopReason.None)
                {
                    _exact = ExtinguisherRules.Drain(
                        _exact, Time.deltaTime, ExtinguisherRules.ClampChargeSeconds(Tuning.ChargeSeconds));
                    int charge = ExtinguisherRules.ToMagazine(_exact);
                    if (weapon.Magazine != charge)
                        weapon.Magazine = charge;

                    if (charge <= 0)
                    {
                        stop = ExtinguisherStopReason.Empty;
                    }
                    else if (Time.time >= _nextSweepAt)
                    {
                        // Never reset on a start, so tapping cannot sweep faster than the cadence.
                        _nextSweepAt = Time.time + ExtinguisherRules.SweepIntervalSeconds;
                        Sweep(holder);
                    }
                }

                if (stop != ExtinguisherStopReason.None)
                    ServerStop(stop);
            }

            if (_stateDirty || now >= _nextHeartbeatAt)
                ServerBroadcast(now);
        }

        /// <summary>
        /// Server: the charge follows the magazine whenever something else set it (a save load, a
        /// hosted drop, a client's lower magazine through the reload gate). Only the
        /// drain lowers it here; nothing raises the magazine. A magazine outside the charge range is
        /// clamped into it.
        /// </summary>
        private void ResyncCharge()
        {
            Y4NGZWeaponBase weapon = _weapon;
            int magazine = weapon.Magazine;
            if (magazine == ExtinguisherRules.ToMagazine(_exact))
                return;

            if (magazine < 0 || magazine > ExtinguisherRules.ChargeUnits)
            {
                magazine = magazine < 0 ? 0 : ExtinguisherRules.ChargeUnits;
                weapon.Magazine = magazine;
            }

            _exact = magazine;
            _stateDirty = true;
        }

        private void ServerStop(ExtinguisherStopReason reason)
        {
            if (!_serverSpraying)
                return;

            _serverSpraying = false;
            _sprayerClientId = ulong.MaxValue;
            _stateDirty = true;
            if (reason != ExtinguisherStopReason.Release)
            {
                Plugin.Log?.LogDebug(
                    $"{LogPrefix}{(_weapon != null && _weapon.IsSpawned ? _weapon.NetworkObjectId.ToString() : "?")} " +
                    $"spray stopped: {reason}");
            }
        }

        private void ServerBroadcast(float now)
        {
            _stateDirty = false;
            _nextHeartbeatAt = ExtinguisherRules.NextHeartbeat(_serverSpraying, now);
            ExtinguisherNet.PublishState(this);
        }

        /// <summary>Server: the State to publish (<see cref="ExtinguisherNet.PublishState"/>).</summary>
        internal bool TryGetPublishedState(out ulong weaponNetworkObjectId, out ExtinguisherSnapshot snapshot)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
            {
                weaponNetworkObjectId = 0;
                snapshot = default;
                return false;
            }

            weaponNetworkObjectId = weapon.NetworkObjectId;
            snapshot = new ExtinguisherSnapshot
            {
                ChargeUnits = weapon.Magazine,
                Spraying = _serverSpraying,
                Origin = ToRules(_serverOrigin),
                Direction = ToRules(_serverDirection),
            };
            return true;
        }

        /// <summary>
        /// The stop reason for a holder the server judged invalid without a hook reaching this
        /// extinguisher: no holder left is a drop, a dead holder a death, an uncontrolled one has
        /// disconnected; anything else (pocketed, switched away, handed over) is HolderInvalid.
        /// </summary>
        private static ExtinguisherStopReason HolderLostReason(PlayerControllerB holder)
        {
            if (holder == null)
                return ExtinguisherStopReason.Drop;
            if (holder.isPlayerDead)
                return ExtinguisherStopReason.Death;
            if (!holder.isPlayerControlled)
                return ExtinguisherStopReason.Disconnect;
            return ExtinguisherStopReason.HolderInvalid;
        }

        // -----------------------------------------------------------------------------------------
        // Sweep (server)
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Server, every <see cref="ExtinguisherRules.SweepIntervalSeconds"/> while spraying: the
        /// flame thrower's two enemy passes (every Enemies-layer collider in the cone's bounding
        /// capsule, then the live enemy list for a creature with none) and the players in the cone.
        /// An enemy is slowed and doused; a player is doused and blinded, never slowed. Nothing is damaged
        /// or healed, and nothing makes noise for the AI: the flame thrower's stream makes none.
        /// </summary>
        private void Sweep(PlayerControllerB holder)
        {
            Vector3 origin = _serverOrigin;
            Vector3 direction = _serverDirection;
            float range = RangeMetres;
            ExtinguisherVec3 ruleOrigin = ToRules(origin);
            ExtinguisherVec3 ruleDirection = ToRules(direction);

            SweepEnemies.Clear();
            try
            {
                SweepEnemiesByCollider(origin, direction, range, ruleOrigin, ruleDirection);
                SweepSpawnedEnemies(origin, range, ruleOrigin, ruleDirection);
                SweepPlayers(holder, origin, range, ruleOrigin, ruleDirection);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Extinguisher.sweep", 30))
                    Plugin.Log?.LogWarning(
                        $"{LogPrefix}cone sweep failed: {e.Message}; that sweep slows, douses and blinds " +
                        "nothing; check for a modded enemy in the spray.");
            }
            finally
            {
                SweepEnemies.Clear();
            }
        }

        private static void SweepEnemiesByCollider(
            Vector3 origin, Vector3 direction, float range, ExtinguisherVec3 ruleOrigin, ExtinguisherVec3 ruleDirection)
        {
            int count = Physics.OverlapCapsuleNonAlloc(
                origin, origin + direction * range, ExtinguisherRules.EndRadiusFor(range), SweepColliders,
                EnemiesLayerMask(), QueryTriggerInteraction.Collide);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    Collider collider = SweepColliders[i];
                    if (collider == null)
                        continue;

                    EnemyAI enemy = FlamethrowerStreamDriver.ResolveEnemyFromCollider(collider);
                    if (enemy == null || enemy.isEnemyDead || SweepEnemies.Contains(enemy))
                        continue;

                    // The collider's point nearest the cone axis, allowing the point-blank zone behind muzzle.
                    float along = Mathf.Clamp(
                        Vector3.Dot(collider.bounds.center - origin, direction),
                        -ExtinguisherRules.PointBlankTolerance, range);
                    Vector3 point = FlamethrowerStreamDriver.ClosestPointOnCollider(collider, origin + direction * along);
                    if (!AcceptsPoint(origin, point, enemy, range, ruleOrigin, ruleDirection))
                        continue;

                    SweepEnemies.Add(enemy);
                    HitEnemy(enemy);
                }
            }
            finally
            {
                for (int i = 0; i < count; i++)
                    SweepColliders[i] = null;
            }
        }

        /// <summary>The second pass, one point per creature the collider pass did not take, for a
        /// creature with no Enemies-layer collider.</summary>
        private static void SweepSpawnedEnemies(
            Vector3 origin, float range, ExtinguisherVec3 ruleOrigin, ExtinguisherVec3 ruleDirection)
        {
            RoundManager round = RoundManager.Instance;
            List<EnemyAI> spawned = round != null ? round.SpawnedEnemies : null;
            if (spawned == null)
                return;

            for (int i = 0; i < spawned.Count; i++)
            {
                EnemyAI enemy = spawned[i];
                if (enemy == null || enemy.isEnemyDead || !SweepEnemies.Add(enemy))
                    continue;

                if (AcceptsPoint(origin, EnemyFallbackPoint(enemy), enemy, range, ruleOrigin, ruleDirection))
                    HitEnemy(enemy);
            }
        }

        /// <summary>Every controlled, living player but the holder whose feet, chest or eye is in
        /// the cone and in sight of the nozzle is doused and, while the host's <c>Blind Enabled</c>
        /// is on, blinded (#675, W7-X2). Players are never slowed.</summary>
        private static void SweepPlayers(
            PlayerControllerB holder, Vector3 origin, float range, ExtinguisherVec3 ruleOrigin, ExtinguisherVec3 ruleDirection)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || player == holder || !player.isPlayerControlled || player.isPlayerDead)
                    continue;

                Vector3 feet = player.transform.position;
                Camera camera = player.gameplayCamera;
                if (AcceptsPoint(origin, feet + Vector3.up * PlayerFeetHeight, null, range, ruleOrigin, ruleDirection)
                    || AcceptsPoint(origin, feet + Vector3.up * PlayerChestHeight, null, range, ruleOrigin, ruleDirection)
                    || (camera != null
                        && AcceptsPoint(origin, camera.transform.position, null, range, ruleOrigin, ruleDirection)))
                {
                    ExtinguisherDouse.HostMarkPlayer(player);
                    ExtinguisherBlind.HostMark(player, holder, origin);
                }
            }
        }

        /// <summary>Inside the cone and in sight of the nozzle (the occlusion ray only runs for a
        /// point inside). Callers have already refused the dead.</summary>
        private static bool AcceptsPoint(
            Vector3 origin, Vector3 point, EnemyAI target, float range, ExtinguisherVec3 ruleOrigin, ExtinguisherVec3 ruleDirection)
        {
            bool inside = ExtinguisherRules.IsInsideCone(ruleOrigin, ruleDirection, ToRules(point), range);
            bool occluded = inside && FlamethrowerStreamDriver.IsWorldOccluded(origin, point, target);
            return ExtinguisherRules.AcceptsTarget(inside, occluded, alive: true);
        }

        private static void HitEnemy(EnemyAI enemy)
        {
            ExtinguisherSlow.HostMark(enemy);
            ExtinguisherMonsterBlind.HostMark(enemy);
            ExtinguisherDouse.HostMarkEnemy(enemy);
        }

        /// <summary>The flame thrower's one-point fallback: the first enabled overlap collider's
        /// centre, else the body plus <see cref="EnemyFallbackHeight"/>.</summary>
        private static Vector3 EnemyFallbackPoint(EnemyAI enemy)
        {
            Collider[] colliders = enemy.overlapColliders;
            if (colliders != null)
            {
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider collider = colliders[i];
                    if (collider != null && collider.enabled)
                        return collider.bounds.center;
                }
            }
            return enemy.transform.position + Vector3.up * EnemyFallbackHeight;
        }

        private static int EnemiesLayerMask()
        {
            if (_enemiesLayerMask == 0)
            {
                _enemiesLayerMask = LayerMask.GetMask("Enemies");
                if (_enemiesLayerMask == 0)
                    _enemiesLayerMask = 1 << 19;
            }
            return _enemiesLayerMask;
        }

        // -----------------------------------------------------------------------------------------
        // Client state
        // -----------------------------------------------------------------------------------------

        /// <summary>Client: a sanitised State from the server
        /// (<see cref="ExtinguisherRules.SanitizeSnapshot"/>). Kept until <see cref="Initialize"/>
        /// when it arrives first.</summary>
        internal void OnStateReceived(ExtinguisherSnapshot snapshot)
        {
            if (_weapon == null)
            {
                _pendingState = snapshot;
                _hasPendingState = true;
                return;
            }

            ApplyState(snapshot);
        }

        private void ApplyState(ExtinguisherSnapshot snapshot)
        {
            // The server's state is its own; it never takes one.
            if (IsServerPeer())
                return;

            _weapon.Magazine = snapshot.ChargeUnits;
            _replicatedSpraying = snapshot.Spraying;
            if (snapshot.Direction.SqrMagnitude > 0f)
                _replicatedDirection = new Vector3(snapshot.Direction.X, snapshot.Direction.Y, snapshot.Direction.Z);

            // The holder follows the server: its start is confirmed by a spraying State, and once
            // confirmed, a stopped one ends the hold (empty, aim timeout, any server stop).
            if (_localSpraying && _startSent)
            {
                if (snapshot.Spraying)
                    _confirmed = true;
                else if (_confirmed)
                    ResetLocalInput();
            }
        }

        // -----------------------------------------------------------------------------------------
        // Frame
        // -----------------------------------------------------------------------------------------

        private void Update()
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            bool isLocalHolder = holder != null && local != null && holder == local;
            bool isServer = IsServerPeer();
            float now = Time.unscaledTime;

            // Input first, so the host's own Aim lands before its server tick reads the aim age.
            if (_localSpraying)
                OwnerUpdate(holder, isLocalHolder, isServer, now);
            if (isServer)
                ServerUpdate(holder, now);
        }

        private void LateUpdate()
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || _effects == null)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            bool isLocalHolder = holder != null && local != null && holder == local;
            bool equipped = holder != null && weapon.isHeld && !weapon.isPocketed && !holder.isPlayerDead;
            bool present = equipped && weapon.IsSpawned && PresentedSpraying(isLocalHolder);

            if (present != _presented)
            {
                // A spray that starts after the range in use changed (a lobby's host settings) is
                // drawn at the new range, once the last cloud has faded.
                if (present && !_effects.IsActive && RangeMetres != _effectsRange)
                {
                    _effects.Dispose();
                    BuildEffects();
                }
                _presented = present;
                _effects.SetSpraying(present);
            }

            ApplySprayAnimation(holder, isLocalHolder ? holder : null, present);

            SetCrosshair(isLocalHolder && present);

            if (present)
            {
                ResolveNozzle(holder, out Transform anchor, out Vector3 nozzle);
                Vector3 aim = PresentationDirection(holder, isLocalHolder);
                _effects.UpdatePose(anchor, nozzle, BlendWithNozzle(aim, anchor));
            }

            _effects.Tick(Time.deltaTime);
        }

        /// <summary>Builds the spray presentation at the range in use.</summary>
        private void BuildEffects()
        {
            _effectsRange = RangeMetres;
            _effects = new ExtinguisherSprayEffects(
                this, _effectsRange, ExtinguisherRules.EndRadiusFor(_effectsRange), Tuning.SprayDensity);
        }

        /// <summary>The server presents its own spray; the holder's client its hold while the server
        /// confirms it or its answer is still on the way; every other client the replicated spray.</summary>
        private bool PresentedSpraying(bool isLocalHolder)
        {
            if (IsServerPeer())
                return _serverSpraying;
            if (isLocalHolder)
                return _localSpraying && _startSent
                    && (_replicatedSpraying || Time.unscaledTime - _startSentAt < OwnerPredictionSeconds);
            return _replicatedSpraying;
        }

        /// <summary>The local holder's own view; else the server's aim on the server and the
        /// replicated one on a client.</summary>
        private Vector3 PresentationDirection(PlayerControllerB holder, bool isLocalHolder)
        {
            if (isLocalHolder)
            {
                Camera camera = holder.gameplayCamera;
                if (camera != null)
                    return camera.transform.forward;
            }

            return IsServerPeer() ? _serverDirection : _replicatedDirection;
        }

        /// <summary>
        /// The cloud's drawn direction on this peer: the aim <see cref="PresentationDirection"/> chose, blended
        /// toward the nozzle model's forward by the catalog's <c>SprayFollowsNozzle</c>. Presentation only:
        /// the host's sweep, the Use/Aim messages and the State payload keep the raw aim. With no landmark or
        /// no nozzle anchor on screen the aim is used as is.
        /// </summary>
        private Vector3 BlendWithNozzle(Vector3 aim, Transform nozzleAnchor)
        {
            if (nozzleAnchor == null || _landmarks == null)
                return aim;
            Vector3 nozzleForward = nozzleAnchor.TransformDirection(_landmarks.MuzzleForward);
            ExtinguisherVec3 blended = ExtinguisherRules.BlendSprayDirection(
                ToRules(aim), ToRules(nozzleForward), Tuning.SprayFollowsNozzle);
            return new Vector3(blended.X, blended.Y, blended.Z);
        }

        /// <summary>What a stop does with the holder's spray bools (<see cref="StopSprayAnimation"/>).</summary>
        private enum SprayAnimationStop
        {
            /// <summary>Despawn, a round boundary (round start, ship leave, end of game) and destroy:
            /// both false at once, since this extinguisher may see no later frame. None of them runs
            /// inside an item switch.</summary>
            Now,
            /// <summary>Holder lost (pocket, drop, death), from inside vanilla's
            /// <c>SwitchToItemSlot</c> or <c>DiscardItem</c>: the first-person false at once
            /// (<see cref="WeaponFirstPersonAnimation.SetContinuousFiring"/> writes only a live session
            /// for this extinguisher and never starts one), and the third-person false from the next
            /// <see cref="LateUpdate"/>, once the vanilla call has finished. A third-person write ticks
            /// the player's third-person session, and inside the switch that tick would restart the
            /// session the switch has just stopped, on the item being pocketed.</summary>
            ThirdPersonNextFrame,
            /// <summary>Disconnect: nothing is written, because the animation systems drop their own
            /// state for the session that is going away. Both bools count as false afterwards, so
            /// no later stop writes either.</summary>
            Forget,
        }

        private void StopPresentation(SprayAnimationStop animation)
        {
            _presented = false;
            if (_effects != null)
                _effects.StopImmediate();
            StopSprayAnimation(animation);
        }

        /// <summary>
        /// The spray bools follow <paramref name="spraying"/>, the value the cloud was given: third
        /// person for the holder on every peer (<see cref="WeaponThirdPersonAnimation.OnNativeContinuousState"/>
        /// records it per player and replays it into a session that starts later), first person
        /// for the local holder only (<paramref name="localHolder"/> is null on every other peer, and
        /// <see cref="WeaponFirstPersonAnimation.SetContinuousFiring"/> writes only the local
        /// player's session for this extinguisher). Each is written when it differs from the last
        /// write, and again every <see cref="SprayAnimationReassertSeconds"/> while spraying. A
        /// holder this peer never saw spray gets no write: a missing third-person record already
        /// reads false, and a false write would replace the record another weapon keeps for that
        /// player. A holder that changes or is lost after a true is told false, since the
        /// third-person record would replay that true into the player's next session with this
        /// extinguisher.
        /// </summary>
        private void ApplySprayAnimation(PlayerControllerB holder, PlayerControllerB localHolder, bool spraying)
        {
            Y4NGZWeaponBase weapon = _weapon;
            float now = Time.time;
            bool reassert = spraying && now >= _nextSprayAnimationAt;
            if (reassert)
                _nextSprayAnimationAt = now + SprayAnimationReassertSeconds;

            if (holder != _tpHolder)
            {
                if (_tpHolder != null && _tpSpraying)
                    WeaponThirdPersonAnimation.OnNativeContinuousState(weapon, _tpHolder, false);
                _tpHolder = holder;
                _tpSpraying = false;
            }

            if (holder != null && (spraying != _tpSpraying || reassert))
            {
                WeaponThirdPersonAnimation.OnNativeContinuousState(weapon, holder, spraying);
                _tpSpraying = spraying;
            }

            if (localHolder != _fpHolder)
            {
                if (_fpHolder != null && _fpSpraying)
                    WeaponFirstPersonAnimation.SetContinuousFiring(weapon, _fpHolder, false);
                _fpHolder = localHolder;
                _fpSpraying = false;
            }

            if (localHolder != null && (spraying != _fpSpraying || reassert))
            {
                WeaponFirstPersonAnimation.SetContinuousFiring(weapon, localHolder, spraying);
                _fpSpraying = spraying;
            }
        }

        /// <summary>
        /// The spray bools false as <paramref name="stop"/> says, for the players they were last
        /// written true for: a drop, a death or a despawn may already have moved
        /// <c>playerHeldBy</c> on. The players are kept, so a false left to the next frame
        /// (<see cref="SprayAnimationStop.ThirdPersonNextFrame"/>) still reaches them through
        /// <see cref="ApplySprayAnimation"/>. Nothing is called on a destroyed weapon or player.
        /// </summary>
        private void StopSprayAnimation(SprayAnimationStop stop)
        {
            Y4NGZWeaponBase weapon = _weapon;
            bool write = stop != SprayAnimationStop.Forget && weapon != null;
            if (write && _fpSpraying && _fpHolder != null)
                WeaponFirstPersonAnimation.SetContinuousFiring(weapon, _fpHolder, false);
            _fpSpraying = false;
            _nextSprayAnimationAt = 0f;

            if (stop == SprayAnimationStop.ThirdPersonNextFrame)
                return;

            if (write && _tpSpraying && _tpHolder != null)
                WeaponThirdPersonAnimation.OnNativeContinuousState(weapon, _tpHolder, false);
            _tpSpraying = false;
        }

        /// <summary>The flame thrower's reticle signal, while the local holder's spray shows.</summary>
        private void SetCrosshair(bool on)
        {
            if (on == _crosshairOn)
                return;

            _crosshairOn = on;
            CrosshairSignals.SetContinuousStream(on);
        }

        private void ReleaseCrosshair()
        {
            if (_crosshairOn)
                SetCrosshair(false);
        }

        // -----------------------------------------------------------------------------------------
        // Nozzle and aim
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The nozzle on the model this viewer has on screen (<see cref="WeaponVisualBore"/>: the
        /// local holder's first-person prop while it is active, else the world model's visual root),
        /// the landmark <c>MuzzlePosition</c> on that host; the holder's eye when neither resolves.
        /// The host is looked up every <see cref="BoreResolveIntervalSeconds"/> or when the holder
        /// changes or it is destroyed; the point is recomputed every call.
        /// </summary>
        private void ResolveNozzle(PlayerControllerB holder, out Transform anchor, out Vector3 nozzle)
        {
            float now = Time.unscaledTime;
            if (holder != _boreHolder || now >= _nextBoreResolveAt || (_boreValid && _boreHost == null))
            {
                _boreHolder = holder;
                _nextBoreResolveAt = now + BoreResolveIntervalSeconds;
                Transform host = null;
                _boreValid = _landmarks != null
                    && WeaponVisualBore.TryResolve(
                        gameObject, _landmarks, _weapon, holder,
                        out _, out _, out host, out _, out _)
                    && host != null;
                _boreHost = _boreValid ? host : null;
            }

            if (_boreValid && _boreHost != null)
            {
                anchor = _boreHost;
                nozzle = _boreHost.TransformPoint(_landmarks.MuzzlePosition);
                return;
            }

            anchor = null;
            nozzle = holder != null ? EyeOf(holder) : transform.position;
        }

        private void ForgetBore()
        {
            _boreHost = null;
            _boreValid = false;
            _boreHolder = null;
            _nextBoreResolveAt = 0f;
        }

        /// <summary>The holder's Use/Aim: the nozzle as the holder sees it, and its view direction.</summary>
        private void ResolveAim(PlayerControllerB holder, out Vector3 origin, out Vector3 direction)
        {
            ResolveNozzle(holder, out _, out origin);
            Camera camera = holder.gameplayCamera;
            direction = camera != null ? camera.transform.forward : holder.transform.forward;
        }

        /// <summary>A player's eye: the gameplay camera, else the body plus
        /// <see cref="EyeFallbackHeight"/>. On the server, where it sees the holder's eye.</summary>
        private static Vector3 EyeOf(PlayerControllerB player)
        {
            Camera camera = player.gameplayCamera;
            return camera != null
                ? camera.transform.position
                : player.transform.position + Vector3.up * EyeFallbackHeight;
        }

        // -----------------------------------------------------------------------------------------
        // HUD
        // -----------------------------------------------------------------------------------------

        /// <summary>The charge as the REV-style meter (headed TANK) while the local player holds this
        /// extinguisher equipped; false otherwise, so the HUD shows nothing for one someone else
        /// holds. The chainsaw's guard.</summary>
        public bool TryGetHudReadout(out ChainsawHudReadout readout)
        {
            Y4NGZWeaponBase weapon = _weapon;
            PlayerControllerB holder = weapon != null ? weapon.playerHeldBy : null;
            if (holder == null || holder != LocalPlayerLookup.Resolve() || !weapon.isHeld || weapon.isPocketed
                || holder.isPlayerDead)
            {
                readout = default;
                return false;
            }

            int units = weapon.Magazine;
            readout = new ChainsawHudReadout
            {
                State = ChainsawHudState.Running,
                Fill01 = ExtinguisherRules.Fill01(units),
                Percent = ExtinguisherRules.Percent(units),
            };
            return true;
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        private bool HolderValid(PlayerControllerB holder) => Y4NGZWeaponBase.IsValidHolder(_weapon, holder);

        private bool IsServerAuthority() => Y4NGZWeaponBase.IsServerAuthority(_weapon);

        private static bool IsServerPeer()
        {
            NetworkManager manager = NetworkManager.Singleton;
            return manager != null && manager.IsServer;
        }

        private static ExtinguisherVec3 ToRules(Vector3 v) => new ExtinguisherVec3(v.x, v.y, v.z);

        /// <summary>Server: one line per weapon per second at most, so a spammed or forged Use cannot
        /// flood the log. A holder refusal goes through the shared ownership diagnostic.</summary>
        private void LogRefusal(ExtinguisherUseVerdict verdict, ulong senderClientId, bool spraying)
        {
            if (Time.unscaledTime < _nextRefusalLog)
                return;

            _nextRefusalLog = Time.unscaledTime + 1f;
            if (verdict == ExtinguisherUseVerdict.NotHolder || verdict == ExtinguisherUseVerdict.HolderInvalid)
            {
                WeaponHolderReconciliation.LogRejectedUse(
                    _weapon, senderClientId,
                    verdict == ExtinguisherUseVerdict.NotHolder ? "extinguisher-not-holder" : "extinguisher-holder-invalid");
                return;
            }

            Plugin.Log?.LogDebug(
                $"{LogPrefix}{_weapon.NetworkObjectId} refused {(spraying ? "start" : "stop")} from {senderClientId}: {verdict}");
        }
    }
}
