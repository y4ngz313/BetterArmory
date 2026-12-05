using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BetterArmory;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Equip cue, every peer, from <see cref="Y4NGZWeaponBase"/>'s <c>EquipItem</c> after the Foley
    /// and chainsaw equip. <paramref name="lastCueAt"/> is the instance's own scratch (it starts at
    /// <see cref="float.NegativeInfinity"/>), so one equip that calls <c>EquipItem</c> twice can cue
    /// once.
    /// </summary>
    internal delegate void ExternalEquipHandler(Y4NGZWeaponBase weapon, ref float lastCueAt);

    /// <summary>An optional replacement for vanilla's interact ray, without allocation (#622).</summary>
    internal delegate bool InteractRaycastHook(Ray ray, out RaycastHit hit, float maxDistance, int layerMask);

    /// <summary>An event override for external Foley. An absent nullable override inherits the
    /// family; a present override with no filename is silent. Files resolve in AssetDirectory.
    /// Silence uses a cached silent clip because vanilla PlayOneShot warns on null.</summary>
    internal readonly struct FoleyOverride
    {
        internal readonly string FileName;

        internal FoleyOverride(string fileName)
        {
            FileName = fileName;
        }
    }

    /// <summary>
    /// One externally registered weapon (#595): everything Better Armory needs to build, bind,
    /// present and fire it, in the order <see cref="ExternalWeapons.RegisterWeapon"/> consumes it.
    /// </summary>
    internal sealed class ExternalWeapon
    {
        // 1. Definition and the cfg its keys bind to.

        /// <summary>Required. <see cref="WeaponConfig.Native"/> must be true and
        /// <see cref="WeaponConfig.Id"/> must not already be in <see cref="WeaponCatalog"/>.</summary>
        internal WeaponConfig Definition;

        /// <summary>Required. The weapon's common <c>[Weapon: &lt;DisplayName&gt;]</c> keys bind here;
        /// its <c>[Weapons] &lt;DisplayName&gt; Visual Pos/Rot/Scale</c> keys bind into Better
        /// Armory's developer config (<c>BetterArmory.dev.cfg</c>, #820).</summary>
        internal ConfigFile Config;

        /// <summary>Optional. Called with (config, section) after the common keys: binds AND applies
        /// the weapon's own keys in its section.</summary>
        internal Action<ConfigFile, string> BindOwnKeys;

        // 2. Animation profiles (optional each). An AssetRoot left null is set to AssetDirectory.

        /// <summary>Optional; <c>ConfigId</c> equals <see cref="WeaponConfig.Id"/>.</summary>
        internal WeaponFirstPersonAnimation.FpWeaponProfile FirstPerson;

        /// <summary>Optional; <c>ConfigId</c> equals <see cref="WeaponConfig.Id"/>.</summary>
        internal WeaponThirdPersonAnimation.TpWeaponProfile ThirdPerson;

        // 3. Landmarks.

        /// <summary>Optional; <see cref="WeaponLandmarks.ConfigId"/> equals
        /// <see cref="WeaponConfig.Id"/>.</summary>
        internal WeaponLandmarks Landmarks;

        // 4. Assets.

        /// <summary>Required. The registering assembly's folder: its bundles, manifests,
        /// finger-pose files and loose Foley overrides resolve here.</summary>
        internal string AssetDirectory;

        /// <summary>Optional; <see cref="WeaponModelAssetSet.WeaponId"/> equals
        /// <see cref="WeaponConfig.Id"/>.</summary>
        internal WeaponModelAssetSet ModelAssets;

        /// <summary>Optional. The default grab/pocket/drop pool clip.</summary>
        internal FoleyFamily? Foley;

        /// <summary>Optional per-event overrides; unset inherits Foley (or leaves the slot alone
        /// without a family), while a present override with a null filename is silent.</summary>
        internal FoleyOverride? GrabFoley;
        internal FoleyOverride? PocketFoley;
        internal FoleyOverride? DropFoley;

        // 5. Behaviour.

        /// <summary>Optional equip cue; see <see cref="ExternalEquipHandler"/>.</summary>
        internal ExternalEquipHandler Equipped;

        /// <summary>Optional (weapon, isLocalOwner), on every peer after shared fire animation and
        /// audio, before the owner-only shot handler. Cosmetic only; no authority is transferred.</summary>
        internal Action<Y4NGZWeaponBase, bool> SharedShot;

        /// <summary>(weapon, origin, forward), owner only, after the shared shot. Required when
        /// <see cref="WeaponConfig.FireMode"/> is <see cref="WeaponFireMode.ExternalShot"/>.</summary>
        internal Action<Y4NGZWeaponBase, Vector3, Vector3> OwnerShot;

        /// <summary>Optional owner-local grab/drop key press while this weapon is equipped (#622).
        /// Null leaves its existing input behaviour unchanged.</summary>
        internal Action<Y4NGZWeaponBase> SecondaryAction;

        /// <summary>Optional pure owner-local predicate (#622): true consumes a primary press
        /// before reload, ammo or cadence logic. Null leaves normal firing unchanged.</summary>
        internal Func<Y4NGZWeaponBase, bool> ConsumesPrimaryWhile;

        /// <summary>Optional owner-local handler for a primary press consumed by
        /// <see cref="ConsumesPrimaryWhile"/> (#622). Null adds no action to that consumed press.</summary>
        internal Action<Y4NGZWeaponBase> ConsumedPrimary;

        /// <summary>Optional, every peer: the shot's clip in place of the weapon's fire clips. A
        /// null clip is a silent shot.</summary>
        internal Func<Y4NGZWeaponBase, AudioClip> PickShotClip;

        // 6. Interior scrap.

        /// <summary>Optional per-moon interior scrap weights. Called once, when the weapon registers
        /// and only while finds are allowed (<see cref="WeaponAcquisition.FindsAllowed"/>), with its
        /// 'Interior Spawn Rarity' floored at 0; it returns the resolver DawnLib then asks for each moon
        /// it weighs, where a negative answer counts as 0, so a moon it names keeps its own weight at
        /// rarity 0. The resolver reads no config, so a change applies at the next launch like every
        /// other weight. Null, or finds not allowed, registers the fixed interior weight
        /// (<see cref="WeaponAcquisition.InteriorWeight"/>) on every moon.</summary>
        internal Func<int, Func<ScrapMoon, int>> InteriorMoonWeight;
    }

    /// <summary>One pass of a ray through an external redirect (a pair of linked surfaces), in
    /// world space.</summary>
    internal readonly struct ShotRedirect
    {
        /// <summary>The provider's key for the redirect (in-tree: the owning gun's
        /// NetworkObjectId).</summary>
        internal readonly ulong SourceId;

        /// <summary>The provider's id of the entered end (in-tree: that end's slot).</summary>
        internal readonly byte Entry;

        /// <summary>Distance from the segment origin to <see cref="EntryPoint"/>.</summary>
        internal readonly float Consumed;

        internal readonly Vector3 EntryPoint;
        internal readonly Vector3 ExitOrigin;
        internal readonly Vector3 ExitDirection;

        internal ShotRedirect(
            ulong sourceId,
            byte entry,
            float consumed,
            Vector3 entryPoint,
            Vector3 exitOrigin,
            Vector3 exitDirection)
        {
            SourceId = sourceId;
            Entry = entry;
            Consumed = consumed;
            EntryPoint = entryPoint;
            ExitOrigin = exitOrigin;
            ExitDirection = exitDirection;
        }
    }

    /// <summary>Carries hitscan rays and projectiles through an external redirect. Asked once per
    /// shot or projectile step, so every member must answer without allocating.</summary>
    internal interface IShotRedirectProvider
    {
        /// <summary>Most passes one shot, or one projectile frame, may take.</summary>
        int MaxRedirects { get; }

        /// <summary>A projectile's approach cast stops this far short of the entry plane.</summary>
        float SurfaceToleranceMeters { get; }

        /// <summary>This peer has at least one live redirect.</summary>
        bool HasLiveRedirects { get; }

        /// <summary>True when the ray (<paramref name="origin"/>, unit
        /// <paramref name="direction"/>) enters a redirect within <paramref name="maxDistance"/>
        /// AND, when <paramref name="worldHit"/>, the world hit at (<paramref name="hitPoint"/>,
        /// <paramref name="hitDistance"/>) along the same ray does not stop it first.</summary>
        bool TryRedirect(Vector3 origin, Vector3 direction, float maxDistance,
            bool worldHit, Vector3 hitPoint, float hitDistance, out ShotRedirect redirect);

        /// <summary>A vector (a velocity) carried through <paramref name="redirect"/>.</summary>
        Vector3 MapVector(in ShotRedirect redirect, Vector3 vector);

        /// <summary>The hitscan log line for a shot whose first redirect was
        /// <paramref name="first"/>.</summary>
        void ReportShotThrough(in ShotRedirect first, string weaponId, int segments);

        /// <summary>The sound and log line for a projectile carried through
        /// <paramref name="redirect"/>.</summary>
        void ReportProjectileThrough(in ShotRedirect redirect, string kind, uint projectileId, string role);
    }

    /// <summary>One thrown body's passage through external redirects, stepped every physics step
    /// of its flight.</summary>
    internal interface IThrownPass
    {
        void Step();
        void RestoreAll();
    }

    internal interface IThrownPassProvider
    {
        /// <summary>Null while this peer has nothing a thrown body could pass through; the caller
        /// asks again on its next physics step.</summary>
        IThrownPass TryBegin(Rigidbody body, Collider collider, float radius, string kind, uint throwId);
    }

    /// <summary>
    /// The one seam through which a weapon outside Better Armory joins it (#595). An external
    /// plugin registers from its Awake, after Better Armory's (its <c>BepInDependency</c>
    /// guarantees the order), in this order: <see cref="RegisterWeapon"/>, then any of
    /// <see cref="RegisterNetHandlers"/>, <see cref="RegisterRoundStart"/>,
    /// <see cref="RegisterShotRedirect"/>, <see cref="RegisterThrownPass"/> and
    /// <see cref="InteractRaycast"/>. Better Armory's own code reads the registry through the
    /// consumer members only, and never names an external weapon's types.
    ///
    /// Registration runs once at load on the main thread. Every consumer member is read on a
    /// per-shot, per-step or per-hook path and allocates nothing.
    /// </summary>
    internal static class ExternalWeapons
    {
        private const string LogPrefix = "[Y4NGZExternalWeapons]";

        private static readonly List<ExternalWeapon> Weapons = new List<ExternalWeapon>();

        private static readonly List<KeyValuePair<string, Action<CustomMessagingManager>>> NetHandlers =
            new List<KeyValuePair<string, Action<CustomMessagingManager>>>();

        private static readonly List<KeyValuePair<string, Action>> RoundStarts =
            new List<KeyValuePair<string, Action>>();

        private static IShotRedirectProvider _shotRedirect;
        private static IThrownPassProvider _thrownPass;

        /// <summary>Optional: lets vanilla-style interact lookups skip what an external weapon
        /// makes vanilla's own interact ray skip, so both pick the same target. Null keeps plain
        /// <c>Physics.Raycast</c>.</summary>
        internal static InteractRaycastHook InteractRaycast = null;

        // -----------------------------------------------------------------------------------------
        // Registration
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Adds <paramref name="weapon"/> to every Better Armory table in a fixed order: the
        /// catalog, landmarks, model assets, Foley, the first- and third-person profiles, its
        /// config keys (common, its own, then the visual mount), the registry record, and finally
        /// the native build. The build happens now when Better Armory's native pass has already
        /// run; otherwise that pass builds it in catalog order, after Better Armory's own weapons.
        /// Returns false, with one warning, when the weapon is refused, and then changes nothing.
        /// </summary>
        internal static bool RegisterWeapon(ExternalWeapon weapon)
        {
            string refusal = Validate(weapon);
            if (refusal != null)
            {
                string id = weapon?.Definition?.Id;
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Refused external weapon '{(string.IsNullOrEmpty(id) ? "?" : id)}': {refusal}.");
                return false;
            }

            WeaponConfig definition = weapon.Definition;
            try
            {
                WeaponCatalog.AddExternal(definition);

                if (weapon.Landmarks != null)
                    WeaponLandmarkCatalog.AddExternal(weapon.Landmarks);

                if (weapon.ModelAssets != null)
                    WeaponModelRuntimeAssets.AddExternal(weapon.ModelAssets, weapon.AssetDirectory);

                bool hasFoley = weapon.Foley.HasValue || weapon.GrabFoley.HasValue
                    || weapon.PocketFoley.HasValue || weapon.DropFoley.HasValue;
                if (hasFoley)
                    WeaponSoundRegistry.AddExternal(weapon);

                if (weapon.FirstPerson != null)
                {
                    if (weapon.FirstPerson.AssetRoot == null)
                        weapon.FirstPerson.AssetRoot = weapon.AssetDirectory;
                    WeaponFirstPersonAnimation.AddExternalProfile(weapon.FirstPerson);
                }

                if (weapon.ThirdPerson != null)
                {
                    if (weapon.ThirdPerson.AssetRoot == null)
                        weapon.ThirdPerson.AssetRoot = weapon.AssetDirectory;
                    WeaponThirdPersonAnimation.AddExternalProfile(weapon.ThirdPerson);
                }

                ArmoryContentConfig.BindExternalWeapon(weapon.Config, definition, weapon.BindOwnKeys);
                Plugin.BindNativeWeaponVisualEntries(Plugin.DevConfig, definition);
                // After every bind into this file: drop the lines Better Armory no longer reads.
                if (ArmoryConfigMigration.PruneRetiredKeys(weapon.Config, Plugin.DevConfig) > 0)
                    ArmoryConfigMigration.TrySave(weapon.Config);

                Weapons.Add(weapon);

                NativeWeaponRegistry.RegisterLate(definition);
                // Apply after the late build too: the one-shot pool may already have finished,
                // and explicit silence must own its slot before a new loose clip has decoded.
                if (hasFoley)
                    WeaponSoundRegistry.TryApplyAll();
            }
            catch (Exception e)
            {
                // Past validation nothing here is expected to throw; if something does, the tables
                // already written keep their rows and the weapon has no registry record.
                Plugin.Log?.LogError($"{LogPrefix} Registering external weapon '{definition.Id}' failed part way: {e}");
                return false;
            }

            Plugin.Log?.LogInfo(
                $"{LogPrefix} Registered external weapon '{definition.Id}' ({definition.DisplayName}) " +
                $"from {weapon.AssetDirectory}.");
            return true;
        }

        /// <summary>Adds a named-message registration callback. It runs at every hook Better
        /// Armory's own weapon messages bind at, after Better Armory's weapon subsystems, in
        /// registration order, so it must be idempotent (its own latch).</summary>
        internal static void RegisterNetHandlers(string label, Action<CustomMessagingManager> register)
        {
            if (register == null)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Refused net handlers '{label}': no callback.");
                return;
            }

            NetHandlers.Add(new KeyValuePair<string, Action<CustomMessagingManager>>(label, register));
        }

        /// <summary>Adds a round-start callback. It runs on every peer once per round, after Better
        /// Armory's own weapon subsystems, in registration order.</summary>
        internal static void RegisterRoundStart(string label, Action onRoundStarted)
        {
            if (onRoundStarted == null)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Refused round-start hook '{label}': no callback.");
                return;
            }

            RoundStarts.Add(new KeyValuePair<string, Action>(label, onRoundStarted));
        }

        /// <summary>Fills the one shot-redirect slot. A second provider is refused.</summary>
        internal static void RegisterShotRedirect(IShotRedirectProvider provider)
        {
            if (provider == null)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Refused a null shot-redirect provider.");
                return;
            }

            if (_shotRedirect != null)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Refused shot-redirect provider {provider.GetType().FullName}: " +
                    $"{_shotRedirect.GetType().FullName} already holds the slot.");
                return;
            }

            _shotRedirect = provider;
        }

        /// <summary>Fills the one thrown-pass slot. A second provider is refused.</summary>
        internal static void RegisterThrownPass(IThrownPassProvider provider)
        {
            if (provider == null)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Refused a null thrown-pass provider.");
                return;
            }

            if (_thrownPass != null)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Refused thrown-pass provider {provider.GetType().FullName}: " +
                    $"{_thrownPass.GetType().FullName} already holds the slot.");
                return;
            }

            _thrownPass = provider;
        }

        // -----------------------------------------------------------------------------------------
        // Better Armory consumers
        // -----------------------------------------------------------------------------------------

        /// <summary>The registered record for <paramref name="weaponId"/>; false for every Better
        /// Armory weapon and every unknown id.</summary>
        internal static bool TryGet(string weaponId, out ExternalWeapon weapon)
        {
            if (!string.IsNullOrEmpty(weaponId))
            {
                for (int i = 0; i < Weapons.Count; i++)
                {
                    ExternalWeapon candidate = Weapons[i];
                    if (string.Equals(candidate.Definition.Id, weaponId, StringComparison.Ordinal))
                    {
                        weapon = candidate;
                        return true;
                    }
                }
            }

            weapon = null;
            return false;
        }

        /// <summary>Runs every registered named-message callback. One that throws is logged and
        /// skipped, so it never stops Better Armory's own handlers or the next external's.</summary>
        internal static void InvokeNetHandlers(CustomMessagingManager messaging)
        {
            for (int i = 0; i < NetHandlers.Count; i++)
            {
                KeyValuePair<string, Action<CustomMessagingManager>> entry = NetHandlers[i];
                try
                {
                    entry.Value(messaging);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"{LogPrefix} Net handlers '{entry.Key}' threw: {e.Message}");
                }
            }
        }

        /// <summary>(label, callback) per registered round-start hook, in registration order.</summary>
        internal static IReadOnlyList<KeyValuePair<string, Action>> RoundStartHooks => RoundStarts;

        /// <summary>The shot-redirect provider while it has a live redirect on this peer, else
        /// null: one check per shot or projectile step.</summary>
        internal static IShotRedirectProvider LiveShotRedirect
        {
            get
            {
                IShotRedirectProvider provider = _shotRedirect;
                return provider != null && provider.HasLiveRedirects ? provider : null;
            }
        }

        /// <summary>A pass for one thrown body, or null when no provider is registered or this peer
        /// has nothing live to pass through yet.</summary>
        internal static IThrownPass TryBeginThrownPass(
            Rigidbody body, Collider collider, float radius, string kind, uint throwId)
        {
            IThrownPassProvider provider = _thrownPass;
            return provider != null ? provider.TryBegin(body, collider, radius, kind, throwId) : null;
        }

        /// <summary>The external interact ray when set, otherwise the unchanged vanilla ray.</summary>
        internal static bool InteractRay(Ray ray, out RaycastHit hit, float maxDistance, int layerMask)
        {
            InteractRaycastHook hook = InteractRaycast;
            return hook != null
                ? hook(ray, out hit, maxDistance, layerMask)
                : Physics.Raycast(ray, out hit, maxDistance, layerMask);
        }

        // -----------------------------------------------------------------------------------------

        /// <summary>Why <paramref name="weapon"/> cannot register, or null when it can.</summary>
        private static string Validate(ExternalWeapon weapon)
        {
            if (weapon == null)
                return "no weapon";

            WeaponConfig definition = weapon.Definition;
            if (definition == null)
                return "no Definition";
            if (weapon.Config == null)
                return "no Config";
            if (!definition.Native)
                return "Definition.Native is false; only native weapons can register";
            if (string.IsNullOrEmpty(definition.Id))
                return "Definition.Id is empty";
            if (WeaponCatalog.ById(definition.Id).Id == definition.Id)
                return "a weapon with this id is already registered";
            if (string.IsNullOrEmpty(weapon.AssetDirectory))
                return "AssetDirectory is empty";
            if (definition.FireMode == WeaponFireMode.ExternalShot && weapon.OwnerShot == null)
                return "FireMode is ExternalShot but OwnerShot is not set";
            if (definition.FireMode == WeaponFireMode.MeleeSwing && definition.MeleeSwing == null)
                return "FireMode is MeleeSwing but MeleeSwing is not set";
            if (weapon.Landmarks != null && weapon.Landmarks.ConfigId != definition.Id)
                return "Landmarks.ConfigId does not match Definition.Id";
            if (weapon.ModelAssets != null && weapon.ModelAssets.WeaponId != definition.Id)
                return "ModelAssets.WeaponId does not match Definition.Id";
            if (weapon.FirstPerson != null && weapon.FirstPerson.ConfigId != definition.Id)
                return "FirstPerson.ConfigId does not match Definition.Id";
            if (weapon.ThirdPerson != null && weapon.ThirdPerson.ConfigId != definition.Id)
                return "ThirdPerson.ConfigId does not match Definition.Id";
            if (!ArmoryContentConfig.IsBound)
                return "Better Armory has not bound its config yet; register from an Awake that " +
                    "runs after Better Armory's";
            return null;
        }
    }
}
