using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using PanelSound = Y4NGZUpgrades.Weapons.RiotShieldRules.PanelSound;
using UnityEngine.InputSystem;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Runtime driver for the Riot Shield (<see cref="WeaponFireMode.RiotShield"/>).
    /// - Hold LMB to brace / extend the shield forward (Rainbow Six Siege feel): slows movement
    ///   (0.55x, no sprint via <see cref="PlayerControlEffects.SetLocalWeaponMobility"/>), seals
    ///   narrow doorways against non-immune monsters by separating them on each monster's
    ///   owner (no NavMesh carving), and activates the frontal barrier against melee, grabs and
    ///   all ranged projectiles.
    /// - Press Q (secondary interact) for a short-range frontal shove bash that knocks back and
    ///   briefly staggers monsters pressing against the shield.
    /// - While braced the plates open, and they close again on release, on every copy of the model
    ///   and every peer; blocking and mobility still switch on the button, never on the motion.
    /// </summary>
    internal sealed class RiotShieldDriver : MonoBehaviour
    {
        private const int EnemyMask = 1 << 19;
        private const float AnimReassertSeconds = 0.5f;
        private static readonly int ExpansionHash = Animator.StringToHash(RiotShieldRules.ExpansionParameter);

        private static readonly List<RiotShieldDriver> Live = new List<RiotShieldDriver>();
        private static readonly Collider[] OverlapBuffer = new Collider[64];
        private static readonly HashSet<EnemyAI> PushedThisTick = new HashSet<EnemyAI>();
        private static readonly RiotShieldTuning FallbackTuning = new RiotShieldTuning();
        private static Material _sparkMaterial;

        private Y4NGZWeaponBase _weapon;
        private bool _localBracing;
        private bool _replicatedBracing;
        private bool _localMobilityApplied;
        private float _nextAnimReassertAt;
        private float _nextBashAt = float.NegativeInfinity;
        private float _serverNextBashAt = float.NegativeInfinity;
        private float _lastStateAt = float.NegativeInfinity;
        /// <summary>The plates' <see cref="RiotShieldRules.ExpansionParameter"/>, 0 folded to 1 expanded.</summary>
        private float _expansion;
        private AudioSource _panelAudio;
        private PanelSound _travel;
        private PlayerControllerB _lastAnimHolder;
        /// <summary>Where and when the server last stopped a rocket or 40mm round on this shield, set
        /// on the bearer's own client with that block's owner response.</summary>
        private Vector3 _lastProjectileBlockPoint;
        private float _lastProjectileBlockAt = float.NegativeInfinity;

        internal Y4NGZWeaponBase Weapon => _weapon;
        internal RiotShieldTuning Tuning => _weapon?.Config?.RiotShield ?? FallbackTuning;
        internal bool IsBracing => _weapon != null && _weapon.IsOwner ? _localBracing : _replicatedBracing;

        /// <summary>Whether a blast at <paramref name="origin"/> is the round the server just stopped
        /// on this shield, whose block response already played; a match uses the record up.</summary>
        internal bool TryTakeBlockedProjectileBlast(Vector3 origin)
        {
            if (!RiotShieldRules.IsBlastOfBlockedProjectile(
                    Vector3.Distance(origin, _lastProjectileBlockPoint), Time.time - _lastProjectileBlockAt))
                return false;
            _lastProjectileBlockAt = float.NegativeInfinity;
            return true;
        }

        internal void Initialize(Y4NGZWeaponBase weapon)
        {
            _weapon = weapon;
            if (!Live.Contains(this))
                Live.Add(this);
        }

        private void OnDestroy()
        {
            Live.Remove(this);
            ClearLocalMobilityIfOwned();
            ClearBracingPresentation();
        }

        internal void OnEquipped()
        {
            _localBracing = false;
            ClearLocalMobilityIfOwned();
            ApplyBracingPresentation(IsBracing);
        }

        internal void OnHolderLost()
        {
            _travel = PanelSound.None;
            if (_panelAudio != null)
                _panelAudio.Stop();
            bool wasLocal = _localBracing;
            _localBracing = false;
            _replicatedBracing = false;
            ClearLocalMobilityIfOwned();
            ClearBracingPresentation();
            if (wasLocal && _weapon != null && _weapon.IsSpawned)
                RiotShieldNet.SendStateToServer(_weapon.NetworkObjectId, bracing: false);
        }

        internal void LocalUse(bool buttonDown)
        {
            if (_weapon == null || !_weapon.IsOwner)
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            if (buttonDown && !CanHoldBrace(holder))
                return;

            if (_localBracing == buttonDown)
                return;

            _localBracing = buttonDown;
            SyncLocalMobility(holder);
            ApplyBracingPresentation(IsBracing);

            if (_weapon.IsSpawned)
                RiotShieldNet.SendStateToServer(_weapon.NetworkObjectId, bracing: buttonDown);
        }

        internal void LocalBash()
        {
            if (_weapon == null || !_weapon.IsOwner)
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            if (!CanHoldBrace(holder))
                return;

            float now = Time.time;
            if (!RiotShieldRules.CanBash(now, _nextBashAt, holder.sprintMeter, holder.isPlayerDead))
                return;

            _nextBashAt = now + RiotShieldRules.ClampBashCooldown(Tuning.BashCooldownSeconds);
            holder.sprintMeter = Mathf.Clamp01(holder.sprintMeter - RiotShieldRules.DefaultBashStaminaCost);

            Vector3 dir = holder.gameplayCamera != null
                ? holder.gameplayCamera.transform.forward
                : holder.transform.forward;

            PlayBashPresentation(holder);
            if (_weapon.IsSpawned)
                RiotShieldNet.SendBashToServer(_weapon.NetworkObjectId, dir.normalized);
        }

        private void Update()
        {
            if (_weapon == null)
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            bool heldActive = _weapon.isHeld && !_weapon.isPocketed && holder != null && !holder.isPlayerDead;

            if (heldActive)
            {
                if (_weapon.IsOwner && _localBracing)
                {
                    if (!CanHoldBrace(holder) || !IsLocalActivateButtonHeld())
                        LocalUse(false);
                }

                SyncLocalMobility(holder);

                if (IsBracing && Time.unscaledTime >= _nextAnimReassertAt)
                {
                    _nextAnimReassertAt = Time.unscaledTime + AnimReassertSeconds;
                    ApplyBracingPresentation(true);
                }
            }
            else if (_localBracing || _replicatedBracing || _localMobilityApplied)
            {
                OnHolderLost();
            }

            UpdateExpansion(heldActive ? holder : null);
        }

        /// <summary>
        /// Steps the plates toward expanded while <paramref name="heldBy"/> braces and toward folded
        /// otherwise (<see cref="RiotShieldRules.StepExpansion"/>), on every peer. Writes the world
        /// model on every peer and, for this machine's local holder, the first-person prop and its
        /// body copy: every frame while held, and while unheld only until the plates stop moving.
        /// </summary>
        private void UpdateExpansion(PlayerControllerB heldBy)
        {
            float previous = _expansion;
            _expansion = RiotShieldRules.StepExpansion(previous, heldBy != null && IsBracing, Time.deltaTime);
            if (heldBy == null && _expansion == previous)
                return;

            WeaponPropAnimation prop = _weapon.PropAnimation;
            if (prop != null)
                prop.SetFloat(RiotShieldRules.ExpansionParameter, _expansion);
            if (heldBy != null)
            {
                WeaponFirstPersonAnimation.SetPropFloat(_weapon, heldBy, ExpansionHash, _expansion);
                PlayPanelSound(RiotShieldRules.NextPanelSound(previous, _expansion, ref _travel));
            }
            else
                _travel = PanelSound.None;
        }

        // The same expansion drives both views on each peer. A single voice lets a
        // reversal interrupt the slide instead of stacking several sounds on a tap.
        private void PlayPanelSound(PanelSound sound)
        {
            string cue;
            switch (sound)
            {
                case PanelSound.Opening: cue = "shield_slide_open"; break;
                case PanelSound.Closing: cue = "shield_slide_close"; break;
                case PanelSound.OpenStop: cue = "shield_brace_clack"; break;
                case PanelSound.ClosedStop: cue = "shield_fold_stop"; break;
                default: return;
            }

            if (_panelAudio != null)
                _panelAudio.Stop();
            AudioClip clip = WeaponSoundRegistry.GetEffectClip(cue);
            if (clip == null)
                return;
            if (_panelAudio == null)
            {
                _panelAudio = gameObject.AddComponent<AudioSource>();
                _panelAudio.playOnAwake = false;
                _panelAudio.loop = false;
                _panelAudio.dopplerLevel = 0f;
                _panelAudio.rolloffMode = AudioRolloffMode.Linear;
                _panelAudio.minDistance = 1.5f;
                _panelAudio.maxDistance = 16f;
                WeaponSoundRegistry.ApplyFoleyBusGroup(_panelAudio);
            }
            _panelAudio.spatialBlend = _weapon.IsOwner ? 0f : 1f;
            _panelAudio.volume = sound == PanelSound.OpenStop ? 0.43f : 0.56f;
            _panelAudio.clip = clip;
            _panelAudio.Play();
        }

        /// <summary>Runs on every peer: each one pushes the enemies it owns.</summary>
        private void FixedUpdate()
        {
            if (_weapon == null || !IsBracing)
                return;

            PlayerControllerB holder = _weapon.playerHeldBy;
            if (holder == null || holder.isPlayerDead || !_weapon.isHeld || _weapon.isPocketed)
                return;

            EnforceDoorwayEnemyBarrier(holder);
        }

        /// <summary>
        /// Rainbow Six Siege style narrow-doorway blocker: physically prevents non-bypass monsters
        /// from pushing past the front face of a braced Riot Shield (uses safe NavMeshAgent.Move
        /// separation instead of NavMesh carving). Only enemies this peer owns are pushed, where
        /// their movement runs; elsewhere the owner's sync would undo the push.
        /// </summary>
        private void EnforceDoorwayEnemyBarrier(PlayerControllerB holder)
        {
            GetBarrierPose(holder, out Vector3 center, out Quaternion rot, out Vector3 halfExtents, out Vector3 fwd);
            int count = Physics.OverlapBoxNonAlloc(center, halfExtents, OverlapBuffer, rot, EnemyMask, QueryTriggerInteraction.Collide);
            if (count <= 0)
                return;

            PushedThisTick.Clear();
            Vector3 holderPos = holder.transform.position;
            float minFrontDist = RiotShieldRules.BarrierForwardOffsetMeters + 0.36f;

            for (int i = 0; i < count; i++)
            {
                Collider col = OverlapBuffer[i];
                if (col == null) continue;
                EnemyAI enemy = col.GetComponentInParent<EnemyAI>();
                if (enemy == null || enemy.isEnemyDead || !enemy.IsOwner || !PushedThisTick.Add(enemy))
                    continue;

                string typeName = enemy.GetType().Name;
                if (RiotShieldRules.IsBypassSpecies(typeName))
                    continue;

                Vector3 delta = enemy.transform.position - holderPos;
                delta.y = 0f;
                float alongFwd = Vector3.Dot(delta, fwd);
                // Only block monsters on the front side (flankers from behind are never pushed)
                if (alongFwd < -0.15f)
                    continue;

                float needed = minFrontDist - alongFwd;
                if (needed <= 0.01f)
                    continue;

                Vector3 push = fwd * Mathf.Min(needed, 0.28f);
                if (enemy.agent != null && enemy.agent.enabled && enemy.agent.isOnNavMesh)
                    enemy.agent.Move(push);
                else
                    enemy.transform.position += push;
            }
        }

        internal static void GetBarrierPose(
            PlayerControllerB holder,
            out Vector3 center,
            out Quaternion rotation,
            out Vector3 halfExtents,
            out Vector3 horizontalForward)
        {
            Transform view = holder.gameplayCamera != null ? holder.gameplayCamera.transform : holder.transform;
            Vector3 f = view.forward;
            f.y = 0f;
            if (f.sqrMagnitude < 1e-4f)
            {
                f = holder.transform.forward;
                f.y = 0f;
            }
            horizontalForward = f.sqrMagnitude > 1e-4f ? f.normalized : Vector3.forward;
            rotation = Quaternion.LookRotation(horizontalForward, Vector3.up);

            RiotShieldRules.ResolveBarrierSpan(
                holder.isCrouching
                    ? RiotShieldRules.ShieldCenterHeightCrouchingMeters
                    : RiotShieldRules.ShieldCenterHeightStandingMeters,
                out float centerHeight,
                out float height);
            center = holder.transform.position
                + Vector3.up * centerHeight
                + horizontalForward * RiotShieldRules.BarrierForwardOffsetMeters;
            halfExtents = new Vector3(
                RiotShieldRules.BarrierWidthMeters * 0.5f,
                height * 0.5f,
                RiotShieldRules.BarrierThicknessMeters * 0.5f);
        }

        internal static RiotShieldDriver FindBracedForPlayer(PlayerControllerB player)
        {
            if (player == null || player.isPlayerDead)
                return null;

            for (int i = 0; i < Live.Count; i++)
            {
                RiotShieldDriver d = Live[i];
                if (d != null && d._weapon != null && d._weapon.isHeld && !d._weapon.isPocketed
                    && d._weapon.playerHeldBy == player && d.IsBracing)
                {
                    return d;
                }
            }
            return null;
        }

        /// <summary>
        /// Exact ray-vs-OBB check against every live braced Riot Shield in the scene so Better
        /// Armory firearms, RPG rockets, 40mm grenades and Net Gun projectiles physically bounce
        /// or deflect off the front of a braced shield.
        /// </summary>
        internal static bool TryIntersectBracedBarrier(
            Vector3 rayOrigin,
            Vector3 rayDirection,
            float maxDistance,
            Transform ignorePlayerRoot,
            out Vector3 hitPoint,
            out Vector3 hitNormal,
            out float hitDistance,
            out RiotShieldDriver hitDriver)
        {
            hitPoint = Vector3.zero;
            hitNormal = -rayDirection;
            hitDistance = maxDistance;
            hitDriver = null;

            if (rayDirection.sqrMagnitude < 1e-6f || maxDistance <= 0f)
                return false;

            Vector3 dir = rayDirection.normalized;
            bool found = false;

            for (int i = 0; i < Live.Count; i++)
            {
                RiotShieldDriver d = Live[i];
                if (d == null || d._weapon == null || !d._weapon.isHeld || d._weapon.isPocketed || !d.IsBracing)
                    continue;
                PlayerControllerB holder = d._weapon.playerHeldBy;
                if (holder == null || holder.isPlayerDead)
                    continue;
                if (ignorePlayerRoot != null && holder.transform == ignorePlayerRoot)
                    continue;

                GetBarrierPose(holder, out Vector3 center, out Quaternion rot, out Vector3 half, out Vector3 fwd);
                // Only block rays coming from the front hemisphere of the shield
                if (Vector3.Dot(dir, fwd) >= -0.15f)
                    continue;

                Quaternion inv = Quaternion.Inverse(rot);
                Vector3 localOrigin = inv * (rayOrigin - center);
                Vector3 localDir = inv * dir;

                if (RayIntersectsAabb(localOrigin, localDir, -half, half, out float tEnter)
                    && tEnter >= 0f && tEnter < hitDistance)
                {
                    hitDistance = tEnter;
                    hitPoint = rayOrigin + dir * tEnter;
                    hitNormal = fwd;
                    hitDriver = d;
                    found = true;
                }
            }
            return found;
        }

        private static bool RayIntersectsAabb(Vector3 ro, Vector3 rd, Vector3 min, Vector3 max, out float tEnter)
        {
            float tmin = float.NegativeInfinity;
            float tmax = float.PositiveInfinity;
            tEnter = 0f;

            for (int axis = 0; axis < 3; axis++)
            {
                float o = ro[axis];
                float d = rd[axis];
                if (Mathf.Abs(d) < 1e-7f)
                {
                    if (o < min[axis] || o > max[axis])
                        return false;
                }
                else
                {
                    float invD = 1f / d;
                    float t1 = (min[axis] - o) * invD;
                    float t2 = (max[axis] - o) * invD;
                    if (t1 > t2) { float tmp = t1; t1 = t2; t2 = tmp; }
                    if (t1 > tmin) tmin = t1;
                    if (t2 < tmax) tmax = t2;
                    if (tmin > tmax) return false;
                }
            }

            if (tmax < 0f)
                return false;
            tEnter = tmin >= 0f ? tmin : 0f;
            return true;
        }

        /// <summary>A block the bearer's own client decided: owner response and effects here, then
        /// the impact report to the server.</summary>
        internal void ApplyLocalBlockResponse(RiotShieldImpactKind kind, Vector3 hitPoint, Vector3 pushDirection, int rawDamage)
        {
            PlayerControllerB holder = _weapon?.playerHeldBy;
            if (holder == null || holder.isPlayerDead)
                return;

            ApplyOwnerResponse(holder, kind, pushDirection);
            SpawnImpactEffects(kind, hitPoint);
            if (_weapon.IsSpawned)
                RiotShieldNet.SendImpact(_weapon.NetworkObjectId, kind, hitPoint);
        }

        /// <summary>
        /// Server only, from the authoritative copy of a projectile the shield stopped: answers a
        /// host bearer, shows the effects here, and broadcasts the impact with the flag that has
        /// the bearer's own client apply its owner response.
        /// </summary>
        internal void ServerBlockProjectile(RiotShieldImpactKind kind, Vector3 hitPoint)
        {
            PlayerControllerB holder = _weapon?.playerHeldBy;
            if (holder == null || holder.isPlayerDead)
                return;

            ApplyProjectileOwnerResponse(holder, kind, hitPoint);
            SpawnImpactEffects(kind, hitPoint);
            if (_weapon.IsSpawned)
                RiotShieldNet.BroadcastImpact(_weapon.NetworkObjectId, kind, hitPoint, ownerResponse: true);
        }

        /// <summary>The owner response to a server-decided projectile block. A rocket or 40mm block
        /// (Heavy) is remembered so that round's own blast at the plate counts as the same block.</summary>
        private void ApplyProjectileOwnerResponse(PlayerControllerB holder, RiotShieldImpactKind kind, Vector3 point)
        {
            ApplyOwnerResponse(holder, kind, holder.transform.position - point);
            if (!holder.IsOwner || kind != RiotShieldImpactKind.Heavy)
                return;
            _lastProjectileBlockPoint = point;
            _lastProjectileBlockAt = Time.time;
        }

        /// <summary>Knockback, stamina drain and camera shake, on the holder's own client only.</summary>
        private void ApplyOwnerResponse(PlayerControllerB holder, RiotShieldImpactKind kind, Vector3 pushDirection)
        {
            if (!holder.IsOwner)
                return;

            RiotShieldTuning tuning = Tuning;
            float knock = RiotShieldRules.ResolveKnockback(kind, tuning.KnockbackScale);
            float drain = RiotShieldRules.ResolveStaminaDrain(kind, tuning.StaminaDrainScale);

            Vector3 pushDir = pushDirection;
            pushDir.y = 0f;
            if (pushDir.sqrMagnitude < 1e-4f)
            {
                pushDir = -holder.transform.forward;
                pushDir.y = 0f;
            }
            pushDir = pushDir.sqrMagnitude > 1e-4f ? pushDir.normalized : -Vector3.forward;

            holder.externalForceAutoFade += pushDir * knock + Vector3.up * (kind == RiotShieldImpactKind.Heavy ? 2.0f : 0.6f);
            holder.sprintMeter = Mathf.Clamp01(holder.sprintMeter - drain);

            HUDManager hud = HUDManager.Instance;
            if (hud != null)
            {
                hud.ShakeCamera(kind == RiotShieldImpactKind.Heavy
                    ? ScreenShakeType.Big
                    : ScreenShakeType.Small);
            }
        }

        internal static void SpawnImpactEffects(RiotShieldImpactKind kind, Vector3 point)
        {
            string cue;
            float vol;
            switch (kind)
            {
                case RiotShieldImpactKind.Projectile: cue = "shield_bullet_ricochet"; vol = 0.85f; break;
                case RiotShieldImpactKind.Heavy: cue = "shield_heavy_impact"; vol = 0.95f; break;
                case RiotShieldImpactKind.Bash: cue = "shield_bash"; vol = 0.90f; break;
                default: cue = "shield_melee_block"; vol = 0.90f; break;
            }
            AudioClip clip = WeaponSoundRegistry.GetEffectClip(cue);
            if (clip != null)
                AudioSource.PlayClipAtPoint(clip, point, vol);

            // Crisp metallic deflection spark burst
            var go = new GameObject("Y4NGZ_ShieldSparks");
            go.transform.position = point;
            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration = 0.25f;
            main.loop = false;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.12f, 0.28f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(3.5f, 9.0f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.02f, 0.05f);
            main.startColor = kind == RiotShieldImpactKind.Heavy
                ? new Color(1f, 0.72f, 0.28f, 1f)
                : new Color(1f, 0.90f, 0.55f, 1f);
            main.gravityModifier = 1.4f;
            main.stopAction = ParticleSystemStopAction.Destroy;
            var em = ps.emission;
            em.rateOverTime = 0f;
            em.SetBursts(new[] { new ParticleSystem.Burst(0f, kind == RiotShieldImpactKind.Heavy ? (short)18 : (short)10) });
            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Hemisphere;
            shape.radius = 0.06f;
            ParticleSystemRenderer pr = go.GetComponent<ParticleSystemRenderer>();
            if (pr != null)
            {
                pr.renderMode = ParticleSystemRenderMode.Billboard;
                Material mat = GetSparkMaterial();
                if (mat != null)
                    pr.sharedMaterial = mat;
            }
            ps.Play();
            Destroy(go, 0.8f);
        }

        private static Material GetSparkMaterial()
        {
            if (_sparkMaterial != null)
                return _sparkMaterial;
            _sparkMaterial = WeaponVfxRuntimeAssets.CreateUnlitParticleMaterial(
                "Y4NGZ_ShieldSparkMat",
                CryoContentAssets.GetSoftMistTexture(),
                new Color(3.0f, 2.2f, 0.85f, 1f),
                additive: true);
            return _sparkMaterial;
        }

        private void SyncLocalMobility(PlayerControllerB holder)
        {
            if (_weapon == null || !_weapon.IsOwner || holder == null)
                return;
            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            if (holder != local)
                return;

            if (_localBracing)
            {
                PlayerControlEffects.SetLocalWeaponMobility(
                    RiotShieldRules.ClampMoveMultiplier(Tuning.BracedMoveMultiplier),
                    suppressSprint: true,
                    RiotShieldRules.ClampTurnMultiplier(Tuning.BracedTurnMultiplier));
                _localMobilityApplied = true;
            }
            else if (_localMobilityApplied)
            {
                PlayerControlEffects.ClearLocalWeaponMobility();
                _localMobilityApplied = false;
            }
        }

        private void ClearLocalMobilityIfOwned()
        {
            if (!_localMobilityApplied)
                return;
            _localMobilityApplied = false;
            PlayerControlEffects.ClearLocalWeaponMobility();
        }

        private void ApplyBracingPresentation(bool bracing)
        {
            PlayerControllerB holder = _weapon?.playerHeldBy;
            if (holder == null || _weapon == null)
                return;
            _lastAnimHolder = holder;
            WeaponFirstPersonAnimation.SetContinuousFiring(_weapon, holder, bracing);
            WeaponThirdPersonAnimation.OnNativeContinuousState(_weapon, holder, bracing);
        }

        private void ClearBracingPresentation()
        {
            PlayerControllerB holder = _weapon?.playerHeldBy ?? _lastAnimHolder;
            _lastAnimHolder = null;
            if (holder == null || _weapon == null)
                return;
            WeaponFirstPersonAnimation.SetContinuousFiring(_weapon, holder, false);
            WeaponThirdPersonAnimation.OnNativeContinuousState(_weapon, holder, false);
        }

        private void PlayBashPresentation(PlayerControllerB holder)
        {
            if (holder == null || _weapon == null) return;
            WeaponFirstPersonAnimation.PlayMeleeSwing(_weapon, holder, "Y4NGZ_RiotShield_Bash");
            WeaponThirdPersonAnimation.PlayMeleeSwing(_weapon, holder, "Y4NGZ_RiotShieldTP_Bash");
            AudioClip bash = WeaponSoundRegistry.GetEffectClip("shield_bash");
            if (bash != null)
                AudioSource.PlayClipAtPoint(bash, holder.transform.position + holder.transform.forward * 0.6f, 0.85f);
        }

        private static bool IsLocalActivateButtonHeld()
        {
            try
            {
                InputAction action = IngamePlayerSettings.Instance?.playerInput?.actions?.FindAction("ActivateItem", false);
                if (action != null)
                    return action.IsPressed();
            }
            catch { }
            return true;
        }

        private static bool CanHoldBrace(PlayerControllerB holder)
        {
            if (holder == null || holder.isPlayerDead || !holder.isPlayerControlled)
                return false;
            if (holder.isTypingChat || holder.inTerminalMenu || holder.inSpecialInteractAnimation)
                return false;
            if (holder.quickMenuManager != null && holder.quickMenuManager.isMenuOpen)
                return false;
            return true;
        }

        // ---- Network handlers ----

        internal static void OnServerStateRequest(ulong weaponNetId, ulong senderClientId, bool bracing)
        {
            RiotShieldDriver d = FindByNetId(weaponNetId);
            if (d == null || d._weapon == null)
                return;
            PlayerControllerB holder = d._weapon.playerHeldBy;
            if (holder == null || holder.actualClientId != senderClientId || !d._weapon.isHeld || d._weapon.isPocketed)
                return;
            if (Time.unscaledTime - d._lastStateAt < RiotShieldRules.MinStateIntervalSeconds && d._replicatedBracing == bracing)
                return;

            d._lastStateAt = Time.unscaledTime;
            d._replicatedBracing = bracing;
            d.ApplyBracingPresentation(d.IsBracing);
            RiotShieldNet.BroadcastState(weaponNetId, bracing);
        }

        /// <summary>The owner's brace is its local state, so a late echo never re-braces it.</summary>
        internal static void OnReplicatedState(ulong weaponNetId, bool bracing)
        {
            RiotShieldDriver d = FindByNetId(weaponNetId);
            if (d == null || d._weapon == null || d._weapon.IsOwner) return;
            d._replicatedBracing = bracing;
            d.ApplyBracingPresentation(d.IsBracing);
        }

        /// <summary>A client bearer reported its own block: the server shows the effects and
        /// relays them to every client without the owner-response flag.</summary>
        internal static void OnServerImpactReport(ulong weaponNetId, ulong senderClientId, RiotShieldImpactKind kind, Vector3 point)
        {
            RiotShieldDriver d = FindByNetId(weaponNetId);
            if (d == null || d._weapon == null) return;
            PlayerControllerB holder = d._weapon.playerHeldBy;
            if (holder == null || holder.actualClientId != senderClientId) return;
            if (Vector3.Distance(holder.transform.position, point) > RiotShieldRules.MaxImpactDistanceMeters)
                return;
            SpawnImpactEffects(kind, point);
            RiotShieldNet.BroadcastImpact(weaponNetId, kind, point, ownerResponse: false);
        }

        /// <summary>A client shows each block's effects once. The weapon owner already showed the
        /// blocks it decided; a server-decided block carries the flag for its owner response.</summary>
        internal static void OnReplicatedImpact(ulong weaponNetId, RiotShieldImpactKind kind, Vector3 point, bool ownerResponse)
        {
            RiotShieldDriver d = FindByNetId(weaponNetId);
            if (d != null && d._weapon != null && d._weapon.IsOwner)
            {
                if (!ownerResponse)
                    return;
                PlayerControllerB holder = d._weapon.playerHeldBy;
                if (holder != null && !holder.isPlayerDead)
                    d.ApplyProjectileOwnerResponse(holder, kind, point);
            }
            SpawnImpactEffects(kind, point);
        }

        internal static void OnServerBashRequest(ulong weaponNetId, ulong senderClientId, Vector3 direction)
        {
            RiotShieldDriver d = FindByNetId(weaponNetId);
            if (d == null || d._weapon == null) return;
            PlayerControllerB holder = d._weapon.playerHeldBy;
            if (holder == null || holder.actualClientId != senderClientId || holder.isPlayerDead
                || !d._weapon.isHeld || d._weapon.isPocketed)
                return;

            float now = Time.time;
            if (now < d._serverNextBashAt)
                return;
            d._serverNextBashAt = now + RiotShieldRules.ClampBashCooldown(d.Tuning.BashCooldownSeconds) * 0.85f;

            Vector3 fwd = direction;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = holder.transform.forward;
            fwd.y = 0f;
            fwd = fwd.sqrMagnitude > 1e-4f ? fwd.normalized : Vector3.forward;

            ShoveOwnedEnemies(holder, fwd);
            // The server ignores its own broadcast, so it presents a remote holder's bash here.
            if (!d._weapon.IsOwner)
                d.PlayBashPresentation(holder);
            RiotShieldNet.BroadcastBash(weaponNetId, fwd);
        }

        internal static void OnReplicatedBash(ulong weaponNetId, Vector3 direction)
        {
            RiotShieldDriver d = FindByNetId(weaponNetId);
            if (d == null || d._weapon == null) return;
            PlayerControllerB holder = d._weapon.playerHeldBy;
            if (holder == null) return;
            ShoveOwnedEnemies(holder, direction);
            if (!d._weapon.IsOwner)
                d.PlayBashPresentation(holder);
        }

        /// <summary>
        /// The bash's frontal sweep from the holder along the horizontal <paramref name="fwd"/>.
        /// Every peer runs it and shoves and staggers only the enemies it owns, where their AI and
        /// movement run; elsewhere the owner's sync would undo both.
        /// </summary>
        private static void ShoveOwnedEnemies(PlayerControllerB holder, Vector3 fwd)
        {
            Vector3 holderPos = holder.transform.position;
            Vector3 sweepCenter = holderPos + Vector3.up * 0.9f + fwd * (RiotShieldRules.DefaultBashRangeMeters * 0.55f);
            int count = Physics.OverlapSphereNonAlloc(sweepCenter, RiotShieldRules.DefaultBashRangeMeters * 0.7f, OverlapBuffer, EnemyMask, QueryTriggerInteraction.Collide);
            PushedThisTick.Clear();

            for (int i = 0; i < count; i++)
            {
                Collider col = OverlapBuffer[i];
                if (col == null) continue;
                EnemyAI enemy = col.GetComponentInParent<EnemyAI>();
                if (enemy == null || enemy.isEnemyDead || !enemy.IsOwner || !PushedThisTick.Add(enemy))
                    continue;
                if (RiotShieldRules.IsBypassSpecies(enemy.GetType().Name))
                    continue;

                Vector3 toEnemy = enemy.transform.position - holderPos;
                toEnemy.y = 0f;
                if (toEnemy.magnitude > RiotShieldRules.DefaultBashRangeMeters + 0.6f)
                    continue;
                if (toEnemy.sqrMagnitude > 1e-4f && !RiotShieldRules.IsFrontalDirection(fwd.x, fwd.z, toEnemy.x, toEnemy.z, RiotShieldRules.DefaultBashHalfAngleDegrees))
                    continue;

                Vector3 shove = (toEnemy.sqrMagnitude > 1e-4f ? toEnemy.normalized : fwd) * RiotShieldRules.DefaultBashPushMeters;
                if (enemy.agent != null && enemy.agent.enabled && enemy.agent.isOnNavMesh)
                    enemy.agent.Move(shove);
                else
                    enemy.transform.position += shove;

                try { enemy.SetEnemyStunned(true, RiotShieldRules.DefaultBashStunSeconds, holder); }
                catch { }
            }
        }

        internal static void CancelAll()
        {
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                RiotShieldDriver d = Live[i];
                if (d != null)
                    d.OnHolderLost();
            }
            PlayerControlEffects.ClearLocalWeaponMobility();
        }

        private static RiotShieldDriver FindByNetId(ulong weaponNetId)
        {
            for (int i = 0; i < Live.Count; i++)
            {
                RiotShieldDriver d = Live[i];
                if (d != null && d._weapon != null && d._weapon.NetworkObjectId == weaponNetId)
                    return d;
            }
            return null;
        }
    }
}
