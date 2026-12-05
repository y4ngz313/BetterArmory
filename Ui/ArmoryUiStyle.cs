using System;
using System.Reflection;
using UnityEngine;

namespace BetterArmory.Ui
{
    /// <summary>
    /// Better Armory's optional bridge to Y4NGZUI's shared theme/visibility/motion surfaces.
    ///
    /// This assembly deliberately holds no compile-time reference to Y4NGZUI or Y4NGZCompany, so
    /// the values arrive one of two ways:
    ///
    /// <list type="number">
    /// <item>Hardcoded defaults: the authored Vanilla table, the out-of-the-box colour preset, whose
    /// accent is the stock stamina meter's ink.</item>
    /// <item>A cached, name-only reflection read of Y4NGZUI when installed, then the legacy
    /// Contracted facade, so a selected Green or Blue preset still reaches the ammo counter
    /// and the HUD follows the shared gameplay visibility gate.</item>
    /// </list>
    ///
    /// Theme and visibility are polled by their consumers on their own tick, which is what they
    /// already did in-process. HUD parallax is the one value that must be pushed, so
    /// <see cref="SubscribeHudMotion"/> binds the shared event by name and fans it out (#267).
    /// </summary>
    internal static class ArmoryUiStyle
    {
        private enum Slot
        {
            Accent,
            Dim,
            Faint,
            Panel,
            Backplate,
            Border,
            White,
            Muted,
            Warning,
            Danger
        }

        // The provider's static Color property for each slot, by Slot ordinal.
        private static readonly string[] SlotNames =
        {
            "Accent", "Dim", "Faint", "Panel", "Backplate", "Border", "White", "Muted", "Warning", "Danger",
        };

        // The authored Vanilla table (#RRGGBBAA) by Slot ordinal, copied once from Core's
        // UiPalette.Vanilla. That table and Y4NGZCompany docs/ui-presentation/11-color-themes-and-performance.md
        // are the source of truth: change a hex there first, then here. Read only when no theme
        // provider is loaded.
        private static readonly Color[] VanillaTable =
        {
            Rgba(0xFF7600FF), // Accent
            Rgba(0xF36400E0), // Dim
            Rgba(0x8A40003D), // Faint
            Rgba(0x2A0A00E0), // Panel
            Rgba(0x2A0A00D1), // Backplate
            Rgba(0xFF760099), // Border
            Rgba(0xFFFFFFFF), // White
            Rgba(0x959595D9), // Muted
            Rgba(0xFFD000FF), // Warning
            Rgba(0xDB211AFF), // Danger
        };

        // A provider older than the Backplate and Border slots derives them as its palette did.
        private const float DerivedBackplateAlpha = 0.82f;
        private const float DerivedBorderAlpha = 0.6f;

        private const string Y4ngzUiGuid = "com.y4ngz.ui";
        private const string Y4ngzUiAssemblyName = "Y4NGZUI";

        private static readonly string[] UiThemeTypeNames =
        {
            "Y4NGZUI.UiTheme",
            "Y4NGZCompany.Experience.UITheme.UiTheme",
        };
        private static readonly string[] VisibilityTypeNames =
        {
            "Y4NGZUI.GameplayUiVisibility",
            "Y4NGZCompany.Experience.UITheme.GameplayUiVisibility",
        };
        private static readonly string[] HudMotionTypeNames =
        {
            "Y4NGZUI.GameplayHudMotion",
            "Y4NGZCompany.Experience.UITheme.GameplayHudMotion",
        };

        private static bool _resolved;
        private static bool _themeFound;
        private static readonly PropertyInfo[] SlotProperties = new PropertyInfo[SlotNames.Length];
        private static PropertyInfo _overhaulProperty;
        private static PropertyInfo _visibilityProperty;

        /// <summary>Accent colour for weapon HUD text and reticle chrome.</summary>
        internal static Color CurrentAccentColor => Read(Slot.Accent);

        internal static Color DimColor => Read(Slot.Dim);

        internal static Color FaintColor => Read(Slot.Faint);

        internal static Color PanelColor => Read(Slot.Panel);

        internal static Color BackplateColor => Read(Slot.Backplate);

        /// <summary>Panel rule colour: the palette's Border slot.</summary>
        internal static Color BorderColor => Read(Slot.Border);

        internal static Color WhiteColor => Read(Slot.White);

        internal static Color MutedColor => Read(Slot.Muted);

        internal static Color WarningColor => Read(Slot.Warning);

        internal static Color DangerColor => Read(Slot.Danger);

        /// <summary>
        /// Whether the drawn HUD theme is Vanilla (<c>GlobalUiOverhaulEnabled</c> is false; Hairline
        /// turns it on). True when no theme type or property is found, or the read throws, so an
        /// install without Y4NGZUI draws the stock look (#1523 W7-F). Read on the consumer's 10 Hz tick,
        /// like <see cref="CurrentAccentColor"/>, never per frame.
        /// </summary>
        internal static bool VanillaHudTheme
        {
            get
            {
                Resolve();
                if (_overhaulProperty == null)
                    return true;

                try { return !(bool)_overhaulProperty.GetValue(null); }
                catch (Exception ex)
                {
                    Failed("UiTheme.GlobalUiOverhaulEnabled", "the weapon HUD draws the stock look", ex);
                    return true;
                }
            }
        }

        /// <summary>
        /// Whether the gameplay HUD should be presenting at all. Defaults to true when neither
        /// shared surface is installed, which is the same answer the vanilla HUD gives.
        /// </summary>
        internal static bool GameplayUiVisible
        {
            get
            {
                Resolve();
                if (_visibilityProperty != null)
                {
                    try { return (bool)_visibilityProperty.GetValue(null); }
                    catch (Exception ex) { Failed("GameplayUiVisibility.IsVisible", "the weapon HUD stays visible", ex); }
                }

                return true;
            }
        }

        /// <summary>
        /// Last parallax offset Company sampled, or zero — which is both the value it reports for a
        /// still player and the correct standing answer when Company is absent.
        /// </summary>
        internal static Vector2 HudMotionOffset { get; private set; }

        private static Action<Vector2> _motionListeners;
        private static bool _motionSubscribed;

        /// <summary>
        /// Subscribes <paramref name="listener"/> to Y4NGZUI's HUD parallax (#267), using the
        /// legacy facade only as a fallback. The shared owner samples and pushes an offset; this
        /// binds that event by name once and fans it out, so a HUD element here parallaxes with the
        /// rest of the gameplay HUD instead of sitting still while everything around it moves.
        ///
        /// Called from the consumer's own build path rather than at plugin load: the shared type may
        /// not exist, and a HUD that never builds should not subscribe at all. Safe to
        /// call repeatedly — the reflective hook is installed once.
        /// </summary>
        internal static void SubscribeHudMotion(Action<Vector2> listener)
        {
            if (listener == null)
                return;

            _motionListeners += listener;
            EnsureMotionSubscription();
            listener(HudMotionOffset);
        }

        private static void EnsureMotionSubscription()
        {
            if (_motionSubscribed)
                return;
            _motionSubscribed = true;

            try
            {
                Type motion = FindFirstType(HudMotionTypeNames);
                EventInfo sampled = motion?.GetEvent(
                    "MotionSampled", BindingFlags.Public | BindingFlags.Static);
                if (sampled == null)
                {
                    if (Y4ngzUiLoaded())
                        Missing(motion == null ? "GameplayHudMotion" : "GameplayHudMotion.MotionSampled", "HUD parallax stays at zero");
                    return;
                }

                MethodInfo handler = typeof(ArmoryUiStyle).GetMethod(
                    nameof(OnHudMotionSampled), BindingFlags.NonPublic | BindingFlags.Static);
                sampled.AddEventHandler(
                    null, Delegate.CreateDelegate(sampled.EventHandlerType, handler));

                // Seed from the live value: a HUD element built mid-round would otherwise sit at
                // zero until the next sample, which reads as a snap once motion resumes.
                PropertyInfo current = motion.GetProperty(
                    "CurrentOffset", BindingFlags.Public | BindingFlags.Static);
                if (current != null && current.GetValue(null) is Vector2 offset)
                    HudMotionOffset = offset;
                if (current == null && Y4ngzUiLoaded())
                    Missing("GameplayHudMotion.CurrentOffset", "HUD parallax starts at zero");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory] HUD parallax is unavailable: {ex.Message}. Weapon HUD elements " +
                    "sit at their authored anchors.");
            }
        }

        private static void OnHudMotionSampled(Vector2 offset)
        {
            HudMotionOffset = offset;
            try { _motionListeners?.Invoke(offset); }
            catch (Exception ex) { Failed("HUD motion listener", "that HUD element misses this parallax sample", ex); }
        }

        /// <summary>
        /// The provider's slot; a provider without it derives Backplate from Panel and Border from
        /// Accent; with no provider, or a failed read, the Vanilla table answers. Every provider that
        /// predates White draws it pure white, which is also the table's White.
        /// </summary>
        private static Color Read(Slot slot)
        {
            Resolve();
            if (TryReadProvider(slot, out Color color))
                return color;

            if (_themeFound && SlotProperties[(int)slot] == null)
            {
                if (slot == Slot.Backplate && TryReadProvider(Slot.Panel, out Color panel))
                    return WithAlpha(panel, DerivedBackplateAlpha);
                if (slot == Slot.Border && TryReadProvider(Slot.Accent, out Color accent))
                    return WithAlpha(accent, DerivedBorderAlpha);
            }

            return VanillaTable[(int)slot];
        }

        private static bool TryReadProvider(Slot slot, out Color color)
        {
            PropertyInfo property = SlotProperties[(int)slot];
            if (property != null)
            {
                try
                {
                    if (property.GetValue(null) is Color value)
                    {
                        color = value;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Failed("UiTheme." + SlotNames[(int)slot], "that palette slot uses the built-in Vanilla table", ex);
                }
            }

            color = default;
            return false;
        }

        private static Color WithAlpha(Color color, float alpha)
        {
            color.a = alpha;
            return color;
        }

        // 0xRRGGBBAA, as the authored tables are written.
        private static Color Rgba(uint rgba)
        {
            return new Color32((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            Type uiTheme = FindFirstType(UiThemeTypeNames);
            if (uiTheme != null)
            {
                _themeFound = true;
                for (int i = 0; i < SlotNames.Length; i++)
                {
                    PropertyInfo property = uiTheme.GetProperty(SlotNames[i], BindingFlags.Public | BindingFlags.Static);
                    SlotProperties[i] = property != null && property.PropertyType == typeof(Color) ? property : null;
                }

                _overhaulProperty = uiTheme.GetProperty("GlobalUiOverhaulEnabled", BindingFlags.Public | BindingFlags.Static);

                if (uiTheme.Assembly.GetName().Name == Y4ngzUiAssemblyName)
                {
                    for (int i = 0; i < SlotNames.Length; i++)
                    {
                        // A provider older than Backplate, Border and White lacks them by design.
                        bool optional = i == (int)Slot.Backplate || i == (int)Slot.Border || i == (int)Slot.White;
                        if (SlotProperties[i] == null && !optional)
                            Missing("UiTheme." + SlotNames[i], "that palette slot uses the built-in Vanilla table");
                    }

                    if (_overhaulProperty == null)
                        Missing("UiTheme.GlobalUiOverhaulEnabled", "the weapon HUD draws the stock look");
                }
            }
            else if (Y4ngzUiLoaded())
            {
                Missing("UiTheme", "the weapon HUD uses the built-in Vanilla palette");
            }

            Type visibility = FindFirstType(VisibilityTypeNames);
            if (visibility != null)
                _visibilityProperty = visibility.GetProperty("IsVisible", BindingFlags.Public | BindingFlags.Static);
            if (_visibilityProperty == null && Y4ngzUiLoaded())
                Missing("GameplayUiVisibility.IsVisible", "the weapon HUD ignores the shared visibility gate");
        }

        private static bool Y4ngzUiLoaded()
        {
            return BepInEx.Bootstrap.Chainloader.PluginInfos != null
                && BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Y4ngzUiGuid);
        }

        // A loaded Y4NGZUI lacks a type or member, or has it in another shape. One Warning per member per session.
        private static void Missing(string member, string effect)
        {
            if (!Y4NGZUpgrades.LogGate.Once("BetterArmory.UiStyle.missing:" + member, Y4NGZUpgrades.LogScope.Session))
                return;

            Plugin.Log?.LogWarning("[BetterArmory.UiStyle] Y4NGZUI has no " + member + " (or it has another shape); "
                + effect + "; check that Y4NGZUI and Better Armory are the same release.");
        }

        // A reflected call into Y4NGZUI threw. One Warning per member per session; the exception text goes to Debug.
        private static void Failed(string member, string effect, Exception ex)
        {
            if (!Y4NGZUpgrades.LogGate.Once("BetterArmory.UiStyle.failed:" + member, Y4NGZUpgrades.LogScope.Session))
                return;

            Plugin.Log?.LogWarning("[BetterArmory.UiStyle] " + member + " failed ("
                + Y4NGZUpgrades.UITheme.OptionalHudSurfaces.Describe(ex) + "); " + effect
                + "; check that Y4NGZUI and Better Armory are the same release.");
            Plugin.Log?.LogDebug(ex.ToString());
        }

        private static Type FindFirstType(string[] fullNames)
        {
            for (int i = 0; i < fullNames.Length; i++)
            {
                Type type = FindType(fullNames[i]);
                if (type != null)
                    return type;
            }

            return null;
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type type = assembly.GetType(fullName, throwOnError: false);
                    if (type != null)
                        return type;
                }
                catch
                {
                }
            }

            return null;
        }
    }
}
