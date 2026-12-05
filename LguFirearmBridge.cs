using System;
using System.Reflection;
using BepInEx.Configuration;
using GameNetcodeStuff;
using HarmonyLib;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// Reflection-only seam onto Late Game Upgrades' four firearm upgrades: Hollow Point,
    /// Long Barrel, Sleight of Hand and Silver Bullets, plus Bullet Resistance on the receiving end.
    /// Better Armory never references MoreShipUpgrades at compile time.
    ///
    /// <b>What LGU does and does not reach.</b> LGU applies offensive upgrades by patching
    /// <c>ShotgunItem</c> and resistance through its shotgun/turret hit paths. Every Better
    /// Armory firearm is a native <see cref="Y4NGZWeaponBase"/>, not a <c>ShotgunItem</c>.
    /// This bridge asks the same public static helpers and applies their answers to Better
    /// Armory's own ballistics, reload and victim damage.
    ///
    /// <b>Whose rank.</b> LGU keeps ranks per client in <c>UpgradeBus</c>; the host has no live
    /// view of another player's rank. So the LOCAL player's live rank is read, on the shooter's
    /// own client, and carried on the shot or reload message. Bullet Resistance is the mirror
    /// image: the VICTIM's client reads its own rank when a firearm hit lands on it, so nothing is
    /// carried at all. With Y4NGZUpgrades installed a player-menu rank drives the same LGU state,
    /// so one reading covers both setups.
    ///
    /// <b>Failure is neutral.</b> Each helper is bound once as a delegate; a missing member stands
    /// that one upgrade down and logs once, and any call that throws returns the neutral value.
    /// LGU's dictionaries are never cached: Y4NGZUpgrades replaces them after every load.
    /// </summary>
    internal static class LguFirearmBridge
    {
        internal const string LguGuid = "com.malco.lethalcompany.moreshipupgrades";

        // LGU 3.14.1 type and member names.
        internal const string UpgradeBusTypeName = "MoreShipUpgrades.Managers.UpgradeBus";
        internal const string BaseUpgradeTypeName = "MoreShipUpgrades.Misc.Upgrades.BaseUpgrade";
        internal const string HollowPointTypeName =
            "MoreShipUpgrades.UpgradeComponents.TierUpgrades.Items.Shotgun.HollowPoint";
        internal const string LongBarrelTypeName =
            "MoreShipUpgrades.UpgradeComponents.TierUpgrades.Items.Shotgun.LongBarrel";
        internal const string SleightOfHandTypeName =
            "MoreShipUpgrades.UpgradeComponents.TierUpgrades.Items.Shotgun.SleightOfHand";
        internal const string SilverBulletsTypeName =
            "MoreShipUpgrades.UpgradeComponents.OneTimeUpgrades.Enemies.SilverBullets";
        internal const string BulletResistanceTypeName =
            "MoreShipUpgrades.UpgradeComponents.TierUpgrades.Player.BulletResistance";
        internal const string HollowPointMethod = "GetHollowPointDamageBoost";
        internal const string LongBarrelMethod = "GetLongBarrelRangeBoost";
        internal const string SleightOfHandMethod = "GetSleightOfHandSpeedBoost";
        internal const string BulletResistanceMethod = "GetBulletDamageResistance";
        internal const string ActiveUpgradeMethod = "GetActiveUpgrade";
        internal const string DisplayInfoMethod = "GetDisplayInfo";
        internal const string UpgradeBusInstanceProperty = "Instance";
        internal const string PluginConfigurationProperty = "PluginConfiguration";
        internal const string SilverBulletsConfigurationProperty = "SilverBulletsConfiguration";
        internal const string EnabledProperty = "Enabled";
        internal const string SilverBulletsUpgradeName = "Silver Bullets";

        private static bool? _present;
        private static bool _resolved;
        private static Assembly _lguAssembly;

        private static Func<UnityEngine.Object> _upgradeBusInstance;
        private static Func<int, int> _hollowPointBoost;
        private static Func<float, float> _longBarrelBoost;
        private static Func<float, float> _sleightOfHandBoost;
        private static Func<int, int> _bulletResistance;
        private static Func<string, bool> _activeUpgrade;
        private static PropertyInfo _pluginConfiguration;

        /// <summary>True when Late Game Upgrades is loaded. Plugin presence, never type discovery,
        /// so a stale same-named type in another assembly cannot switch anything on.</summary>
        internal static bool Present
        {
            get
            {
                if (!_present.HasValue)
                {
                    _present = BepInEx.Bootstrap.Chainloader.PluginInfos != null
                        && BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(LguGuid, out var info)
                        && info.Instance != null;
                }

                return _present.Value;
            }
        }

        // -- Shooter side --------------------------------------------------------------------------

        /// <summary>
        /// The modifiers this client's shot carries. Neutral unless LGU is loaded and ready, the
        /// holder is the local player, no enemy holds the weapon, and the local
        /// <c>Late Game Upgrades</c> switches allow it. LGU's own shotgun path applies the host's
        /// state to a Nutcracker's gun; that quirk is deliberately not copied.
        /// </summary>
        internal static LguShotModifiers ResolveShotModifiers(PlayerControllerB holder, bool heldByEnemy)
        {
            LguShotModifiers modifiers = LguShotModifiers.Neutral;
            if (heldByEnemy || !IsLocalPlayer(holder) || !Switch(Plugin.LguApplyFirearmUpgrades) || !Ready())
                return modifiers;

            if (Switch(Plugin.LguHollowPoint) && _hollowPointBoost != null)
            {
                int boosted = Call(_hollowPointBoost, LguFirearmMath.HollowPointReferenceForce,
                    LguFirearmMath.HollowPointReferenceForce, HollowPointMethod);
                modifiers.DamageMultiplier = LguFirearmMath.HollowPointMultiplier(boosted);
            }

            if (Switch(Plugin.LguLongBarrel) && _longBarrelBoost != null)
                modifiers.RangeMultiplier = LguFirearmMath.SanitizeMultiplier(
                    Call(_longBarrelBoost, 1f, 1f, LongBarrelMethod));

            if (Switch(Plugin.LguSilverBullets) && SilverBulletsActiveLocally())
                modifiers.Flags |= LguShotModifiers.SilverBulletsFlag;

            return modifiers;
        }

        /// <summary>Sleight of Hand's reload duration scale for this client's reload, or 1. The
        /// same gates as <see cref="ResolveShotModifiers"/>.</summary>
        internal static float ResolveReloadDurationScale(PlayerControllerB holder, bool heldByEnemy)
        {
            if (heldByEnemy || !IsLocalPlayer(holder) || !Switch(Plugin.LguApplyFirearmUpgrades)
                || !Switch(Plugin.LguSleightOfHand) || !Ready() || _sleightOfHandBoost == null)
                return 1f;

            return LguFirearmMath.SanitizeDurationScale(
                Call(_sleightOfHandBoost, 1f, 1f, SleightOfHandMethod));
        }

        // -- Host side -----------------------------------------------------------------------------

        /// <summary>The host's veto on carried Hollow Point damage, read from its own
        /// config.</summary>
        internal static bool HostAppliesHollowPoint =>
            Switch(Plugin.LguApplyFirearmUpgrades) && Switch(Plugin.LguHollowPoint);

        /// <summary>The host's veto on carried Long Barrel for enemy reach and damage falloff, read
        /// from its own config. The shot's world ray keeps the carried range either way.</summary>
        internal static bool HostAppliesLongBarrel =>
            Switch(Plugin.LguApplyFirearmUpgrades) && Switch(Plugin.LguLongBarrel);

        /// <summary>
        /// Whether the host kills a Ghost Girl hit by a shot that carries the Silver Bullets flag:
        /// the host's own switches allow it and the host's LGU config has Silver Bullets enabled,
        /// which is the gate LGU's own <c>EnemyAI.HitEnemy</c> postfix uses.
        /// </summary>
        internal static bool HostAppliesSilverBullets()
        {
            if (!Switch(Plugin.LguApplyFirearmUpgrades) || !Switch(Plugin.LguSilverBullets) || !Ready())
                return false;
            return SilverBulletsEnabledInConfig();
        }

        // -- Victim side ---------------------------------------------------------------------------

        /// <summary>
        /// Whether a firearm hit on this client's player runs through Bullet Resistance: the local
        /// <c>Apply Firearm Upgrades</c> switch is on, LGU is loaded and ready, and its helper is
        /// bound. Says nothing about whether the local player owns a rank; the helper answers that
        /// per hit.
        /// </summary>
        internal static bool IncomingFirearmResistanceAvailable =>
            Switch(Plugin.LguApplyFirearmUpgrades) && Ready() && _bulletResistance != null;

        /// <summary>
        /// <paramref name="damage"/> after the LOCAL player's Bullet Resistance, in
        /// [0, <paramref name="damage"/>]. Call it once per hit, on the victim's own client, just
        /// before that client's <c>DamagePlayer</c>: LGU's helper reads the local player's live rank,
        /// so any other client would apply the wrong player's upgrade. Unavailable, unowned or
        /// throwing all return <paramref name="damage"/> unchanged.
        /// </summary>
        internal static int ResolveIncomingFirearmDamage(int damage)
        {
            if (damage <= 0 || !IncomingFirearmResistanceAvailable)
                return damage;

            return LguFirearmMath.BoundIncomingDamage(
                damage, Call(_bulletResistance, damage, damage, BulletResistanceMethod));
        }

        // -- Terminal text -------------------------------------------------------------------------

        /// <summary>
        /// Postfix LGU's four <c>GetDisplayInfo</c> overrides so its terminal says firearm. They
        /// run inside <c>UpgradeBus.BuildCustomNodes</c>, before Y4NGZUpgrades captures a node's
        /// description, so the rewritten text is what that capture keeps and restores. Patched
        /// manually because an attribute patch would need the LGU types at compile time.
        /// </summary>
        internal static void InstallTerminalTextPatches(Harmony harmony)
        {
            if (harmony == null)
                return;
            if (!Present)
            {
                if (LogGate.Once("BetterArmory.Lgu.absent", LogScope.Session))
                    Plugin.Log?.LogInfo("[BetterArmory.Lgu] Late Game Upgrades is not installed; the firearm upgrade bridge is off.");
                return;
            }
            if (!ResolveAssembly())
                return;

            Type[] tierSignature = { typeof(int), typeof(int), typeof(int[]) };
            Patch(harmony, HollowPointTypeName, tierSignature, nameof(HollowPointDisplayInfo_Postfix));
            Patch(harmony, LongBarrelTypeName, tierSignature, nameof(LongBarrelDisplayInfo_Postfix));
            Patch(harmony, SleightOfHandTypeName, tierSignature, nameof(SleightOfHandDisplayInfo_Postfix));
            Patch(harmony, SilverBulletsTypeName, new[] { typeof(int) }, nameof(SilverBulletsDisplayInfo_Postfix));

            Plugin.Log?.LogInfo(
                "[BetterArmory] Late Game Upgrades firearm bridge active. Reload arms playback speed: " +
                (InteractionPlaybackSpeed.Available
                    ? "available."
                    : "not in this Interactions build (Y4NGZInteractions#46); arms keep their authored pace."));
        }

        private static bool RenameTerminalText =>
            Switch(Plugin.LguApplyFirearmUpgrades)
            && (Plugin.LguRenameTerminalText == null || Plugin.LguRenameTerminalText.Value);

        private static void HollowPointDisplayInfo_Postfix(ref string __result)
        {
            if (RenameTerminalText)
                __result = LguFirearmTerminalText.RewriteHollowPoint(__result);
        }

        private static void LongBarrelDisplayInfo_Postfix(ref string __result)
        {
            if (RenameTerminalText)
                __result = LguFirearmTerminalText.RewriteLongBarrel(__result);
        }

        private static void SleightOfHandDisplayInfo_Postfix(ref string __result)
        {
            if (RenameTerminalText)
                __result = LguFirearmTerminalText.RewriteSleightOfHand(__result);
        }

        private static void SilverBulletsDisplayInfo_Postfix(ref string __result)
        {
            if (RenameTerminalText)
                __result = LguFirearmTerminalText.RewriteSilverBullets(__result);
        }

        private static void Patch(Harmony harmony, string typeName, Type[] signature, string postfixName)
        {
            try
            {
                Type owner = _lguAssembly.GetType(typeName, false);
                MethodInfo target = owner == null
                    ? null
                    : AccessTools.DeclaredMethod(owner, DisplayInfoMethod, signature);
                if (target == null)
                {
                    LogOnce("text:" + typeName,
                        "[BetterArmory] LGU " + typeName + "." + DisplayInfoMethod +
                        " was not found; its terminal text keeps LGU's wording.");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(
                    AccessTools.DeclaredMethod(typeof(LguFirearmBridge), postfixName)));
            }
            catch (Exception e)
            {
                LogOnce("text:" + typeName,
                    "[BetterArmory] Could not patch LGU " + typeName + "." + DisplayInfoMethod + ": " + e.Message);
            }
        }

        // -- Resolution ----------------------------------------------------------------------------

        /// <summary>LGU is loaded, its helpers are bound, and <c>UpgradeBus.Instance</c> exists.
        /// Every <c>Get*</c> helper dereferences that instance, so nothing is called before it
        /// does.</summary>
        private static bool Ready()
        {
            if (!Present)
                return false;
            EnsureResolved();
            if (_upgradeBusInstance == null)
                return false;

            try
            {
                return _upgradeBusInstance() != null;
            }
            catch (Exception e)
            {
                LogOnce("call:" + UpgradeBusInstanceProperty,
                    "[BetterArmory.Lgu] LGU " + UpgradeBusTypeName + "." + UpgradeBusInstanceProperty +
                    " threw; firearm upgrades read as neutral: " + e.Message + "; check the Late Game Upgrades version.");
                return false;
            }
        }

        private static bool ResolveAssembly()
        {
            if (_lguAssembly != null)
                return true;

            if (BepInEx.Bootstrap.Chainloader.PluginInfos != null
                && BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(LguGuid, out var info)
                && info.Instance != null)
                _lguAssembly = info.Instance.GetType().Assembly;

            return _lguAssembly != null;
        }

        private static void EnsureResolved()
        {
            if (_resolved || !ResolveAssembly())
                return;
            _resolved = true;

            Type upgradeBus = _lguAssembly.GetType(UpgradeBusTypeName, false);
            MethodInfo instanceGetter = upgradeBus == null
                ? null
                : AccessTools.DeclaredProperty(upgradeBus, UpgradeBusInstanceProperty)?.GetGetMethod(nonPublic: true);
            if (instanceGetter != null && instanceGetter.IsStatic)
            {
                _upgradeBusInstance = Delegate.CreateDelegate(
                    typeof(Func<UnityEngine.Object>), instanceGetter, throwOnBindFailure: false)
                    as Func<UnityEngine.Object>;
            }
            if (_upgradeBusInstance == null)
            {
                LogOnce("bind:instance",
                    "[BetterArmory] LGU " + UpgradeBusTypeName + "." + UpgradeBusInstanceProperty +
                    " is missing. Late Game Upgrades firearm upgrades stand down for this session.");
            }

            _pluginConfiguration = upgradeBus == null
                ? null
                : AccessTools.DeclaredProperty(upgradeBus, PluginConfigurationProperty);
            if (upgradeBus != null && _pluginConfiguration == null)
            {
                LogOnce("bind:" + PluginConfigurationProperty,
                    "[BetterArmory.Lgu] LGU " + UpgradeBusTypeName + "." + PluginConfigurationProperty +
                    " is missing. Silver Bullets reads as off for this session; check the Late Game Upgrades version.");
            }

            _hollowPointBoost = Bind<Func<int, int>>(HollowPointTypeName, HollowPointMethod, typeof(int));
            _longBarrelBoost = Bind<Func<float, float>>(LongBarrelTypeName, LongBarrelMethod, typeof(float));
            _sleightOfHandBoost = Bind<Func<float, float>>(SleightOfHandTypeName, SleightOfHandMethod, typeof(float));
            _activeUpgrade = Bind<Func<string, bool>>(BaseUpgradeTypeName, ActiveUpgradeMethod, typeof(string));
            _bulletResistance = Bind<Func<int, int>>(BulletResistanceTypeName, BulletResistanceMethod, typeof(int));
        }

        private static TDelegate Bind<TDelegate>(string typeName, string methodName, Type parameter)
            where TDelegate : class
        {
            try
            {
                Type owner = _lguAssembly.GetType(typeName, false);
                MethodInfo method = owner == null
                    ? null
                    : AccessTools.DeclaredMethod(owner, methodName, new[] { parameter });
                if (method != null && method.IsStatic)
                {
                    if (Delegate.CreateDelegate(typeof(TDelegate), method, throwOnBindFailure: false) is TDelegate bound)
                        return bound;
                }
            }
            catch (Exception e)
            {
                LogOnce("bind:" + typeName + "." + methodName,
                    "[BetterArmory] Could not bind LGU " + typeName + "." + methodName + ": " + e.Message);
                return null;
            }

            LogOnce("bind:" + typeName + "." + methodName,
                "[BetterArmory] LGU " + typeName + "." + methodName +
                " is missing. That firearm upgrade stands down for this session.");
            return null;
        }

        private static TResult Call<TArg, TResult>(Func<TArg, TResult> helper, TArg argument, TResult neutral, string name)
        {
            try
            {
                return helper(argument);
            }
            catch (Exception e)
            {
                LogOnce("call:" + name, "[BetterArmory] LGU " + name + " threw; treated as neutral: " + e.Message);
                return neutral;
            }
        }

        private static bool SilverBulletsActiveLocally()
        {
            if (_activeUpgrade == null)
                return false;
            if (!Call(_activeUpgrade, SilverBulletsUpgradeName, false, ActiveUpgradeMethod))
                return false;
            return SilverBulletsEnabledInConfig();
        }

        /// <summary>
        /// <c>UpgradeBus.Instance.PluginConfiguration.SilverBulletsConfiguration.Enabled.Value</c>.
        /// Silver Bullets has no helper method (its effect is inline in a postfix), so this walks
        /// the same path that postfix reads. Only reached on a Silver Bullets owner's shot or on a
        /// host receiving one, so plain reflection is cheap enough.
        /// </summary>
        private static bool SilverBulletsEnabledInConfig()
        {
            try
            {
                object bus = _upgradeBusInstance?.Invoke();
                object configuration = bus == null ? null : _pluginConfiguration?.GetValue(bus);
                object silver = ReadProperty(configuration, SilverBulletsConfigurationProperty);
                object enabled = ReadProperty(silver, EnabledProperty);
                if (enabled is bool plain)
                    return plain;
                return ReadProperty(enabled, "Value") is bool value && value;
            }
            catch (Exception e)
            {
                LogOnce("call:SilverBulletsEnabled",
                    "[BetterArmory] LGU Silver Bullets 'Enabled' could not be read; treated as off: " + e.Message);
                return false;
            }
        }

        private static object ReadProperty(object owner, string name)
        {
            if (owner == null)
                return null;
            PropertyInfo property = AccessTools.Property(owner.GetType(), name);
            if (property == null)
            {
                LogOnce("bind:property:" + owner.GetType().FullName + "." + name,
                    "[BetterArmory.Lgu] LGU " + owner.GetType().FullName + "." + name +
                    " is missing. Silver Bullets reads as off for this session; check the Late Game Upgrades version.");
                return null;
            }

            return property.GetValue(owner);
        }

        private static bool IsLocalPlayer(PlayerControllerB holder) =>
            holder != null && holder == GameNetworkManager.Instance?.localPlayerController;

        private static bool Switch(HostSetting<bool> setting) => setting == null || setting.Value;

        private static void LogOnce(string key, string message)
        {
            if (LogGate.Once("BetterArmory.Lgu." + key, LogScope.Session))
                Plugin.Log?.LogWarning(message);
        }
    }
}
