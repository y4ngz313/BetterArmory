using GameNetcodeStuff;
using Y4NGZUpgrades.Interactive.Feedback;
using Y4NGZUpgrades.Weapons;
using Y4NGZUpgrades.Weapons.Patches;

namespace BetterArmory
{
    /// <summary>
    /// Duck-typed Y4NGZUI provider. Public members and primitive/vanilla game types are deliberate:
    /// Y4NGZUI reflects this object without entering BetterArmory in its assembly reference table.
    /// </summary>
    internal sealed class ArmoryCombatReticleProvider
    {
        internal static ArmoryCombatReticleProvider Instance { get; } =
            new ArmoryCombatReticleProvider();

        private WeaponConfig _weaponConfig;
        private ReticleShape _weaponShape;

        public int ResolveWeaponShape(PlayerControllerB player)
        {
            _weaponConfig = null;
            _weaponShape = ReticleShape.None;
            if (player == null
                || Plugin.CombatFeedbackEnabled?.Value != true
                || Plugin.CombatFeedbackWeaponCrosshairEnabled?.Value != true)
            {
                return (int)ReticleShape.None;
            }

            // A throw stows the held item, so the throw itself supplies the reticle until release.
            if (GrenadeThrowPatches.LocalThrowReticleActive)
            {
                _weaponShape = ReticleShape.Projectile;
                return (int)_weaponShape;
            }

            _weaponShape = CombatItemClassifier.ResolveReticleShape(
                player.currentlyHeldObjectServer,
                out _weaponConfig);
            return (int)_weaponShape;
        }

        public float ResolveWeaponRadius(PlayerControllerB player)
        {
            return ReticleSizing.ResolveViewRadius(player, _weaponConfig, _weaponShape);
        }

        public float LatestCommittedLocalShotTime => CrosshairSignals.LatestCommittedLocalShotTime;
        public bool ContinuousStreamActive => CrosshairSignals.ContinuousStreamActive;
        public bool FirePulseEnabled => Plugin.CombatFeedbackWeaponFirePulseEnabled?.Value == true;
        /// <summary>
        /// Read by the renderer every rendered frame. The cue is weapon-context only (#384): it is
        /// evaluated against the live held item rather than the 20 Hz weapon sample so a swap
        /// cannot leave the vanilla icon suppressed for a frame with nothing to replace it.
        /// </summary>
        public bool InteractionReticleEnabled =>
            Plugin.WorldFeedbackEnabled?.Value == true
            && Plugin.WorldFeedbackInteractionReticleEnabled?.Value == true
            && HeldItemPresentsWeaponReticle();

        private static bool HeldItemPresentsWeaponReticle()
        {
            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController;
            return player != null
                   && CombatItemClassifier.PresentsWeaponReticle(player.currentlyHeldObjectServer);
        }
        public int VanillaCursorIconMode => (int)(Plugin.CrosshairVanillaCursorIcon?.Value
                                                  ?? BetterArmory.VanillaCursorIconMode.Hide);
        public bool HitMarkerEnabled => Plugin.CombatFeedbackEnabled?.Value == true
                                        && Plugin.CombatFeedbackHitMarkerEnabled?.Value == true;
        public bool HitSoundEnabled => Plugin.CombatFeedbackHitSoundEnabled?.Value == true;

        internal void Reset()
        {
            _weaponConfig = null;
            _weaponShape = ReticleShape.None;
        }
    }
}
