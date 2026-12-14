using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// A melee swing weapon's runtime (#675), on the weapon's prefab next to its
    /// <see cref="Y4NGZWeaponBase"/> (<see cref="NativeWeaponRegistry"/> adds it for
    /// <see cref="WeaponFireMode.MeleeSwing"/>). Every decision is <see cref="MeleeSwingRules"/>';
    /// this class owns the Unity half: input, presentation, audio, the host's one hit sweep and
    /// the transport (<see cref="MeleeSwingNet"/>).
    ///
    /// <b>Authority.</b> The host decides everything. The holder's client gates its own presses
    /// (<see cref="MeleeSwingRules.OwnerTryStart"/>), plays its own swing at once and asks the
    /// server; the server judges the request against the holder it sees, keeps the cadence and
    /// the one pending hit, and at the clip's contact frame sweeps from the holder's eyes as they
    /// are then. Damage goes through vanilla's hit RPCs; every peer draws the impact from the Hit
    /// message. A host holding the weapon is the server: its press reaches the server path
    /// directly.
    ///
    /// <b>Late join.</b> Nothing to restore: a swing lives under a second, the cadence and the
    /// enemy-force carry are server-only, and round boundaries reset both.
    ///
    /// <b>Audio (#722 W7-S).</b> A weapon with a <see cref="MeleeImpactAudioRules"/> set plays its
    /// own swing, creature and surface clips; every peer picks each take and pitch from the
    /// weapon's NetworkObjectId and the swing serial already on every message, so the holder, the
    /// host and every remote hear the same sound with no new field on the wire.
    /// </summary>
    internal sealed class MeleeSwingDriver : MonoBehaviour
    {
        /// <summary>The swing's 3D source is audible to this many metres, as the chainsaw's.</summary>
        private const float AudioMaxDistance = 30f;
        /// <summary>The sweep's scratch size: one swing reaches at most this many colliders.</summary>
        private const int MaxSweepHits = 64;
        private static int _meleeEnemyLayerMask;

        /// <summary>Every initialised, not yet despawned driver, for <see cref="CancelAll"/>.</summary>
        private static readonly List<MeleeSwingDriver> Live = new List<MeleeSwingDriver>();

        // Sweep scratch, shared by every driver (the sweep runs on the main thread, one weapon at a
        // time); reference slots are cleared after every sweep.
        private static readonly RaycastHit[] SweepHits = new RaycastHit[MaxSweepHits];
        private static readonly List<MeleeCandidate> Candidates = new List<MeleeCandidate>(MaxSweepHits);
        private static readonly Collider[] CandidateColliders = new Collider[MaxSweepHits];
        private static readonly EnemyAI[] CandidateEnemies = new EnemyAI[MaxSweepHits];
        private static readonly PlayerControllerB[] CandidatePlayers = new PlayerControllerB[MaxSweepHits];
        private static readonly Vector3[] CandidatePoints = new Vector3[MaxSweepHits];
        private static readonly Vector3[] CandidateNormals = new Vector3[MaxSweepHits];

        // Vanilla Shovel clips, the declared fallback when a weapon has no audio set or its own clip
        // does not resolve (#722 W7-S). Latched only on success, so a missing Shovel prefab is
        // retried on the next swing, not on every frame.
        private static AudioClip _shovelSwingClip;
        private static AudioClip[] _shovelHitClips;
        private static bool _shovelClipsResolved;
        private static bool _shovelMissingLogged;

        // Vanilla KnifeItem clips, read by name for the sets that name one (#722 W7-S) and never
        // copied. Latched only on success, as the Shovel's.
        private static AudioClip[] _knifeSwingClips;
        private static AudioClip[] _knifeHitClips;
        private static bool _knifeClipsResolved;
        private static bool _knifeMissingLogged;
        private static bool _knifeClipNameMissingLogged;

        private Y4NGZWeaponBase _weapon;
        /// <summary>Swings only.</summary>
        private AudioSource _audio;
        /// <summary>Creature and player hits only, so a hit's pitch never re-pitches a swing still
        /// playing on <see cref="_audio"/> (#722 W7-S).</summary>
        private AudioSource _hitAudio;
        private readonly MeleeSwingServerState _server = new MeleeSwingServerState();
        private readonly MeleeSwingOwnerState _owner = new MeleeSwingOwnerState();
        /// <summary>The weapon's own swing and creature clips in its set's order, null where a ref
        /// missed (<see cref="ResolveAudio"/>).</summary>
        private MeleeAudioSet _audioSet;
        private AudioClip[] _swingClips;
        private AudioClip[] _creatureClips;
        private bool _audioResolved;
        private bool _missingProfileLogged;
        /// <summary>Server: refusals log at most once a second per weapon.</summary>
        private float _nextRefusalLog;
        /// <summary>Server: validated aim direction sent by a remote holder at swing press, kept as a
        /// fallback when the host's lagged copy of their camera pitch misses at contact time (BetterArmory#11).</summary>
        private bool _hasRemoteRequestForward;
        private Vector3 _remoteRequestForward;

        private MeleeSwingProfile Profile
        {
            get
            {
                WeaponConfig config = _weapon != null ? _weapon.Config : null;
                MeleeSwingProfile profile = config != null ? config.MeleeSwing : null;
                if (profile == null && _weapon != null && !_missingProfileLogged)
                {
                    _missingProfileLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZMelee] {_weapon.ConfigId} is a melee swing weapon without a swing profile; it cannot swing.");
                }
                return profile;
            }
        }

        // -----------------------------------------------------------------------------------------
        // Weapon hooks (called by Y4NGZWeaponBase)
        // -----------------------------------------------------------------------------------------

        /// <summary>Once, from <see cref="Y4NGZWeaponBase.Start"/> after its prop animation is
        /// attached: joins the live set and builds the weapon's swing and hit sources.</summary>
        internal void Initialize(Y4NGZWeaponBase weapon)
        {
            if (weapon == null || _weapon != null)
                return;

            _weapon = weapon;
            if (!Live.Contains(this))
                Live.Add(this);

            _audio = CreateSource(weapon.gameObject);
            _hitAudio = CreateSource(weapon.gameObject);
        }

        /// <summary>Configured like the chainsaw's sources: 3D, linear rolloff, audible to 30 m, on
        /// the vanilla shotgun's mixer group like every other gun source (#473).</summary>
        private static AudioSource CreateSource(GameObject host)
        {
            AudioSource source = host.AddComponent<AudioSource>();
            source.loop = false;
            source.playOnAwake = false;
            source.spatialBlend = 1f;
            source.minDistance = 1f;
            source.maxDistance = AudioMaxDistance;
            source.rolloffMode = AudioRolloffMode.Linear;
            WeaponSoundRegistry.ApplyFoleyBusGroup(source);
            return source;
        }

        /// <summary>Every peer runs <c>EquipItem</c>, once per equip: a grab, a slot switch back or
        /// a stow restore. The owner's next variant returns to A
        /// (<see cref="MeleeSwingRules.OwnerEquipped"/>), so the first swing after an equip is the A
        /// clip (SwingL) on every peer: remotes play the variant the server publishes from the
        /// owner's request. The cadence gate and serial carry over, so a pocket cannot skip the
        /// cadence. The mixer group is applied again to both sources in case the foley bus resolved
        /// after <see cref="Initialize"/>.</summary>
        internal void OnEquipped()
        {
            MeleeSwingRules.OwnerEquipped(_owner);
            if (_audio != null)
                WeaponSoundRegistry.ApplyFoleyBusGroup(_audio);
            if (_hitAudio != null)
                WeaponSoundRegistry.ApplyFoleyBusGroup(_hitAudio);
        }

        /// <summary>Pocket, drop or death, on every peer. The server drops the pending hit and keeps
        /// the cadence (<see cref="MeleeSwingRules.Cancel"/>); a client has nothing to undo.</summary>
        internal void OnHolderLost(MeleeCancelReason reason)
        {
            if (_weapon == null || !IsServerAuthority())
                return;

            CancelPending(reason);
        }

        /// <summary>The weapon is leaving the network on this peer: forget the swing, silence both
        /// sources and leave the live set. Every peer runs this, so nothing is sent.</summary>
        internal void OnDespawned()
        {
            MeleeSwingRules.Cancel(_server, MeleeCancelReason.Despawn);
            if (_audio != null)
                _audio.Stop();
            if (_hitAudio != null)
                _hitAudio.Stop();
            Live.Remove(this);
        }

        /// <summary>
        /// Round boundaries (<see cref="Patches.MeleeSwingPatches"/>), on every peer: the server
        /// drops every pending hit (a round reset or ship leave also forgets the cadence and the
        /// force carry), and every peer's own press gate starts over on the A clip.
        /// </summary>
        internal static void CancelAll(MeleeCancelReason reason)
        {
            bool ownerReset = reason == MeleeCancelReason.RoundReset || reason == MeleeCancelReason.ShipLeave;
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                MeleeSwingDriver driver = Live[i];
                if (driver == null)
                {
                    Live.RemoveAt(i);
                    continue;
                }

                if (driver._weapon == null)
                    continue;

                if (driver.IsServerAuthority())
                    driver.CancelPending(reason);
                if (ownerReset)
                    MeleeSwingRules.OwnerReset(driver._owner);
            }
        }

        private void OnDestroy()
        {
            Live.Remove(this);
        }

        // -----------------------------------------------------------------------------------------
        // Input
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The holder's use press, from <see cref="Y4NGZWeaponBase.ItemActivate"/>. Owner only.
        /// Inside the cadence nothing happens; otherwise the swing plays here at once (first-person
        /// arms, the debug third-person body, the swing sound) and the press goes to the server with
        /// the eye and view captured now. A host applies it directly.
        /// </summary>
        internal void LocalPress()
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned || !weapon.IsOwner)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            if (holder == null || local == null || holder != local || !HolderValid(holder))
                return;

            MeleeSwingProfile profile = Profile;
            if (profile == null)
                return;

            if (!MeleeSwingRules.OwnerTryStart(_owner, profile, Time.time, out ushort serial, out byte variant))
                return;

            try
            {
                WeaponFirstPersonAnimation.PlayMeleeSwing(
                    weapon, holder, MeleeSwingRules.ResolveTrigger(profile.FpSwingTrigger, profile.AlternateClips, variant));
                WeaponThirdPersonAnimation.PlayMeleeSwing(
                    weapon, holder, MeleeSwingRules.ResolveTrigger(profile.TpSwingTrigger, profile.AlternateClips, variant));
                PlaySwingSound(serial);
            }
            catch (Exception e)
            {
                // Cosmetic; the press must still reach the server.
                LogPresentationFailure(e);
            }

            ResolveView(holder, out Vector3 eye, out Vector3 forward, out _);
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsServer)
                ServerOnRequest(holder.actualClientId, serial, variant, eye, forward);
            else
                MeleeSwingNet.SendSwing(weapon.NetworkObjectId, serial, variant, eye, forward);
        }

        // -----------------------------------------------------------------------------------------
        // Server
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Server: one swing request, from <see cref="MeleeSwingNet"/> or the host's own press. The
        /// sender must be the current holder (<c>actualClientId</c>, the Netcode id a named message
        /// carries; the 0-3 <c>playerClientId</c> diverges after a rejoin) and its eye must lie near
        /// where the server sees the holder's. An accepted swing starts the cadence, schedules its
        /// hit <see cref="MeleeSwingProfile.ContactSeconds"/> later on this clock, plays on this
        /// peer unless the host is the holder, and is announced to everyone else.
        /// </summary>
        internal void ServerOnRequest(ulong senderClientId, ushort serial, byte variant, Vector3 eye, Vector3 forward)
        {
            Y4NGZWeaponBase weapon = _weapon;
            NetworkManager manager = NetworkManager.Singleton;
            if (weapon == null || !weapon.IsSpawned || manager == null || !manager.IsServer)
                return;

            MeleeSwingProfile profile = Profile;
            if (profile == null)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            bool senderIsHolder = holder != null && holder.actualClientId == senderClientId;
            bool holderValid = HolderValid(holder);
            bool aimValid = false;
            if (holder != null)
            {
                ResolveView(holder, out Vector3 serverEye, out _, out _);
                aimValid = MeleeSwingRules.ValidateAim(ToRules(eye), ToRules(forward), ToRules(serverEye));
            }

            float now = Time.time;
            MeleeSwingVerdict verdict = MeleeSwingRules.EvaluateRequest(
                _server, profile, now, senderIsHolder, holderValid, aimValid);
            if (verdict != MeleeSwingVerdict.Accepted)
            {
                LogRefusal(verdict, senderClientId, serial);
                return;
            }

            MeleeSwingRules.Accept(_server, profile, now, serial, variant, holder.actualClientId);
            bool isRemoteHolder = holder != LocalPlayerLookup.Resolve();
            _hasRemoteRequestForward = isRemoteHolder && forward.sqrMagnitude > 1e-6f;
            _remoteRequestForward = _hasRemoteRequestForward ? forward.normalized : Vector3.forward;
            byte acceptedVariant = _server.PendingVariant;
            float acceptedServerTime = manager.ServerTime.TimeAsFloat;

            // The host's own swing already played in LocalPress; a remote holder's plays here.
            if (isRemoteHolder)
                PlayRemoteSwing(holder, profile, acceptedVariant, serial);

            MeleeSwingNet.PublishSwingState(
                weapon.NetworkObjectId, holder.actualClientId, serial, acceptedVariant, acceptedServerTime);
        }

        /// <summary>Server: lands the pending hit at its contact frame, or drops it when the holder
        /// who swung no longer can. Every other frame costs one bool test.</summary>
        private void Update()
        {
            MeleeSwingServerState server = _server;
            if (!server.HitPending || !MeleeSwingRules.IsHitDue(server, Time.time) || !IsServerAuthority())
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            if (holder == null)
            {
                CancelPending(MeleeCancelReason.HolderInvalid);
                return;
            }
            if (holder.actualClientId != server.PendingHolderClientId)
            {
                CancelPending(MeleeCancelReason.HolderChanged);
                return;
            }
            if (holder.isPlayerDead)
            {
                CancelPending(MeleeCancelReason.Death);
                return;
            }
            if (!HolderValid(holder))
            {
                CancelPending(MeleeCancelReason.HolderInvalid);
                return;
            }

            MeleeSwingProfile profile = Profile;
            ushort serial = server.PendingSerial;
            try
            {
                if (profile != null)
                    ServerPerformSweep(holder, profile, serial);
            }
            finally
            {
                _hasRemoteRequestForward = false;
                MeleeSwingRules.CompleteHit(server);
            }
        }

        /// <summary>
        /// Server, at the contact frame (D1): one sphere sweep from the holder's eyes along the view
        /// as they are now. The nearest eligible, unoccluded enemy and (when players can be hurt)
        /// player are hit, at most one of each; with neither, a world surface straight ahead takes
        /// the impact. Each applied hit is drawn here and announced to everyone else.
        /// </summary>
        private static int ResolveMeleeTargetMask(StartOfRound round)
        {
            if (_meleeEnemyLayerMask == 0)
            {
                int enemies = LayerMask.GetMask("Enemies", "EnemiesNotRendered");
                if (enemies == 0)
                    enemies = (1 << 19) | (1 << 23);
                _meleeEnemyLayerMask = enemies;
            }
            int players = round != null && round.playersMask != 0 ? round.playersMask : (1 << 3);
            return _meleeEnemyLayerMask | players;
        }

        private void ServerPerformSweep(PlayerControllerB holder, MeleeSwingProfile profile, ushort serial)
        {
            ResolveView(holder, out Vector3 eye, out Vector3 forward, out Quaternion view);
            int count = 0;
            try
            {
                StartOfRound round = StartOfRound.Instance;
                // Sweep ONLY enemy and player layers here (BetterArmory#11): MeleeSwingRules.WorldMaskFists
                // also includes Room, Colliders and MapHazards, which can fill the NonAlloc buffer in
                // cluttered interiors/ship and silently drop enemies. ServerHitWorld runs its own raycast
                // on collidersAndRoomMaskAndDefault when no creature or player is struck.
                int targetMask = ResolveMeleeTargetMask(round);
                count = RunTargetSweep(eye, forward, profile, holder, round, targetMask);
                MeleeSelection selection = MeleeSwingRules.SelectTargets(Candidates, profile.PlayerDamage > 0);

                // If a remote holder aimed cleanly at press time and the host's lagged camera pitch
                // missed at contact time (still within 60 degrees), retry along their validated direction.
                if (selection.EnemyIndex < 0 && selection.PlayerIndex < 0
                    && _hasRemoteRequestForward
                    && Vector3.Dot(forward, _remoteRequestForward) >= 0.5f)
                {
                    ClearSweepScratch(count);
                    count = RunTargetSweep(eye, _remoteRequestForward, profile, holder, round, targetMask);
                    selection = MeleeSwingRules.SelectTargets(Candidates, profile.PlayerDamage > 0);
                    if (selection.EnemyIndex >= 0 || selection.PlayerIndex >= 0)
                        forward = _remoteRequestForward;
                }

                bool hit = false;
                if (selection.EnemyIndex >= 0)
                {
                    ServerHitEnemy(selection.EnemyIndex, holder, profile, serial);
                    hit = true;
                }
                if (selection.PlayerIndex >= 0)
                {
                    ServerHitPlayer(selection.PlayerIndex, holder, eye, forward, profile, serial);
                    hit = true;
                }
                if (!hit)
                    ServerHitWorld(holder, round, eye, forward, view, profile, serial);
            }
            catch (Exception e)
            {
                // A modded creature's HitEnemy may throw; the next swing must still work.
                if (LogGate.Every("BetterArmory.Melee.sweep", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZMelee] Hit sweep failed: {e}");
            }
            finally
            {
                ClearSweepScratch(count);
            }
        }

        private static int RunTargetSweep(
            Vector3 eye, Vector3 forward, MeleeSwingProfile profile, PlayerControllerB holder, StartOfRound round, int targetMask)
        {
            int count = Physics.SphereCastNonAlloc(
                eye, profile.RadiusMetres, forward, SweepHits, profile.ReachMetres,
                targetMask, QueryTriggerInteraction.Collide);
            count = Mathf.Min(count, SweepHits.Length);
            Candidates.Clear();
            for (int i = 0; i < count; i++)
                AddCandidate(SweepHits[i], holder, round, eye, forward, profile.RadiusMetres);
            return count;
        }

        private static void ClearSweepScratch(int count)
        {
            if (count > 0)
                Array.Clear(SweepHits, 0, Mathf.Min(count, SweepHits.Length));
            int candidates = Candidates.Count;
            if (candidates > 0)
            {
                Array.Clear(CandidateColliders, 0, candidates);
                Array.Clear(CandidateEnemies, 0, candidates);
                Array.Clear(CandidatePlayers, 0, candidates);
            }
            Candidates.Clear();
        }

        /// <summary>
        /// One sweep hit reduced to a <see cref="MeleeCandidate"/>, with its collider, target, point
        /// and normal in the parallel scratch slots. Enemies and players only; anything else is the
        /// world pass's business. A target with several colliders is one candidate: the one
        /// <see cref="MeleeSwingRules.SelectTargets"/> could take, then the nearest.
        /// </summary>
        private static void AddCandidate(
            RaycastHit hit, PlayerControllerB holder, StartOfRound round, Vector3 eye, Vector3 forward, float radius)
        {
            Collider collider = hit.collider;
            if (collider == null)
                return;

            // A collider the sphere starts inside reports distance 0, a zero point and the reversed
            // sweep direction as its normal. Its point is the one nearest the start sphere's front
            // pole, a sweep radius ahead of the eye, so a target beside the holder that reaches
            // forward counts and one wholly behind the eye does not (IsBehindEye).
            bool insideAtStart = hit.distance <= 0f || hit.point == Vector3.zero;
            Vector3 probe = eye + forward * radius;
            Vector3 normal = !insideAtStart && IsUsableNormal(hit.normal) ? hit.normal.normalized : -forward;

            EnemyAI enemy = FlamethrowerStreamDriver.ResolveEnemyFromCollider(collider);
            PlayerControllerB player = null;
            if (enemy == null)
            {
                player = collider.GetComponent<PlayerControllerB>();
                if (player == null)
                    player = collider.GetComponentInParent<PlayerControllerB>();
                if (player == null)
                    return;
            }

            var candidate = new MeleeCandidate { Distance = hit.distance };
            Vector3 point;
            if (enemy != null)
            {
                point = insideAtStart ? FlamethrowerStreamDriver.ClosestPointOnCollider(collider, probe) : hit.point;
                // Vanilla refuses a hit on a grounded-only hitbox (EnemyAICollisionDetect.cs:40-49),
                // as the chainsaw does.
                EnemyAICollisionDetect detect = collider.GetComponent<EnemyAICollisionDetect>();
                bool groundedOnlyHitbox = detect != null && detect.onlyCollideWhenGrounded && !detect.alwaysAllowHitting;
                // The Lethal Hands punch's closed-ship-door rule (NativeFistsPatch): with the doors
                // shut, the swing never crosses between the ship and the outside.
                bool doorBetween = round != null && round.hangarDoorsClosed
                    && enemy.isInsidePlayerShip != holder.isInHangarShipRoom;
                candidate.Kind = MeleeHitKind.Enemy;
                candidate.TargetKey = enemy.GetInstanceID();
                candidate.Eligible = !enemy.isEnemyDead && !groundedOnlyHitbox && !doorBetween
                    && !IsBehindEye(eye, forward, point);
                // Skip occlusion linecast when the sphere starts inside the collider, matching
                // vanilla Shovel.cs:186 (BetterArmory#11).
                candidate.Occluded = candidate.Eligible && !insideAtStart
                    && FlamethrowerStreamDriver.IsWorldOccluded(eye, point, enemy);
            }
            else
            {
                // Bounds, not Collider.ClosestPoint: a player's body is a CharacterController, which
                // ClosestPoint does not support.
                point = insideAtStart ? collider.bounds.ClosestPoint(probe) : hit.point;
                candidate.Kind = MeleeHitKind.Player;
                candidate.TargetKey = player.GetInstanceID();
                candidate.IsHolder = player == holder;
                candidate.Eligible = player.isPlayerControlled && !player.isPlayerDead
                    && player.inAnimationWithEnemy == null && !IsBehindEye(eye, forward, point);
                candidate.Occluded = candidate.Eligible && !candidate.IsHolder && !insideAtStart
                    && FlamethrowerStreamDriver.IsWorldOccluded(eye, point, null);
            }

            int existing = FindCandidate(candidate.Kind, candidate.TargetKey);
            if (existing >= 0)
            {
                if (!Supersedes(candidate, Candidates[existing]))
                    return;
                Candidates[existing] = candidate;
                StoreCandidate(existing, collider, enemy, player, point, normal);
                return;
            }

            int index = Candidates.Count;
            if (index >= MaxSweepHits)
                return;
            Candidates.Add(candidate);
            StoreCandidate(index, collider, enemy, player, point, normal);
        }

        private static int FindCandidate(MeleeHitKind kind, int targetKey)
        {
            for (int i = 0; i < Candidates.Count; i++)
            {
                MeleeCandidate c = Candidates[i];
                if (c.Kind == kind && c.TargetKey == targetKey)
                    return i;
            }
            return -1;
        }

        /// <summary>A second collider of the same target replaces the first when only it could be
        /// selected, or when both could (or neither) and it is nearer.</summary>
        private static bool Supersedes(MeleeCandidate next, MeleeCandidate current)
        {
            bool nextSelectable = next.Eligible && !next.Occluded;
            bool currentSelectable = current.Eligible && !current.Occluded;
            if (nextSelectable != currentSelectable)
                return nextSelectable;
            return next.Distance < current.Distance;
        }

        private static void StoreCandidate(
            int index, Collider collider, EnemyAI enemy, PlayerControllerB player, Vector3 point, Vector3 normal)
        {
            CandidateColliders[index] = collider;
            CandidateEnemies[index] = enemy;
            CandidatePlayers[index] = player;
            CandidatePoints[index] = point;
            CandidateNormals[index] = normal;
        }

        /// <summary>
        /// Server: the swing's enemy hit, in whole shovel blows from the force carry. The host pair
        /// the chainsaw and the flame thrower use: apply here, then tell every other client,
        /// skipping the host's own loopback. Never HitEnemyOnLocalClient: for a remote holder it
        /// would apply twice on the host (EnemyAI.cs:2363-2428). A zero-damage blow still enters
        /// HitEnemy, as a shovel's does, for its sound and aggro.
        /// </summary>
        private void ServerHitEnemy(int index, PlayerControllerB holder, MeleeSwingProfile profile, ushort serial)
        {
            EnemyAI enemy = CandidateEnemies[index];
            Collider collider = CandidateColliders[index];
            Vector3 point = CandidatePoints[index];
            Vector3 normal = CandidateNormals[index];
            if (enemy == null)
                return;

            // Read before the hit: a killing blow may despawn the creature.
            NetworkObject enemyObject = enemy.NetworkObject;
            bool published = enemyObject != null && enemyObject.IsSpawned;
            ulong enemyId = published ? enemyObject.NetworkObjectId : 0UL;

            int damage = MeleeSwingRules.ConsumeEnemyForce(_server, profile.EnemyForce);
            enemy.HitEnemy(damage, holder, true, profile.HitId);
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            if (local != null)
                enemy.HitEnemyClientRpc(damage, (int)local.playerClientId, true, profile.HitId);
            HitConfirmNet.ServerConfirm(holder, HitConfirmKind.Melee, damage);

            Plugin.Log?.LogInfo(
                $"[Y4NGZMelee] {_weapon.ConfigId} hit enemy={enemy.name} damage={damage} holder={holder.actualClientId}");
            PlayHit(MeleeHitKind.Enemy, point, normal, WeaponSurfaceClassifier.UnknownSurface,
                WeaponWorldImpactFamily.Default, WeaponWorldContactKind.Melee, Vector3.zero, collider, holder, serial);
            if (published)
            {
                MeleeSwingNet.PublishHit(
                    _weapon.NetworkObjectId, serial, MeleeHitKind.Enemy, enemyId, point, normal,
                    WeaponSurfaceClassifier.UnknownSurface, WeaponWorldImpactFamily.Default, Vector3.zero);
            }
        }

        /// <summary>Server: the swing's player hit. DamagePlayer is owner-only
        /// (PlayerControllerB.cs:1090); this RPC runs it on the victim's own client
        /// (PlayerControllerB.cs:8175-8219), as the chainsaw's cut does.</summary>
        private void ServerHitPlayer(
            int index, PlayerControllerB holder, Vector3 eye, Vector3 forward, MeleeSwingProfile profile, ushort serial)
        {
            PlayerControllerB player = CandidatePlayers[index];
            Vector3 point = CandidatePoints[index];
            Vector3 normal = CandidateNormals[index];
            if (player == null)
                return;

            int damage = profile.PlayerDamage;
            Vector3 direction = player.transform.position - eye;
            direction = direction.sqrMagnitude < 1e-8f ? forward : direction.normalized;
            player.DamagePlayerFromOtherClientClientRpc(
                damage, direction, (int)holder.playerClientId, Mathf.Max(0, player.health - damage));

            Plugin.Log?.LogInfo(
                $"[Y4NGZMelee] {_weapon.ConfigId} hit player={player.actualClientId} damage={damage} holder={holder.actualClientId}");
            PlayHit(MeleeHitKind.Player, point, normal, WeaponSurfaceClassifier.UnknownSurface,
                WeaponWorldImpactFamily.Default, WeaponWorldContactKind.Melee, Vector3.zero, null, holder, serial);
            MeleeSwingNet.PublishHit(
                _weapon.NetworkObjectId, serial, MeleeHitKind.Player, player.actualClientId, point, normal,
                WeaponSurfaceClassifier.UnknownSurface, WeaponWorldImpactFamily.Default, Vector3.zero);
        }

        /// <summary>
        /// Server: no creature or player was hit, so a world surface straight ahead within reach
        /// takes the impact, its surface and family resolved here for every peer. A pure miss draws
        /// nothing. The strike is the holder's view rotation (<paramref name="view"/>, the contact
        /// frame's) times the weapon kind's view-space strike (<see cref="MeleeMarkRules.StrikeLocal"/>,
        /// zero for a kind with no mark, #722). The point, normal, surface, family and strike go
        /// through the receivers' own sanitisers (<see cref="MeleeSwingNet.SanitizeHit"/>) first,
        /// and both the local draw and the Hit use the sanitised values, so this peer probes a
        /// mark's anchor from exactly the floats every receiver decodes.
        /// </summary>
        private void ServerHitWorld(
            PlayerControllerB holder, StartOfRound round, Vector3 eye, Vector3 forward, Quaternion view,
            MeleeSwingProfile profile, ushort serial)
        {
            if (round == null)
                return;

            if (!Physics.Raycast(
                    eye, forward, out RaycastHit hit, profile.ReachMetres, round.collidersAndRoomMaskAndDefault,
                    QueryTriggerInteraction.Ignore))
                return;

            Collider collider = hit.collider;
            if (!WeaponImpactEffects.IsImpactSurface(collider))
                return;

            int surfaceIndex = WeaponSurfaceClassifier.ResolveSurfaceIndex(collider);
            var family = (byte)WeaponImpactEffects.WorldFamilyFor(surfaceIndex, collider);
            short surface = MeleeSwingNet.WireSurface(surfaceIndex);
            Vector3 point = hit.point;
            Vector3 normal = IsUsableNormal(hit.normal) ? hit.normal.normalized : -forward;
            MeleeMarkRules.StrikeLocal(profile.WorldContactKind, out float lx, out float ly, out float lz);
            Vector3 strike = view * new Vector3(lx, ly, lz);
            var kind = MeleeHitKind.World;
            if (!MeleeSwingNet.SanitizeHit(
                    ref kind, ref point.x, ref point.y, ref point.z, ref normal.x, ref normal.y, ref normal.z,
                    ref surface, ref family, ref strike.x, ref strike.y, ref strike.z))
                return;

            PlayHit(MeleeHitKind.World, point, normal, surface, (WeaponWorldImpactFamily)family,
                MeleeSwingRules.HitDrawKind(true, profile.WorldContactKind), strike, collider, holder, serial);
            MeleeSwingNet.PublishHit(
                _weapon.NetworkObjectId, serial, MeleeHitKind.World, 0UL, point, normal, surface,
                (WeaponWorldImpactFamily)family, strike);
        }

        // -----------------------------------------------------------------------------------------
        // Clients
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Client: the server accepted a swing. The holder's own client played it at the press, so
        /// it skips; a state older than the clip (or from the future, past the slack) is stale.
        /// Every other client plays the holder's third-person swing and its sound.
        /// </summary>
        internal void OnSwingStateReceived(ulong holderClientId, ushort serial, byte variant, float acceptedServerTime)
        {
            Y4NGZWeaponBase weapon = _weapon;
            NetworkManager manager = NetworkManager.Singleton;
            if (weapon == null || manager == null || holderClientId == manager.LocalClientId)
                return;

            MeleeSwingProfile profile = Profile;
            if (profile == null)
                return;

            if (!MeleeSwingRules.IsFreshSwingState(
                    acceptedServerTime, manager.ServerTime.TimeAsFloat, profile.SwingClipSeconds))
                return;

            PlayerControllerB holder = ResolvePlayer(weapon.playerHeldBy, holderClientId);
            if (holder == null || holder == LocalPlayerLookup.Resolve())
                return;

            PlayRemoteSwing(
                holder, profile, MeleeSwingRules.SanitizeVariant(variant, profile.AlternateClips), serial);
        }

        /// <summary>Client: what the server's sweep hit, already sanitised, with the strike a world
        /// mark is oriented by and the swing's <paramref name="serial"/>, which picks its sounds as
        /// the server's own draw did (#722 W7-S). An old host's v1 Hit (<paramref name="isV2"/>
        /// false) carries no strike and draws a world hit with no mark
        /// (<see cref="MeleeSwingRules.HitDrawKind"/>, #722). A creature's impact needs its collider,
        /// found from its NetworkObject as the chainsaw's Contact does; a creature that is gone or
        /// not spawned here gets the sound and noise without the impact.</summary>
        internal void OnHitReceived(
            MeleeHitKind kind, ulong targetId, Vector3 point, Vector3 normal, short surfaceIndex,
            WeaponWorldImpactFamily family, Vector3 strike, bool isV2, ushort serial)
        {
            if (_weapon == null)
                return;

            Collider collider = null;
            if (kind == MeleeHitKind.Enemy)
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.SpawnManager != null
                    && manager.SpawnManager.SpawnedObjects.TryGetValue(targetId, out NetworkObject enemyObject)
                    && enemyObject != null)
                {
                    EnemyAICollisionDetect detect = enemyObject.GetComponentInChildren<EnemyAICollisionDetect>();
                    collider = detect != null ? detect.GetComponent<Collider>() : null;
                }
            }

            MeleeSwingProfile profile = Profile;
            WeaponWorldContactKind worldKind = MeleeSwingRules.HitDrawKind(
                isV2, profile != null ? profile.WorldContactKind : WeaponWorldContactKind.Melee);
            PlayHit(kind, point, normal, surfaceIndex, family, worldKind, strike, collider, _weapon.playerHeldBy, serial);
        }

        // -----------------------------------------------------------------------------------------
        // Presentation
        // -----------------------------------------------------------------------------------------

        /// <summary>A holder other than the local player swung: their third-person body (when this
        /// peer presents one) and the swing sound from the weapon, picked by the swing's
        /// <paramref name="serial"/> as the holder's own was.</summary>
        private void PlayRemoteSwing(PlayerControllerB holder, MeleeSwingProfile profile, byte variant, ushort serial)
        {
            try
            {
                WeaponThirdPersonAnimation.PlayMeleeSwing(
                    _weapon, holder, MeleeSwingRules.ResolveTrigger(profile.TpSwingTrigger, profile.AlternateClips, variant));
                PlaySwingSound(serial);
            }
            catch (Exception e)
            {
                LogPresentationFailure(e);
            }
        }

        /// <summary>
        /// One applied hit's cosmetics and AI noise, on every peer (the server too): a creature gets
        /// its impact and the weapon's creature clip, a player that clip (vanilla plays its own hurt
        /// sound), a world surface its burst and the weapon's own surface clip, and the mark
        /// <paramref name="worldKind"/> leaves (#722; read for a World hit only), oriented along
        /// <paramref name="strikeDirection"/> and never a bullet hole. The swing's
        /// <paramref name="serial"/> picks each clip's take and pitch, the same on every peer
        /// (#722 W7-S). Every kind makes vanilla Shovel's noise at the point, flagged inside the
        /// closed ship as the chainsaw's is.
        /// </summary>
        private void PlayHit(
            MeleeHitKind kind, Vector3 point, Vector3 normal, int surfaceIndex, WeaponWorldImpactFamily family,
            WeaponWorldContactKind worldKind, Vector3 strikeDirection, Collider collider, PlayerControllerB holder,
            ushort serial)
        {
            try
            {
                switch (kind)
                {
                    case MeleeHitKind.Enemy:
                        if (collider != null)
                            WeaponHostingApi.PlayImpact(point, normal, collider, _weapon.ConfigId);
                        PlayHitSound(Profile, serial);
                        break;
                    case MeleeHitKind.Player:
                        PlayHitSound(Profile, serial);
                        break;
                    case MeleeHitKind.World:
                        WeaponImpactEffects.PlayMeleeWorldImpact(
                            point,
                            normal,
                            collider,
                            surfaceIndex,
                            family,
                            worldKind,
                            strikeDirection);
                        PlayWorldHitSound(Profile, serial, point, surfaceIndex, family);
                        break;
                }
            }
            catch (Exception e)
            {
                LogPresentationFailure(e);
            }

            StartOfRound round = StartOfRound.Instance;
            bool inElevator = holder != null ? holder.isInElevator : _weapon.isInElevator;
            RoundManager.Instance?.PlayAudibleNoise(
                point,
                MeleeSwingRules.NoiseRange,
                MeleeSwingRules.NoiseLoudness,
                0,
                inElevator && round != null && round.hangarDoorsClosed);
        }

        /// <summary>The weapon's own swing take at its band's pitch (#722 W7-S), else the vanilla
        /// Shovel's swing at pitch 1. Full volume, as before.</summary>
        private void PlaySwingSound(ushort serial)
        {
            if (_audio == null)
                return;

            ResolveAudio();
            MeleeAudioSet set = _audioSet;
            AudioClip[] clips = _swingClips;
            AudioClip clip = null;
            float pitch = 1f;
            if (set != null && clips != null)
            {
                ulong id = _weapon.NetworkObjectId;
                int take = MeleeImpactAudioRules.Take(id, serial, MeleeAudioClass.Swing, clips.Length);
                if (take >= 0)
                    clip = clips[take];
                if (clip != null)
                    pitch = MeleeImpactAudioRules.Pitch(id, serial, MeleeAudioClass.Swing, set.SwingPitchMin, set.SwingPitchMax);
            }
            if (clip == null)
            {
                ResolveShovelClips();
                clip = _shovelSwingClip;
            }
            if (clip == null)
                return;

            _audio.pitch = pitch;
            _audio.PlayOneShot(clip);
        }

        /// <summary>A creature or player hit from the weapon, which is within reach of the point:
        /// its own creature take at its band's pitch (#722 W7-S), else a vanilla Shovel hit at pitch
        /// 1, both at the weapon's <see cref="MeleeSwingProfile.HitAudioVolume"/>.</summary>
        private void PlayHitSound(MeleeSwingProfile profile, ushort serial)
        {
            if (_hitAudio == null)
                return;

            ResolveAudio();
            ulong id = _weapon.NetworkObjectId;
            MeleeAudioSet set = _audioSet;
            AudioClip[] clips = _creatureClips;
            AudioClip clip = null;
            float pitch = 1f;
            if (set != null && clips != null)
            {
                int take = MeleeImpactAudioRules.Take(id, serial, MeleeAudioClass.Creature, clips.Length);
                if (take >= 0)
                    clip = clips[take];
                if (clip != null)
                    pitch = MeleeImpactAudioRules.Pitch(id, serial, MeleeAudioClass.Creature, set.CreaturePitchMin, set.CreaturePitchMax);
            }
            if (clip == null)
            {
                ResolveShovelClips();
                AudioClip[] shovel = _shovelHitClips;
                int take = shovel != null ? MeleeImpactAudioRules.Take(id, serial, MeleeAudioClass.Creature, shovel.Length) : -1;
                if (take >= 0)
                    clip = shovel[take];
            }
            if (clip == null)
                return;

            _hitAudio.pitch = pitch;
            _hitAudio.PlayOneShot(clip, HitVolume(profile));
        }

        /// <summary>
        /// A world hit's surface clip (#722 W7-S): for a weapon with a set, a variant of the family
        /// its Metal or Wood wire family names, else of the family the surface tag already picks,
        /// at the set's world band, through the shared impact voice pool. A weapon without a set
        /// plays <see cref="WeaponImpactAudio.PlaySurfaceHit"/>, the sound it made before.
        /// </summary>
        private void PlayWorldHitSound(
            MeleeSwingProfile profile, ushort serial, Vector3 point, int surfaceIndex, WeaponWorldImpactFamily family)
        {
            MeleeAudioSet set = MeleeImpactAudioRules.For(_weapon.ConfigId);
            if (set == null)
            {
                WeaponImpactAudio.PlaySurfaceHit(surfaceIndex, point);
                return;
            }

            ulong id = _weapon.NetworkObjectId;
            WeaponImpactSoundFamily tagFamily =
                WeaponImpactAudioModel.FamilyForSurfaceTag(WeaponSurfaceClassifier.SurfaceTag(surfaceIndex));
            WeaponImpactSoundFamily soundFamily = MeleeImpactAudioRules.WorldFamily(set, family, tagFamily);
            int variant = MeleeImpactAudioRules.WorldVariant(id, serial, soundFamily);
            float pitch = MeleeImpactAudioRules.Pitch(id, serial, MeleeAudioClass.World, set.WorldPitchMin, set.WorldPitchMax);
            WeaponImpactAudio.PlayMeleeWorldHit(
                soundFamily, variant, surfaceIndex, point,
                profile != null ? profile.HitAudioVolume : MeleeSwingRules.DefaultHitAudioVolume, pitch);
        }

        private static float HitVolume(MeleeSwingProfile profile) =>
            profile != null
                ? Mathf.Clamp(profile.HitAudioVolume, MeleeSwingRules.MinHitAudioVolume, MeleeSwingRules.MaxHitAudioVolume)
                : MeleeSwingRules.DefaultHitAudioVolume;

        /// <summary>
        /// The weapon's own swing and creature clips (#722 W7-S), slot for slot with its set, so a
        /// take names the same row on every peer whatever resolved here: bundle refs through
        /// <see cref="WeaponImpactAudioRuntimeAssets.ClipFor"/>, knife refs by <c>AudioClip.name</c>.
        /// A ref that misses leaves its slot null, which plays the shovel fallback. Latched once
        /// every knife ref has been tried against a found knife prefab, so a sound before the item
        /// list exists retries on the next one.
        /// </summary>
        private void ResolveAudio()
        {
            if (_audioResolved || _weapon == null)
                return;

            MeleeAudioSet set = MeleeImpactAudioRules.For(_weapon.ConfigId);
            _audioSet = set;
            if (set == null)
            {
                _audioResolved = true;
                return;
            }

            bool knifeReady = ResolveKnifeClips();
            bool complete = true;
            _swingClips = ResolveRefs(set.Swing, _swingClips, knifeReady, ref complete);
            _creatureClips = ResolveRefs(set.Creature, _creatureClips, knifeReady, ref complete);
            _audioResolved = complete;
        }

        /// <summary>One clip per ref, into <paramref name="clips"/> when it already has the refs'
        /// length (a retry reuses it). <paramref name="complete"/> turns false when a knife ref
        /// could not be tried yet.</summary>
        private static AudioClip[] ResolveRefs(MeleeClipRef[] refs, AudioClip[] clips, bool knifeReady, ref bool complete)
        {
            int count = refs != null ? refs.Length : 0;
            if (clips == null || clips.Length != count)
                clips = new AudioClip[count];

            for (int i = 0; i < count; i++)
            {
                MeleeClipRef clipRef = refs[i];
                switch (clipRef.Source)
                {
                    case MeleeClipSource.ImpactBundle:
                        clips[i] = WeaponImpactAudioRuntimeAssets.ClipFor(clipRef.Family, clipRef.Variant);
                        break;
                    case MeleeClipSource.VanillaKnifeHit:
                    case MeleeClipSource.VanillaKnifeSwing:
                        if (!knifeReady)
                        {
                            clips[i] = null;
                            complete = false;
                            break;
                        }
                        clips[i] = FindKnifeClip(
                            clipRef.Source == MeleeClipSource.VanillaKnifeHit ? _knifeHitClips : _knifeSwingClips,
                            clipRef.VanillaName);
                        break;
                    default:
                        clips[i] = null;
                        break;
                }
            }
            return clips;
        }

        /// <summary>The knife clip named <paramref name="name"/> (ordinal), else null; a miss is
        /// logged once.</summary>
        private static AudioClip FindKnifeClip(AudioClip[] clips, string name)
        {
            if (clips != null && name != null)
            {
                for (int i = 0; i < clips.Length; i++)
                {
                    AudioClip clip = clips[i];
                    if (clip != null && string.Equals(clip.name, name, StringComparison.Ordinal))
                        return clip;
                }
            }

            if (!_knifeClipNameMissingLogged)
            {
                _knifeClipNameMissingLogged = true;
                Plugin.Log?.LogWarning(
                    $"[Y4NGZMelee] The vanilla knife has no clip named '{name}'; that melee sound plays the shovel's.");
            }
            return null;
        }

        /// <summary>Vanilla KnifeItem's swing and hit clips, from the item list's knife prefab
        /// (#722 W7-S), as <see cref="ResolveShovelClips"/> reads the Shovel. True once found;
        /// latched on success only, the miss logged once and retried on the next sound.</summary>
        private static bool ResolveKnifeClips()
        {
            if (_knifeClipsResolved)
                return true;

            AllItemsList itemList = StartOfRound.Instance != null ? StartOfRound.Instance.allItemsList : null;
            if (itemList != null && itemList.itemsList != null)
            {
                for (int i = 0; i < itemList.itemsList.Count; i++)
                {
                    Item item = itemList.itemsList[i];
                    KnifeItem knife = item != null && item.spawnPrefab != null ? item.spawnPrefab.GetComponent<KnifeItem>() : null;
                    if (knife == null)
                        continue;

                    _knifeSwingClips = knife.swingSFX;
                    _knifeHitClips = knife.hitSFX;
                    _knifeClipsResolved = true;
                    return true;
                }
            }

            if (!_knifeMissingLogged)
            {
                _knifeMissingLogged = true;
                Plugin.Log?.LogWarning(
                    "[Y4NGZMelee] No vanilla knife prefab in allItemsList; a melee sound that uses a knife clip plays " +
                    "the shovel's. Retrying on the next sound.");
            }
            return false;
        }

        /// <summary>Vanilla Shovel's swing and hit clips, from the item list's Shovel prefab.
        /// Latched on success only, so a missing item list or Shovel prefab is never cached as silence;
        /// the miss is logged once and retried on the next swing or hit.</summary>
        private static void ResolveShovelClips()
        {
            if (_shovelClipsResolved)
                return;

            AllItemsList itemList = StartOfRound.Instance != null ? StartOfRound.Instance.allItemsList : null;
            if (itemList != null && itemList.itemsList != null)
            {
                for (int i = 0; i < itemList.itemsList.Count; i++)
                {
                    Item item = itemList.itemsList[i];
                    Shovel shovel = item != null && item.spawnPrefab != null ? item.spawnPrefab.GetComponent<Shovel>() : null;
                    if (shovel == null)
                        continue;

                    _shovelSwingClip = shovel.swing;
                    _shovelHitClips = shovel.hitSFX;
                    _shovelClipsResolved = true;
                    return;
                }
            }

            if (_shovelMissingLogged)
                return;
            _shovelMissingLogged = true;
            Plugin.Log?.LogWarning(
                "[Y4NGZMelee] No vanilla Shovel prefab in allItemsList; a melee weapon without its own clips is silent. " +
                "Retrying on the next swing.");
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        /// <summary>Server: drops the pending hit for <paramref name="reason"/>; logs only when one
        /// was pending.</summary>
        private void CancelPending(MeleeCancelReason reason)
        {
            ushort serial = _server.PendingSerial;
            if (MeleeSwingRules.Cancel(_server, reason))
                Plugin.Log?.LogDebug($"[Y4NGZMelee] {_weapon.ConfigId} swing {serial} cancelled: {reason}");
        }

        private bool HolderValid(PlayerControllerB holder) => Y4NGZWeaponBase.IsValidHolder(_weapon, holder);

        private bool IsServerAuthority() => Y4NGZWeaponBase.IsServerAuthority(_weapon);

        /// <summary>The player's eyes, view and view rotation: the gameplay camera, else the body
        /// plus 1.5 m and the body's facing.</summary>
        private static void ResolveView(
            PlayerControllerB player, out Vector3 eye, out Vector3 forward, out Quaternion rotation)
        {
            Camera camera = player.gameplayCamera;
            if (camera != null)
            {
                Transform view = camera.transform;
                eye = view.position;
                forward = view.forward;
                rotation = view.rotation;
                return;
            }

            Transform body = player.transform;
            eye = body.position + Vector3.up * 1.5f;
            forward = body.forward;
            rotation = body.rotation;
        }

        /// <summary>The weapon's holder when it carries <paramref name="actualClientId"/>, else the
        /// connected player that does (the grab may not have reached this client yet).</summary>
        private static PlayerControllerB ResolvePlayer(PlayerControllerB heldBy, ulong actualClientId)
        {
            if (heldBy != null && heldBy.actualClientId == actualClientId)
                return heldBy;

            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.isPlayerControlled && player.actualClientId == actualClientId)
                    return player;
            }
            return null;
        }

        /// <summary>The point lies behind the plane through the eye facing the view: the sweep's
        /// start sphere reaches behind the eye, and a swing never hits back there.</summary>
        private static bool IsBehindEye(Vector3 eye, Vector3 forward, Vector3 point) =>
            Vector3.Dot(point - eye, forward) < 0f;

        private static bool IsUsableNormal(Vector3 normal) =>
            MeleeSwingRules.IsFinite(normal.x) && MeleeSwingRules.IsFinite(normal.y) && MeleeSwingRules.IsFinite(normal.z)
            && normal.sqrMagnitude > 1e-8f;

        private static MeleeVec3 ToRules(Vector3 v) => new MeleeVec3(v.x, v.y, v.z);

        /// <summary>Server: one Debug line per weapon per second at most, so a spammed or forged
        /// request cannot flood the log.</summary>
        private void LogRefusal(MeleeSwingVerdict verdict, ulong senderClientId, ushort serial)
        {
            if (Time.unscaledTime < _nextRefusalLog)
                return;

            _nextRefusalLog = Time.unscaledTime + 1f;
            Plugin.Log?.LogDebug(
                $"[Y4NGZMelee] {(_weapon != null ? _weapon.ConfigId : "?")} refused swing {serial} from {senderClientId}: {verdict}");
        }

        private static void LogPresentationFailure(Exception e)
        {
            if (LogGate.Every("BetterArmory.Melee.presentation", 30))
                Plugin.Log?.LogWarning($"[Y4NGZMelee] Swing presentation failed safely: {e.Message}");
        }
    }
}
