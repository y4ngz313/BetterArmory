using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Per-weapon framework controller. Rides alongside the (cloned) vanilla <c>ShotgunItem</c> on
    /// the weapon prefab and is the marker the weapon patches look for. Owns the <see cref="WeaponConfig"/>
    /// and drives owner-local feedback (recoil now; reserve-ammo hooks in P2). Networking, fire and
    /// reload stay entirely on the inherited ShotgunItem — this component adds no RPCs.
    ///
    /// <see cref="ConfigId"/> is a plain serializable string on purpose: Object.Instantiate copies it
    /// onto every spawned network instance (a plain C# WeaponConfig reference would not survive), and
    /// the config is resolved from <see cref="WeaponCatalog"/> at runtime.
    /// </summary>
    internal sealed class Y4NGZWeaponItem : MonoBehaviour, IY4NGZFpWeapon
    {
        public string ConfigId = WeaponCatalog.HeavyShotgunId;

        private WeaponConfig _config;
        private ShotgunItem _shotgun;

        internal WeaponConfig Config => _config ??= WeaponCatalog.ById(ConfigId);

        /// <summary>
        /// Null once the weapon is destroyed. Awake caches the component, so the lazy branch only
        /// runs when that cache is Unity-null — which in practice means the weapon's network object
        /// is gone (leave/rejoin, host shutdown) and <c>this</c> is destroyed with it. GetComponent
        /// on a destroyed component throws, and callers such as
        /// <see cref="WeaponFirstPersonAnimation"/>'s liveness check rely on this getter to report
        /// "dead" rather than raise (#411).
        /// </summary>
        internal ShotgunItem Shotgun
        {
            get
            {
                if (_shotgun != null)
                    return _shotgun;
                if (this == null)
                    return null;

                return _shotgun = GetComponent<ShotgunItem>();
            }
        }

        string IY4NGZFpWeapon.FpConfigId => ConfigId;

        GrabbableObject IY4NGZFpWeapon.FpGrabbable => Shotgun;

        ShotgunItem IY4NGZFpWeapon.FpLegacyShotgun => Shotgun;

        /// <summary>Magazine count the current reload should land on (set by the reload patch when
        /// rounds are drawn from the reserve; applied when the reload finishes). -1 = none pending.
        /// Exists because the vanilla reload coroutine hard-clamps shellsLoaded to 2.</summary>
        internal int PendingShellsAfterReload = -1;

        private void Awake()
        {
            _config = WeaponCatalog.ById(ConfigId);
            _shotgun = GetComponent<ShotgunItem>();

            // Spawn fully loaded. Runs on instance activation only (the registered template is
            // inactive); save-loaded instances get LoadItemSaveData applied afterwards, which
            // overwrites this with the persisted count.
            if (_shotgun != null && _config != null)
                _shotgun.shellsLoaded = Mathf.Max(_shotgun.shellsLoaded, _config.MagazineSize);
        }

        /// <summary>
        /// Take the server's grab-time magazine correction. See
        /// <see cref="Y4NGZWeaponNet.PublishState"/> for why it exists: every client initialises a
        /// spawned weapon to a full magazine, so whoever picks a depleted gun up without having
        /// watched it being fired would otherwise hold a full one.
        ///
        /// Ignored mid-reload — the vanilla reload coroutine owns <c>shellsLoaded</c> for its whole
        /// duration and lands on <see cref="PendingShellsAfterReload"/> when it finishes.
        /// </summary>
        internal void ApplyAuthoritativeMagazine(int magazine, bool safetyOn)
        {
            ShotgunItem shotgun = Shotgun;
            WeaponConfig config = Config;
            if (shotgun == null || shotgun.isReloading)
                return;

            // The flamethrower's tank is not a magazine: FlamethrowerStreamDriver owns shellsLoaded
            // outright and runs its own server-authoritative fuel sync. Leave it alone.
            if (config != null && config.FireMode == WeaponFireMode.ContinuousStream)
                return;

            int capacity = config != null ? config.MagazineSize : magazine;
            shotgun.shellsLoaded = Mathf.Clamp(magazine, 0, Mathf.Max(0, capacity));
            shotgun.safetyOn = safetyOn;
        }

        /// <summary>
        /// Called from the <c>ShotgunItem.ShootGun</c> postfix after a shot resolves. Applies the
        /// owner-local recoil punch; a no-op on remote clients (recoil is filtered to the local owner).
        /// </summary>
        internal void OnFired(PlayerControllerB firedBy)
        {
            WeaponConfig config = Config;
            if (config == null || config.FireMode == WeaponFireMode.ContinuousStream)
                return;

            WeaponRecoil.ApplyKick(firedBy, config);
            WeaponFirstPersonAnimation.OnWeaponFired(this, firedBy);
        }
    }
}
