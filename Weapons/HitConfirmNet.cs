using System;
using BetterArmory;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The hit confirm message (#675 W8-K): server to the attacker's own client only,
    /// <see cref="HitConfirmRules.Message"/>, ReliableSequenced, payload <c>byte kind, int force</c>
    /// (<see cref="HitConfirmRules.PayloadBytes"/>, 5 bytes). Cosmetic: it pulses the attacker's hit
    /// marker through <see cref="CombatReticleHostBridge.PulseHit"/> for hits the host resolves with
    /// <c>EnemyAI.HitEnemy</c> (melee, chainsaw, fire, a remote shooter's pellets), which never reach
    /// the attacker's <c>HitEnemyOnLocalClient</c> postfix. No RPCs and no NetworkVariables, for the
    /// reason <see cref="Y4NGZWeaponNet"/> gives: nothing in this assembly is weaved.
    ///
    /// The host never messages itself: <see cref="HitConfirmRules.Decide"/> pulses a host attacker
    /// directly and sends a connected remote attacker one message, at most one confirm per attacker
    /// per <see cref="HitConfirmRules.MinIntervalSeconds"/>. A receiver takes the message from the
    /// server only (anything else is dropped with a rate-limited log) and ignores it on the server;
    /// a short payload, an unknown kind or a force of 0 or less is dropped as malformed; the pulse
    /// runs only when Combat Feedback is enabled (<see cref="HitConfirmRules.ShouldPulseOnReceive"/>).
    ///
    /// Nothing persistent: no late-join replay and no round-reset state. The only state is the host's
    /// debounce map, transient, cleared on <see cref="Reset"/> (disconnect).
    /// </summary>
    internal static class HitConfirmNet
    {
        private const string LogPrefix = "[HitConfirm] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.HitConfirmNet", LogPrefix, "malformed {0}");

        // Server: when each attacker's last confirm went out, for the minimum interval.
        private static readonly HitConfirmDebounce Debounce = new HitConfirmDebounce(HitConfirmRules.MinIntervalSeconds);

        private static float _nextConfirmFailureLog;
        private static bool _invalidPayloadLogged;

        /// <summary>Idempotent; chained from <see cref="Y4NGZWeaponNet.RegisterHandlers"/> like
        /// <see cref="ExtinguisherSlowNet.RegisterHandlers"/>, so the confirm binds at every hook the
        /// weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "message handler registration failed: ", messaging =>
            {
                messaging.RegisterNamedMessageHandler(HitConfirmRules.Message, OnHitConfirm);
                Plugin.Log?.LogInfo(LogPrefix + "named-message handler registered.");
            });
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers, and forget every
        /// attacker's last confirm.</summary>
        internal static void Reset()
        {
            Channel.Reset();
            Debounce.Clear();
        }

        /// <summary>
        /// Server only. Melee, chainsaw and fire hit sites. A host attacker pulses directly (no
        /// loopback message); a connected remote attacker is sent the confirm.
        /// </summary>
        internal static void ServerConfirm(PlayerControllerB attacker, HitConfirmKind kind, int force)
        {
            Confirm(attacker, kind, force, false);
        }

        /// <summary>
        /// Server only. Ballistic pellet site: confirms a remote shooter only, because a host shooter
        /// was already pulsed by the <c>HitEnemyOnLocalClient</c> postfix.
        /// </summary>
        internal static void ServerConfirmRemoteShooter(PlayerControllerB attacker, HitConfirmKind kind, int force)
        {
            Confirm(attacker, kind, force, true);
        }

        private static void Confirm(PlayerControllerB attacker, HitConfirmKind kind, int force, bool localPulsedByVanillaHook)
        {
            // A hit marker must never break the damage code that calls this.
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                // Decide skips off the server anyway, and ConnectedClients throws there.
                if (manager == null || !manager.IsServer)
                    return;

                bool attackerKnown = attacker != null;
                ulong attackerClientId = attackerKnown ? attacker.actualClientId : 0UL;
                PlayerControllerB local = attackerKnown ? LocalPlayerLookup.Resolve() : null;
                var context = new HitConfirmContext
                {
                    IsServer = manager.IsServer,
                    LocalClientId = manager.LocalClientId,
                    AttackerKnown = attackerKnown,
                    AttackerControlled = attackerKnown && attacker.isPlayerControlled,
                    AttackerDead = attackerKnown && attacker.isPlayerDead,
                    AttackerIsLocalPlayer = attackerKnown && local != null && attacker == local,
                    AttackerClientId = attackerClientId,
                    AttackerConnected = attackerKnown && manager.ConnectedClients.ContainsKey(attackerClientId),
                    Force = force,
                    LocalPulsedByVanillaHook = localPulsedByVanillaHook,
                };

                HitConfirmDecision decision = HitConfirmRules.Decide(in context, Debounce, Time.unscaledTime);
                if (decision.Route == HitConfirmRoute.PulseLocal)
                {
                    if (Plugin.CombatFeedbackEnabled != null && Plugin.CombatFeedbackEnabled.Value)
                        CombatReticleHostBridge.PulseHit();
                }
                else if (decision.Route == HitConfirmRoute.SendToAttacker)
                {
                    Send(manager, decision.TargetClientId, kind, force);
                }
            }
            catch (Exception e)
            {
                if (Time.unscaledTime >= _nextConfirmFailureLog)
                {
                    _nextConfirmFailureLog = Time.unscaledTime + 2f;
                    Plugin.Log?.LogWarning(LogPrefix + "confirm failed: " + e.Message);
                }
            }
        }

        private static void Send(NetworkManager manager, ulong clientId, HitConfirmKind kind, int force)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            // Decide already refused a non-positive force; an unknown kind is a caller bug.
            if (!HitConfirmRules.IsValidPayload((byte)kind, force))
            {
                if (!_invalidPayloadLogged)
                {
                    _invalidPayloadLogged = true;
                    Plugin.Log?.LogError(LogPrefix + "invalid payload kind=" + (byte)kind + " force=" + force + "; not sent.");
                }
                return;
            }

            var writer = new FastBufferWriter(HitConfirmRules.PayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe((byte)kind);
                writer.WriteValueSafe(force);
                if (!Channel.HasExpectedSize(writer, HitConfirmRules.PayloadBytes, "confirm"))
                    return;
                messaging.SendNamedMessage(HitConfirmRules.Message, clientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.HitConfirmNet.send", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "confirm to client " + clientId + " failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnHitConfirm(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "confirm"))
                    return;

                // The host pulses its own hits directly and never messages itself.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                if (!reader.TryBeginRead(HitConfirmRules.PayloadBytes))
                {
                    Channel.LogMalformed("confirm", senderClientId, "payload shorter than " + HitConfirmRules.PayloadBytes + " bytes");
                    return;
                }

                reader.ReadValue(out byte kind);
                reader.ReadValue(out int force);

                bool payloadValid = HitConfirmRules.IsValidPayload(kind, force);
                if (!payloadValid)
                {
                    Channel.LogMalformed("confirm", senderClientId, "kind=" + kind + " force=" + force);
                    return;
                }

                bool combatFeedbackEnabled = Plugin.CombatFeedbackEnabled != null && Plugin.CombatFeedbackEnabled.Value;
                if (HitConfirmRules.ShouldPulseOnReceive(
                        senderClientId == NetworkManager.ServerClientId, manager.IsServer, payloadValid, combatFeedbackEnabled))
                {
                    CombatReticleHostBridge.PulseHit();
                }
            }
            catch (Exception e)
            {
                Channel.LogMalformed("confirm", senderClientId, e.Message);
            }
        }
    }
}
