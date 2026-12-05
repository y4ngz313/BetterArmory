using System;
using System.Globalization;
using System.Reflection;
using Y4NGZUpgrades.UITheme;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// Name-only bridge to Y4NGZCore's <c>HudAmmoReadout</c> protocol 1. The ammo counter publishes what
    /// its rows show for a HUD theme that draws the ammo part itself, and reads whether a theme requests
    /// the compact layout. Client-local presentation: nothing replicates. Core is reached by reflection
    /// only and never referenced: without Core the bridge logs one Info line; a Core without the type,
    /// on another protocol or missing a member logs one warning. Every member binds once as a typed
    /// delegate, so no call boxes or allocates. Core compares each value with the one it stores, so the
    /// counter publishes on every pass and keeps no change cache. A bound call that throws logs one
    /// warning and unregisters. Until the next <see cref="Initialize"/> the bridge is then inert, as it is
    /// when nothing bound: <see cref="IsCompactRequested"/> is false and every publish does nothing. No
    /// Unity type is named here, so the net8 checks compile this file.
    /// </summary>
    internal static class AmmoReadoutBridge
    {
        private const string Tag = "[BetterArmory.AmmoReadout] ";
        private const string CoreTypeName = "Y4NGZCompany.Experience.UITheme.HudAmmoReadout, Y4NGZCore";
        private const string StockEffect = "the ammo and throwable rows keep their stock layout under every HUD theme";
        internal const int SupportedProtocolVersion = 1;

        // HudAmmoReadout's readout kinds at protocol 1.
        internal const int KindMagazine = 1;
        internal const int KindRev = 2;
        internal const int KindTank = 3;

        private static readonly Func<string, Type> DefaultTypeResolver =
            typeName => Type.GetType(typeName, throwOnError: false);

        private static readonly Type[] MagazineParameters = { typeof(int), typeof(int), typeof(int), typeof(int) };

        private static readonly Type[] MeterParameters =
            { typeof(int), typeof(int), typeof(int), typeof(float), typeof(string), typeof(bool) };

        private static readonly Type[] ThrowableParameters = { typeof(bool) };

        private static Action<string> _warn;
        private static Action _register;
        private static Action _unregister;
        private static Action<int, int, int, int> _publishMagazine;
        private static Action<int, int, int, float, string, bool> _publishMeter;
        private static Action _clearAmmo;
        private static Action<bool> _publishThrowable;
        private static Action _clear;
        private static Func<bool> _isCompactRequested;

        /// <summary>Test seam: resolves an assembly-qualified type name, or returns null.</summary>
        internal static Func<string, Type> TypeResolver = DefaultTypeResolver;

        /// <summary>
        /// Binds Core's store once and registers as its publisher; logs through the plugin's
        /// <paramref name="info"/> and <paramref name="warn"/>. A live binding is kept.
        /// </summary>
        internal static void Initialize(Action<string> info, Action<string> warn)
        {
            if (_register != null)
                return;

            _warn = warn;
            try
            {
                Func<string, Type> resolve = TypeResolver ?? DefaultTypeResolver;
                Type store = resolve(CoreTypeName);
                if (store == null)
                {
                    if (OptionalHudSurfaces.CoreIsPresent(resolve))
                        warn?.Invoke(Tag + "Y4NGZCore has no HudAmmoReadout; " + StockEffect + "; update Y4NGZCore.");
                    else
                        info?.Invoke(Tag + "Y4NGZCore not found; " + StockEffect + ".");
                    return;
                }

                FieldInfo version = store.GetField("ProtocolVersion", BindingFlags.Public | BindingFlags.Static);
                object raw = version == null ? null : version.IsLiteral ? version.GetRawConstantValue() : version.GetValue(null);
                if (!(raw is int protocol) || protocol != SupportedProtocolVersion)
                {
                    string found = raw is int value ? value.ToString(CultureInfo.InvariantCulture)
                        : raw == null ? "<none>" : Convert.ToString(raw, CultureInfo.InvariantCulture);
                    warn?.Invoke(Tag + "Y4NGZCore's HudAmmoReadout speaks protocol " + found + ", this plugin expects "
                        + SupportedProtocolVersion + "; " + StockEffect + "; update Y4NGZCore or Better Armory.");
                    return;
                }

                Action register = Bind<Action>(store, "Register", Type.EmptyTypes);
                Action unregister = Bind<Action>(store, "Unregister", Type.EmptyTypes);
                var publishMagazine = Bind<Action<int, int, int, int>>(store, "PublishMagazine", MagazineParameters);
                var publishMeter = Bind<Action<int, int, int, float, string, bool>>(store, "PublishMeter", MeterParameters);
                Action clearAmmo = Bind<Action>(store, "ClearAmmo", Type.EmptyTypes);
                var publishThrowable = Bind<Action<bool>>(store, "PublishThrowable", ThrowableParameters);
                Action clear = Bind<Action>(store, "Clear", Type.EmptyTypes);
                var isCompactRequested = Bind<Func<bool>>(store, "IsCompactRequested", Type.EmptyTypes);
                string missing = register == null ? "void Register()"
                    : unregister == null ? "void Unregister()"
                    : publishMagazine == null ? "void PublishMagazine(int, int, int, int)"
                    : publishMeter == null ? "void PublishMeter(int, int, int, float, string, bool)"
                    : clearAmmo == null ? "void ClearAmmo()"
                    : publishThrowable == null ? "void PublishThrowable(bool)"
                    : clear == null ? "void Clear()"
                    : isCompactRequested == null ? "bool IsCompactRequested()"
                    : null;
                if (missing != null)
                {
                    warn?.Invoke(Tag + "Y4NGZCore's HudAmmoReadout has no public static " + missing + "; " + StockEffect
                        + "; update Y4NGZCore or Better Armory.");
                    return;
                }

                _register = register;
                _unregister = unregister;
                _publishMagazine = publishMagazine;
                _publishMeter = publishMeter;
                _clearAmmo = clearAmmo;
                _publishThrowable = publishThrowable;
                _clear = clear;
                _isCompactRequested = isCompactRequested;
            }
            catch (Exception ex)
            {
                Forget();
                warn?.Invoke(Tag + "Y4NGZCore's HudAmmoReadout could not be bound (" + OptionalHudSurfaces.Describe(ex)
                    + "); " + StockEffect + "; check the Y4NGZCore version.");
                return;
            }

            try
            {
                _register();
            }
            catch (Exception ex)
            {
                Fail("Register", ex);
            }
        }

        /// <summary>Whether a HUD theme requests the compact layout; false while inert. Read once per frame.</summary>
        internal static bool IsCompactRequested()
        {
            Func<bool> read = _isCompactRequested;
            if (read == null)
                return false;

            try
            {
                return read();
            }
            catch (Exception ex)
            {
                Fail("IsCompactRequested", ex);
                return false;
            }
        }

        /// <summary>The shown weapon's magazine: its instance id, the loaded rounds, the magazine size (0 when unknown) and the reserve.</summary>
        internal static void PublishMagazine(int weapon, int magazine, int size, int reserve)
        {
            Action<int, int, int, int> publish = _publishMagazine;
            if (publish == null)
                return;

            try
            {
                publish(weapon, magazine, size, reserve);
            }
            catch (Exception ex)
            {
                Fail("PublishMagazine", ex);
            }
        }

        /// <summary>
        /// The shown weapon's meter: <see cref="KindRev"/> or <see cref="KindTank"/>, the percent and the fill
        /// the bar draws, and the cached prompt that replaces the number (null while the number shows).
        /// </summary>
        internal static void PublishMeter(int weapon, int kind, int percent, float fill, string prompt, bool promptDanger)
        {
            Action<int, int, int, float, string, bool> publish = _publishMeter;
            if (publish == null)
                return;

            try
            {
                publish(weapon, kind, percent, fill, prompt, promptDanger);
            }
            catch (Exception ex)
            {
                Fail("PublishMeter", ex);
            }
        }

        /// <summary>The ammo row stopped showing.</summary>
        internal static void ClearAmmo() => Call(_clearAmmo, "ClearAmmo");

        /// <summary>The throwable row's root turned active or inactive.</summary>
        internal static void PublishThrowable(bool shown)
        {
            Action<bool> publish = _publishThrowable;
            if (publish == null)
                return;

            try
            {
                publish(shown);
            }
            catch (Exception ex)
            {
                Fail("PublishThrowable", ex);
            }
        }

        /// <summary>Neither row shows.</summary>
        internal static void Clear() => Call(_clear, "Clear");

        /// <summary>Unregisters and forgets the binding; the next <see cref="Initialize"/> binds again.</summary>
        internal static void Shutdown()
        {
            Action unregister = _unregister;
            Forget();
            if (unregister == null)
                return;

            try
            {
                unregister();
            }
            catch (Exception ex)
            {
                _warn?.Invoke(Tag + "HudAmmoReadout.Unregister failed at shutdown (" + OptionalHudSurfaces.Describe(ex)
                    + "); a HUD theme may keep the last ammo readout until the game closes; check the Y4NGZCore version.");
            }
        }

        /// <summary>Test seam: forget the binding without calling Core, restore the default resolver and drop the log seam.</summary>
        internal static void ResetForTests()
        {
            Forget();
            TypeResolver = DefaultTypeResolver;
            _warn = null;
        }

        private static T Bind<T>(Type store, string name, Type[] parameters) where T : Delegate
        {
            MethodInfo method = store.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, parameters, null);
            return method == null ? null : (T)Delegate.CreateDelegate(typeof(T), method, throwOnBindFailure: false);
        }

        private static void Call(Action call, string member)
        {
            if (call == null)
                return;

            try
            {
                call();
            }
            catch (Exception ex)
            {
                Fail(member, ex);
            }
        }

        // One warning, then inert: Core is told this plugin no longer publishes, so it holds no half state.
        private static void Fail(string member, Exception ex)
        {
            Action unregister = _unregister;
            Forget();
            string unregisterFailure = string.Empty;
            try
            {
                unregister?.Invoke();
            }
            catch (Exception unregisterEx)
            {
                unregisterFailure = "; Unregister failed too (" + OptionalHudSurfaces.Describe(unregisterEx) + ")";
            }

            _warn?.Invoke(Tag + "HudAmmoReadout." + member + " failed (" + OptionalHudSurfaces.Describe(ex) + ")"
                + unregisterFailure + "; the ammo readout is off and " + StockEffect + " until restart; check the Y4NGZCore version.");
        }

        private static void Forget()
        {
            _register = null;
            _unregister = null;
            _publishMagazine = null;
            _publishMeter = null;
            _clearAmmo = null;
            _publishThrowable = null;
            _clear = null;
            _isCompactRequested = null;
        }
    }
}
