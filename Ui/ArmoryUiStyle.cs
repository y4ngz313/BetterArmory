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
    /// <item>Hardcoded defaults that reproduce the shipped look exactly — the Orange preset that
    /// has been the out-of-the-box palette since UI theming shipped.</item>
    /// <item>A cached, name-only reflection read of Y4NGZUI when installed, then the legacy
    /// Contracted facade, so a selected Blue or Green theme still reaches the ammo counter and the
    /// HUD follows the shared gameplay visibility gate.</item>
    /// </list>
    ///
    /// Theme and visibility are polled by their consumers on their own tick, which is what they
    /// already did in-process. HUD parallax is the one value that must be pushed, so
    /// <see cref="SubscribeHudMotion"/> binds the shared event by name and fans it out (#267).
    /// </summary>
    internal static class ArmoryUiStyle
    {
        /// <summary>
        /// The Orange preset's accent, i.e. <c>Color.HSVToRGB(0.065f, 0.94f, 1f)</c>, which is what
        /// <c>UiPalette.For(UiColorTheme.Orange).Accent</c> evaluates to.
        /// </summary>
        private static readonly Color FallbackAccent = new Color(1f, 0.4266f, 0.06f, 1f);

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
        private static PropertyInfo _accentProperty;
        private static PropertyInfo _visibilityProperty;

        /// <summary>Accent colour for weapon HUD text and reticle chrome.</summary>
        internal static Color CurrentAccentColor
        {
            get
            {
                Resolve();
                if (_accentProperty != null)
                {
                    try { return (Color)_accentProperty.GetValue(null); }
                    catch { }
                }

                return FallbackAccent;
            }
        }

        /// <summary>Panel rule colour. The shared palette derives it as the accent at 0.6 alpha.</summary>
        internal static Color BorderColor
        {
            get
            {
                Color border = CurrentAccentColor;
                border.a = 0.6f;
                return border;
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
                    catch { }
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
                    return;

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
            catch { }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            Type uiTheme = FindFirstType(UiThemeTypeNames);
            if (uiTheme != null)
                _accentProperty = uiTheme.GetProperty("Accent", BindingFlags.Public | BindingFlags.Static);

            Type visibility = FindFirstType(VisibilityTypeNames);
            if (visibility != null)
                _visibilityProperty = visibility.GetProperty("IsVisible", BindingFlags.Public | BindingFlags.Static);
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
