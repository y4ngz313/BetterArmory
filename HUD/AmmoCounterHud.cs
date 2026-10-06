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
    ///
    /// WHERE IT DRAWS (#403). The panel lives INSIDE the vanilla HUD canvas
    /// (<c>HUDManager.playerScreenTexture.canvas</c>), as a sibling placed BEFORE the pause
    /// menu's own top-level node, so the quick menu paints over it exactly as it paints over
    /// every vanilla HUD element. It used to own a ScreenSpaceOverlay canvas at sortingOrder 104,
    /// and an overlay canvas draws over the vanilla camera-space canvas no matter what sorts
    /// inside it: with the game paused the readout sat on top of the menu on any install where
    /// Y4NGZUI's visibility gate was absent to hide it (the Test 3 profile, 2026-09-05). The
    /// vanilla canvas may scale differently from the 1920x1080 reference this panel is authored
    /// at, so the root carries a compensating scale and its offsets are expressed in canvas
    /// units; on a canvas that already scales by height to 1080 the ratio is exactly 1.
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
        private static Canvas _hostCanvas;
        private static Transform _pauseMenuAnchor;
        private static float _scaleRatio = 1f;
        private static bool _hostLayoutLogged;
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

            PlayerControllerB player = LocalPlayerLookup.Resolve();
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

            KeepBeneathPauseMenu();
            ApplyHostScaleIfChanged();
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
                Bottom + _motionOffset.y) * Mathf.Max(0.001f, _scaleRatio);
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
            // Unity's overloaded null: a scene teardown that took the vanilla canvas with it
            // leaves both references destroyed, and the panel rebuilds on the next canvas.
            if (_text != null && _root != null)
                return;

            Canvas canvas = ResolveVanillaHudCanvas();
            if (canvas == null)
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
                // A plain stretched host under the vanilla canvas - no Canvas component, no
                // scaler, no sorting order of its own. Everything about WHERE it draws is decided
                // by hierarchy, which is the one thing an overlay canvas could not express.
                _canvasObject = new GameObject("Y4NGZUpgrades_AmmoCounterHost", typeof(RectTransform));
                _canvasObject.layer = canvas.gameObject.layer;
                RectTransform host = _canvasObject.GetComponent<RectTransform>();
                host.SetParent(canvas.transform, false);
                host.anchorMin = Vector2.zero;
                host.anchorMax = Vector2.one;
                host.pivot = new Vector2(0.5f, 0.5f);
                host.offsetMin = Vector2.zero;
                host.offsetMax = Vector2.zero;
                host.localScale = Vector3.one;
                _hostCanvas = canvas;
                _pauseMenuAnchor = null;
                _scaleRatio = -1f;
                KeepBeneathPauseMenu();
                _canvasObject.SetActive(ArmoryUiStyle.GameplayUiVisible);
            }

            var rootObject = new GameObject(
                "AmmoCounter",
                typeof(RectTransform));
            rootObject.layer = _canvasObject.layer;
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

            foreach (Transform child in _root.GetComponentsInChildren<Transform>(true))
                child.gameObject.layer = _canvasObject.layer;

            _lastAccent = ArmoryUiStyle.CurrentAccentColor;
            ApplyTheme();
            ApplyHostScaleIfChanged();
            _root.gameObject.SetActive(false);
        }

        /// <summary>
        /// The canvas every other Y4NGZ HUD surface in this repository already attaches to (the
        /// reticle, the player-menu hint, the vignettes): vanilla's own, which hosts the quick
        /// menu. <c>HUDContainer</c> is the fallback for a HUDManager whose screen texture is not
        /// wired yet.
        /// </summary>
        private static Canvas ResolveVanillaHudCanvas()
        {
            HUDManager hud = HUDManager.Instance;
            if (hud == null)
                return null;
            if (hud.playerScreenTexture != null && hud.playerScreenTexture.canvas != null)
                return hud.playerScreenTexture.canvas;
            if (hud.HUDContainer != null)
                return hud.HUDContainer.GetComponentInParent<Canvas>();
            return null;
        }

        /// <summary>
        /// The pause menu's top-level node under the canvas: <c>QuickMenuManager.menuContainer</c>
        /// walked up to the canvas's direct child. Null until the local player and its quick menu
        /// exist, which is why the placement is re-checked on the tick rather than decided once.
        /// </summary>
        private static Transform ResolvePauseMenuAnchor(Canvas canvas)
        {
            PlayerControllerB player = LocalPlayerLookup.Resolve();
            QuickMenuManager menu = player != null ? player.quickMenuManager : null;
            GameObject container = menu != null ? menu.menuContainer : null;
            return container != null ? CanvasLevelAncestor(container.transform, canvas.transform) : null;
        }

        private static Transform CanvasLevelAncestor(Transform node, Transform canvasRoot)
        {
            while (node != null && node.parent != canvasRoot)
                node = node.parent;
            return node;
        }

        /// <summary>
        /// Sibling order IS draw order inside one canvas: a later sibling paints over an earlier
        /// one. The host is kept immediately before the pause menu's node, so the menu covers the
        /// panel and everything vanilla draws after the menu (death screen, cursor) still does.
        /// Falls back to "just after the in-game HUD container" while the quick menu is not yet
        /// resolvable, which is before the pause menu in vanilla's own hierarchy.
        /// </summary>
        private static void KeepBeneathPauseMenu()
        {
            if (_canvasObject == null || _hostCanvas == null)
                return;

            Transform host = _canvasObject.transform;
            if (_pauseMenuAnchor == null)
                _pauseMenuAnchor = ResolvePauseMenuAnchor(_hostCanvas);

            if (_pauseMenuAnchor != null)
            {
                int anchorIndex = _pauseMenuAnchor.GetSiblingIndex();
                if (host.GetSiblingIndex() > anchorIndex)
                    host.SetSiblingIndex(anchorIndex);
                return;
            }

            GameObject hudContainer = HUDManager.Instance != null ? HUDManager.Instance.HUDContainer : null;
            Transform hudAnchor = hudContainer != null
                ? CanvasLevelAncestor(hudContainer.transform, _hostCanvas.transform)
                : null;
            if (hudAnchor != null && host.GetSiblingIndex() > hudAnchor.GetSiblingIndex() + 1)
                host.SetSiblingIndex(hudAnchor.GetSiblingIndex() + 1);
        }

        /// <summary>
        /// The panel is authored in 1920x1080 units scaled by screen HEIGHT (the overlay canvas it
        /// used to own ran ScaleWithScreenSize, match 1). The vanilla canvas applies its own scale
        /// factor to everything under it, so the root is scaled by the ratio of the two and its
        /// anchored offsets are multiplied the same way. Re-evaluated on the 10 Hz tick because a
        /// resolution change moves both terms.
        /// </summary>
        private static void ApplyHostScaleIfChanged()
        {
            if (_root == null || _hostCanvas == null)
                return;

            float reference = Mathf.Max(0.001f, Screen.height / 1080f);
            float canvasScale = Mathf.Max(0.001f, _hostCanvas.scaleFactor);
            float ratio = reference / canvasScale;
            if (Mathf.Abs(ratio - _scaleRatio) <= 0.0005f)
                return;

            _scaleRatio = ratio;
            _root.localScale = Vector3.one * ratio;
            ApplyRootPosition();

            if (!_hostLayoutLogged)
            {
                _hostLayoutLogged = true;
                BetterArmory.Plugin.Log?.LogInfo(
                    $"[AmmoCounterHud] hosted under vanilla canvas '{_hostCanvas.name}' " +
                    $"({_hostCanvas.renderMode}, scaleFactor {canvasScale:F3}); panel scale ratio " +
                    $"{ratio:F3}; pause-menu anchor {(_pauseMenuAnchor != null ? _pauseMenuAnchor.name : "unresolved")}.");
            }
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
