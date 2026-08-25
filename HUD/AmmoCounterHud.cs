using GameNetcodeStuff;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using BetterArmory.Ui;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// Compact loaded/reserve display for the held Y4NGZ weapon. Ammo is persistent
    /// state rather than a contextual instruction, so it owns a fixed bottom-right
    /// anchor and never participates in prompt fading or the top-right contract stack.
    /// </summary>
    internal static class AmmoCounterHud
    {
        private static readonly Vector2 Anchor = new Vector2(1f, 0f);

        private const float Right = 28f;
        private const float Bottom = 28f;
        private const float Width = 250f;
        // 96 until the grenade row left this panel with the throw ability (#283); the rule is now
        // the readout's underline rather than a divider between two rows.
        private const float Height = 72f;
        private const float HeaderFontSize = 16f;
        private const float FontSize = 31f;
        private const float TickInterval = 0.1f;

        private static GameObject _canvasObject;
        private static RectTransform _root;
        private static Image _rule;
        private static TextMeshProUGUI _header;
        private static TextMeshProUGUI _text;
        private static TMP_FontAsset _fontCache;
        private static float _nextTickAt;
        private static int _lastMagazine = int.MinValue;
        private static int _lastReserve = int.MinValue;
        private static Color _lastAccent;
        private static Vector2 _motionOffset;
        private static bool _motionSubscribed;
        private static bool _shown;

        internal static void Tick()
        {
            if (Time.unscaledTime < _nextTickAt)
                return;
            _nextTickAt = Time.unscaledTime + TickInterval;

            if (!ArmoryUiStyle.GameplayUiVisible)
            {
                SetPresentationVisible(false);
                return;
            }

            SetPresentationVisible(true);

            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController
                ?? StartOfRound.Instance?.localPlayerController;
            if (player == null || player.isPlayerDead)
            {
                Hide();
                return;
            }

            if (!TryResolveHeldWeaponAmmo(player, out int magazine, out int reserve))
            {
                Hide();
                return;
            }

            EnsureCounter();
            if (_text == null)
                return;

            Show();
            // The permanent second row that read out the hand-grenade reserve and its key was
            // removed on 2026-08-22 (#283): the ability is unregistered, so the row described a
            // reserve nothing could fill or spend.
            if (_lastMagazine != magazine || _lastReserve != reserve)
            {
                _lastMagazine = magazine;
                _lastReserve = reserve;
                _text.SetText("{0:0} / {1:0}", magazine, reserve);
            }

            Color accent = ArmoryUiStyle.CurrentAccentColor;
            if (_lastAccent != accent)
            {
                _lastAccent = accent;
                ApplyTheme();
            }
        }

        internal static void RefreshTheme()
        {
            _lastAccent = ArmoryUiStyle.CurrentAccentColor;
            ApplyTheme();
        }

        internal static void RequestImmediateRefresh()
        {
            _nextTickAt = 0f;
        }

        internal static void SetPresentationVisible(bool visible)
        {
            bool changed = _canvasObject != null && _canvasObject.activeSelf != visible;
            if (changed)
                _canvasObject.SetActive(visible);
            if (!visible)
                Hide();
            else if (changed)
                _nextTickAt = 0f;
        }

        private static void ApplyRootPosition()
        {
            if (_root == null)
                return;

            _root.anchoredPosition = new Vector2(
                -Right + _motionOffset.x,
                Bottom + _motionOffset.y);
        }

        private static void OnHudMotionSampled(Vector2 offset)
        {
            _motionOffset = offset;
            ApplyRootPosition();
        }

        private static bool TryResolveHeldWeaponAmmo(
            PlayerControllerB player,
            out int magazine,
            out int reserve)
        {
            magazine = 0;
            reserve = 0;

            GrabbableObject held = player.currentlyHeldObjectServer;
            if (held == null || held.isPocketed)
                return false;

            if (held is Y4NGZWeaponBase native)
            {
                WeaponConfig config = native.Config;
                if (config == null)
                    return false;

                magazine = native.Magazine;
                reserve = AmmoReserve.Get(config.AmmoType);
                return true;
            }

            Y4NGZWeaponItem legacy = held.GetComponent<Y4NGZWeaponItem>();
            if (legacy != null && legacy.Config != null && legacy.Shotgun != null)
            {
                magazine = legacy.Shotgun.shellsLoaded;
                reserve = AmmoReserve.Get(legacy.Config.AmmoType);
                return true;
            }

            return false;
        }

        private static void Hide()
        {
            _shown = false;
            _lastMagazine = int.MinValue;
            _lastReserve = int.MinValue;
            if (_root != null && _root.gameObject.activeSelf)
                _root.gameObject.SetActive(false);
        }

        private static void Show()
        {
            if (_root == null)
                return;

            if (!_root.gameObject.activeSelf)
                _root.gameObject.SetActive(true);
            if (_shown)
                return;

            _shown = true;
            ApplyRootPosition();
        }

        private static void EnsureCounter()
        {
            if (_text != null)
                return;

            if (!_motionSubscribed)
            {
                // Company owns the parallax sample and pushes it across the theming bridge (#267);
                // without Company the offset stays zero and the counter sits at its anchor.
                ArmoryUiStyle.SubscribeHudMotion(OnHudMotionSampled);
                _motionSubscribed = true;
            }

            if (_canvasObject == null)
            {
                _canvasObject = new GameObject("Y4NGZUpgrades_AmmoCounterCanvas");
                Object.DontDestroyOnLoad(_canvasObject);

                var canvas = _canvasObject.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 104;

                var scaler = _canvasObject.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.matchWidthOrHeight = 1f;
                _canvasObject.SetActive(ArmoryUiStyle.GameplayUiVisible);
            }

            var rootObject = new GameObject(
                "AmmoCounter",
                typeof(RectTransform));
            rootObject.transform.SetParent(_canvasObject.transform, false);
            _root = rootObject.GetComponent<RectTransform>();
            _root.anchorMin = Anchor;
            _root.anchorMax = Anchor;
            _root.pivot = Anchor;
            _root.sizeDelta = new Vector2(Width, Height);
            _root.anchoredPosition = new Vector2(-Right, Bottom);

            _rule = CreateRule(_root);

            var headerObject = new GameObject("Header", typeof(RectTransform));
            headerObject.transform.SetParent(_root, false);
            _header = headerObject.AddComponent<TextMeshProUGUI>();

            var roundsObject = new GameObject("Rounds", typeof(RectTransform));
            roundsObject.transform.SetParent(_root, false);
            _text = roundsObject.AddComponent<TextMeshProUGUI>();

            TMP_FontAsset font = ResolveVanillaFont();
            if (font != null)
            {
                _header.font = font;
                _text.font = font;
            }

            _header.text = "AMMO";
            _header.fontSize = HeaderFontSize;
            _header.fontStyle = FontStyles.Normal;
            _header.alignment = TextAlignmentOptions.TopRight;
            _header.enableWordWrapping = false;
            _header.raycastTarget = false;
            RectTransform headerRect = _header.rectTransform;
            headerRect.anchorMin = new Vector2(0f, 1f);
            headerRect.anchorMax = new Vector2(1f, 1f);
            headerRect.pivot = new Vector2(0.5f, 1f);
            headerRect.anchoredPosition = new Vector2(-4f, -2f);
            headerRect.sizeDelta = new Vector2(-12f, 20f);

            _text.fontSize = FontSize;
            _text.fontStyle = FontStyles.Normal;
            _text.alignment = TextAlignmentOptions.Right;
            _text.characterSpacing = 0f;
            _text.lineSpacing = 0f;
            _text.enableAutoSizing = false;
            _text.enableWordWrapping = false;
            _text.overflowMode = TextOverflowModes.Overflow;
            _text.raycastTarget = false;
            RectTransform roundsRect = _text.rectTransform;
            roundsRect.anchorMin = Vector2.zero;
            roundsRect.anchorMax = Vector2.one;
            roundsRect.pivot = new Vector2(0.5f, 0.5f);
            // 25 while the grenade row occupied the bottom 25 px of the panel (#283).
            roundsRect.offsetMin = new Vector2(10f, 8f);
            roundsRect.offsetMax = new Vector2(-6f, -18f);

            _lastAccent = ArmoryUiStyle.CurrentAccentColor;
            ApplyTheme();
            _root.gameObject.SetActive(false);
        }

        private static Image CreateRule(RectTransform parent)
        {
            var ruleObject = new GameObject(
                "Rule",
                typeof(RectTransform),
                typeof(CanvasRenderer),
                typeof(Image));
            RectTransform rect = ruleObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(1f, 0f);
            rect.anchorMax = new Vector2(1f, 0f);
            rect.pivot = new Vector2(1f, 0.5f);
            // 28 while it divided the rounds readout from the grenade row (#283).
            rect.anchoredPosition = new Vector2(-4f, 4f);
            rect.sizeDelta = new Vector2(132f, 2f);

            Image image = ruleObject.GetComponent<Image>();
            image.raycastTarget = false;
            return image;
        }

        private static void ApplyTheme()
        {
            Color accent = ArmoryUiStyle.CurrentAccentColor;
            if (_header != null)
                _header.color = accent;
            if (_text != null)
                _text.color = accent;
            if (_rule != null)
            {
                Color rule = ArmoryUiStyle.BorderColor;
                rule.a = 0.72f;
                _rule.color = rule;
            }
        }

        private static TMP_FontAsset ResolveVanillaFont()
        {
            if (_fontCache != null)
                return _fontCache;

            HUDManager hud = HUDManager.Instance;
            if (hud != null && hud.clockNumber != null && hud.clockNumber.font != null)
                _fontCache = hud.clockNumber.font;

            return _fontCache;
        }
    }

    [HarmonyPatch(typeof(PlayerControllerB), "Update")]
    internal static class AmmoCounterHudTickPatch
    {
        [HarmonyPostfix]
        private static void PostPlayerUpdate(PlayerControllerB __instance)
        {
            if (__instance == null
                || __instance != GameNetworkManager.Instance?.localPlayerController)
            {
                return;
            }

            AmmoCounterHud.Tick();
        }
    }
}
