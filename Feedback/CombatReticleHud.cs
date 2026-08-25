using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.UI;
using BetterArmory.Ui;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.Interactive.Feedback
{
    internal sealed class CombatReticleHud : MonoBehaviour
    {
        private const float HitPulseDuration = 0.16f;
        private const float FirePulseDuration = 0.18f;
        private const float TargetAcquireDuration = 0.12f;
        private const float CrosshairFadeSpeed = 12f;
        private const float InteractionFadeSpeed = 10f;
        private const float HitBarLength = 18f;
        private const float HitBarThickness = 3f;
        private const float FirePulseGapBoost = 6f;
        private const float StreamOpenGapBoost = 3f;
        private const float DefaultVerticalFov = 66f;
        private const float WeaponAlpha = 0.78f;
        private const float ActiveTargetAlpha = 0.90f;
        private const float DisabledTargetAlpha = 0.40f;

        private static readonly Color ReticleColor = new Color(0.90f, 0.97f, 1f, 1f);
        // Amber is semantic hit confirmation and intentionally does not follow HUD theme colours.
        private static readonly Color HitMarkerColor = new Color(1f, 0.84f, 0.34f, 1f);

        private static CombatReticleHud _instance;
        private static Sprite _pixelSprite;
        private static AudioClip _hitTickClip;
        private static AudioClip _interactTickClip;

        private RectTransform _root;
        private RectTransform _segmentRoot;
        private RectTransform[] _segmentRects;
        private Image[] _segmentImages;
        private ReticleSegment[] _segments;
        private CanvasGroup _hitGroup;
        private RectTransform[] _hitBars;

        private ReticleShape _weaponShape;
        private ReticleShape _targetShape;
        private WeaponConfig _weaponConfig;
        private bool _weaponRequested;
        private bool _targetRequested;
        private float _weaponAlpha;
        private float _targetAlpha;
        private float _lastWeaponRadius = 10f;
        private float _hitPulseStart = -999f;
        private float _targetAcquireStart = -999f;
        private float _lastInteractTickTime = -999f;
        private int _lastActiveTargetKey;

        private PlayerControllerB _capturedCursorPlayer;
        private Image _capturedCursorIcon;
        private bool _capturedCursorEnabled;
        private Sprite _capturedCursorSprite;
        private Color _capturedCursorColor;
        private bool _cursorSuppressed;
        private VanillaCursorIconMode _appliedCursorMode = VanillaCursorIconMode.Show;

        /// <summary>
        /// The throttled pass: resolve the held item and its configured family at 20 Hz. Geometry,
        /// projection, bloom and fades are deliberately left to <see cref="Update"/>.
        /// </summary>
        public static void UpdateWeaponState(PlayerControllerB player)
        {
            if (!ArmoryUiStyle.GameplayUiVisible || !CanPresentForPlayer(player))
            {
                if (_instance != null)
                    _instance.SetWeaponState(ReticleShape.None, null);
                return;
            }

            ReticleShape shape = ReticleShape.None;
            WeaponConfig config = null;
            if (Plugin.CombatFeedbackEnabled != null
                && Plugin.CombatFeedbackEnabled.Value
                && Plugin.CombatFeedbackWeaponCrosshairEnabled != null
                && Plugin.CombatFeedbackWeaponCrosshairEnabled.Value)
            {
                shape = CombatItemClassifier.ResolveReticleShape(
                    player.currentlyHeldObjectServer,
                    out config);
            }

            if (shape == ReticleShape.None && _instance == null)
                return;

            CombatReticleHud hud = Ensure();
            if (hud != null)
                hud.SetWeaponState(shape, config);
        }

        /// <summary>
        /// Called from the unthrottled local-player LateUpdate postfix. The vanilla cursor values are
        /// copied to locals before this method can suppress them, so every Update writer (including
        /// Company CCTV/mainframe writers) has already had its say for the rendered frame.
        /// </summary>
        internal static void CaptureInteractionState(PlayerControllerB player)
        {
            if (!ArmoryUiStyle.GameplayUiVisible || !CanPresentForPlayer(player))
            {
                SetPresentationVisible(false);
                return;
            }

            Image cursorIcon = player.cursorIcon;
            bool capturedEnabled = cursorIcon != null && cursorIcon.enabled;
            Sprite capturedSprite = cursorIcon != null ? cursorIcon.sprite : null;
            Color capturedColor = cursorIcon != null ? cursorIcon.color : Color.white;

            // Keep the restoration snapshot fresh before any branch below can suppress the icon.
            if (_instance != null)
            {
                _instance.CaptureVanillaCursorState(
                    player,
                    cursorIcon,
                    capturedEnabled,
                    capturedSprite,
                    capturedColor);
            }

            bool interactionEnabled = Plugin.WorldFeedbackEnabled != null
                                      && Plugin.WorldFeedbackEnabled.Value
                                      && Plugin.WorldFeedbackInteractionReticleEnabled != null
                                      && Plugin.WorldFeedbackInteractionReticleEnabled.Value;
            if (!interactionEnabled || !capturedEnabled || cursorIcon == null)
            {
                if (_instance != null)
                    _instance.ClearTargetAndRestoreCursor();
                return;
            }

            ReticleShape targetShape;
            if (capturedSprite == player.grabItemIcon)
            {
                // Pickup must win before looking at hoveringOverTrigger: vanilla leaves that field
                // stale on the PhysicsProp branch.
                targetShape = ReticleShape.Pickup;
            }
            else if (player.hoveringOverTrigger != null
                     && !player.hoveringOverTrigger.interactable)
            {
                targetShape = ReticleShape.DisabledInteractable;
            }
            else
            {
                targetShape = ReticleShape.Interactable;
            }

            CombatReticleHud hud = Ensure();
            if (hud == null)
            {
                if (_instance != null)
                    _instance.ClearTargetAndRestoreCursor();
                return;
            }

            if (hud._capturedCursorIcon != cursorIcon || hud._capturedCursorPlayer != player)
            {
                hud.CaptureVanillaCursorState(
                    player,
                    cursorIcon,
                    capturedEnabled,
                    capturedSprite,
                    capturedColor);
            }

            int targetKey = ComputeTargetKey(player, capturedSprite, targetShape);
            bool targetChanged = hud.SetTargetState(targetShape, targetKey);
            if (targetChanged)
                hud.PrimeTargetGeometry();
            hud.ApplyVanillaCursorMode();
        }

        public static void PulseHit()
        {
            if (!ArmoryUiStyle.GameplayUiVisible
                || Plugin.CombatFeedbackEnabled == null
                || !Plugin.CombatFeedbackEnabled.Value
                || Plugin.CombatFeedbackHitMarkerEnabled == null
                || !Plugin.CombatFeedbackHitMarkerEnabled.Value)
            {
                return;
            }

            CombatReticleHud hud = Ensure();
            if (hud == null)
                return;

            hud._hitPulseStart = Time.unscaledTime;
            hud.gameObject.SetActive(true);
            hud.UpdateVisuals();

            if (Plugin.CombatFeedbackHitSoundEnabled != null
                && Plugin.CombatFeedbackHitSoundEnabled.Value
                && HUDManager.Instance != null
                && HUDManager.Instance.UIAudio != null)
            {
                HUDManager.Instance.UIAudio.PlayOneShot(GetHitTickClip(), 0.35f);
            }
        }

        public static void DestroyInstance()
        {
            if (_instance == null)
                return;

            _instance.ClearPresentationAndRestoreCursor();
            Object.Destroy(_instance.gameObject);
            _instance = null;
        }

        internal static void SetPresentationVisible(bool visible)
        {
            if (_instance == null || visible)
                return;

            _instance.ClearPresentationAndRestoreCursor();
        }

        private static bool CanPresentForPlayer(PlayerControllerB player)
        {
            if (player == null || !player.IsOwner || !player.isPlayerControlled)
                return false;
            if (player != GameNetworkManager.Instance?.localPlayerController || player.isPlayerDead)
                return false;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen)
                return false;
            return !player.isTypingChat && !player.inTerminalMenu && !player.inSpecialMenu;
        }

        private static int ComputeTargetKey(
            PlayerControllerB player,
            Sprite sprite,
            ReticleShape shape)
        {
            unchecked
            {
                int key = ((int)shape + 1) * 486187739;
                if (sprite != null)
                    key = (key * 397) ^ sprite.GetInstanceID();

                if (shape != ReticleShape.Pickup && player.hoveringOverTrigger != null)
                    key = (key * 397) ^ player.hoveringOverTrigger.GetInstanceID();
                else if (player.cursorTip != null && !string.IsNullOrEmpty(player.cursorTip.text))
                    key = (key * 397) ^ player.cursorTip.text.GetHashCode();

                return key != 0 ? key : 1;
            }
        }

        private static CombatReticleHud Ensure()
        {
            if (_instance != null)
                return _instance;
            if (HUDManager.Instance == null || HUDManager.Instance.playerScreenTexture == null)
                return null;

            Canvas canvas = HUDManager.Instance.playerScreenTexture.canvas;
            if (canvas == null)
                return null;

            GameObject go = new GameObject("Y4NGZ_CombatReticleHud");
            go.transform.SetParent(canvas.transform, worldPositionStays: false);

            CombatReticleHud hud = go.AddComponent<CombatReticleHud>();
            hud.Build();
            _instance = hud;
            return hud;
        }

        private void Build()
        {
            _root = gameObject.AddComponent<RectTransform>();
            _root.anchorMin = new Vector2(0.5f, 0.5f);
            _root.anchorMax = new Vector2(0.5f, 0.5f);
            _root.pivot = new Vector2(0.5f, 0.5f);
            _root.sizeDelta = new Vector2(800f, 800f);
            _root.anchoredPosition = Vector2.zero;

            GameObject segmentRootObject = new GameObject("ReticleSegments");
            segmentRootObject.transform.SetParent(transform, worldPositionStays: false);
            _segmentRoot = segmentRootObject.AddComponent<RectTransform>();
            ConfigureCenteredRoot(_segmentRoot);

            _segments = new ReticleSegment[ReticleGeometry.PoolSize];
            _segmentRects = new RectTransform[ReticleGeometry.PoolSize];
            _segmentImages = new Image[ReticleGeometry.PoolSize];
            for (int i = 0; i < ReticleGeometry.PoolSize; i++)
                AddPooledSegment(i);

            _hitGroup = CreateGroup("HitMarker");
            _hitBars = new RectTransform[4];
            AddHitBar(0, new Vector2(-9f, 9f), 45f);
            AddHitBar(1, new Vector2(9f, 9f), -45f);
            AddHitBar(2, new Vector2(-9f, -9f), -45f);
            AddHitBar(3, new Vector2(9f, -9f), 45f);
            _hitGroup.alpha = 0f;

            gameObject.SetActive(false);
        }

        private static void ConfigureCenteredRoot(RectTransform rect)
        {
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(800f, 800f);
            rect.anchoredPosition = Vector2.zero;
        }

        private CanvasGroup CreateGroup(string name)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(transform, worldPositionStays: false);
            RectTransform rect = go.AddComponent<RectTransform>();
            ConfigureCenteredRoot(rect);

            CanvasGroup group = go.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            group.interactable = false;
            return group;
        }

        private void AddPooledSegment(int index)
        {
            GameObject segmentObject = new GameObject("ReticleSegment_" + index.ToString("00"));
            segmentObject.transform.SetParent(_segmentRoot, worldPositionStays: false);

            RectTransform rect = segmentObject.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);

            Image image = segmentObject.AddComponent<Image>();
            image.sprite = GetPixelSprite();
            image.raycastTarget = false;
            image.color = ReticleColor;

            _segmentRects[index] = rect;
            _segmentImages[index] = image;
            segmentObject.SetActive(false);
        }

        private void AddHitBar(int index, Vector2 position, float rotation)
        {
            GameObject barObject = new GameObject("HitBar");
            barObject.transform.SetParent(_hitGroup.transform, worldPositionStays: false);

            RectTransform rect = barObject.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(HitBarLength, HitBarThickness);
            rect.anchoredPosition = position;
            rect.localRotation = Quaternion.Euler(0f, 0f, rotation);

            Image image = barObject.AddComponent<Image>();
            image.sprite = GetPixelSprite();
            image.raycastTarget = false;
            image.color = HitMarkerColor;
            _hitBars[index] = rect;
        }

        private void SetWeaponState(ReticleShape shape, WeaponConfig config)
        {
            _weaponRequested = shape != ReticleShape.None;
            if (_weaponRequested)
            {
                _weaponShape = shape;
                _weaponConfig = config;
                gameObject.SetActive(true);
            }
        }

        private bool SetTargetState(ReticleShape shape, int targetKey)
        {
            bool wasRequested = _targetRequested;
            ReticleShape previousShape = _targetShape;
            int previousTargetKey = _lastActiveTargetKey;
            _targetRequested = shape == ReticleShape.Pickup
                               || shape == ReticleShape.Interactable
                               || shape == ReticleShape.DisabledInteractable;
            if (!_targetRequested)
            {
                ClearTargetAndRestoreCursor();
                return false;
            }

            _targetShape = shape;
            bool activeTarget = shape != ReticleShape.DisabledInteractable;
            if (activeTarget && targetKey != _lastActiveTargetKey)
            {
                _targetAcquireStart = Time.unscaledTime;
                if (Time.unscaledTime - _lastInteractTickTime > TargetAcquireDuration)
                {
                    _lastInteractTickTime = Time.unscaledTime;
                    PlayInteractTick();
                }
            }

            _lastActiveTargetKey = activeTarget ? targetKey : 0;
            gameObject.SetActive(true);
            return !wasRequested
                   || previousShape != shape
                   || (activeTarget && previousTargetKey != targetKey);
        }

        /// <summary>
        /// LateUpdate suppresses the vanilla icon in the same rendered frame it captures it. Prime
        /// the already-built pool on a new target before that suppression, so Hide can never leave
        /// a blank frame waiting for this component's next Update.
        /// </summary>
        private void PrimeTargetGeometry()
        {
            _targetAlpha = _targetShape == ReticleShape.DisabledInteractable
                ? DisabledTargetAlpha
                : ActiveTargetAlpha;
            transform.SetAsLastSibling();
            DrawCombinedGeometry(_lastWeaponRadius, 1f);
        }

        private void ClearTargetAndRestoreCursor()
        {
            _targetRequested = false;
            _lastActiveTargetKey = 0;
            RestoreVanillaCursor();
        }

        private void CaptureVanillaCursorState(
            PlayerControllerB player,
            Image cursorIcon,
            bool enabled,
            Sprite sprite,
            Color color)
        {
            if (_capturedCursorIcon != cursorIcon || _capturedCursorPlayer != player)
            {
                RestoreVanillaCursor();
                _capturedCursorPlayer = player;
                _capturedCursorIcon = cursorIcon;
                _capturedCursorColor = color;
            }
            else if (!_cursorSuppressed
                     || _appliedCursorMode != VanillaCursorIconMode.Fade
                     || color.a > 0.001f)
            {
                // Fade is the only mode that mutates colour. Retain the last non-zero baseline while
                // our own alpha-zero write is what the next LateUpdate observes.
                _capturedCursorColor = color;
            }

            _capturedCursorEnabled = enabled;
            _capturedCursorSprite = sprite;
        }

        private void ApplyVanillaCursorMode()
        {
            if (!_targetRequested || _capturedCursorIcon == null)
            {
                RestoreVanillaCursor();
                return;
            }

            VanillaCursorIconMode mode = Plugin.CrosshairVanillaCursorIcon != null
                ? Plugin.CrosshairVanillaCursorIcon.Value
                : VanillaCursorIconMode.Hide;
            if (mode == VanillaCursorIconMode.Show)
            {
                RestoreVanillaCursor();
                return;
            }

            if (_cursorSuppressed && _appliedCursorMode != mode)
                RestoreVanillaCursor();

            if (mode == VanillaCursorIconMode.Hide)
            {
                _capturedCursorIcon.enabled = false;
            }
            else
            {
                Color faded = _capturedCursorColor;
                faded.a = 0f;
                _capturedCursorIcon.color = faded;
            }

            _appliedCursorMode = mode;
            _cursorSuppressed = true;
        }

        private void RestoreVanillaCursor()
        {
            if (!_cursorSuppressed)
                return;

            if (_capturedCursorIcon != null)
            {
                if (_appliedCursorMode == VanillaCursorIconMode.Hide)
                    _capturedCursorIcon.enabled = _capturedCursorEnabled;
                else if (_appliedCursorMode == VanillaCursorIconMode.Fade)
                    _capturedCursorIcon.color = _capturedCursorColor;
            }

            _cursorSuppressed = false;
            _appliedCursorMode = VanillaCursorIconMode.Show;
        }

        private void ReleaseCursorCapture()
        {
            RestoreVanillaCursor();
            _capturedCursorPlayer = null;
            _capturedCursorIcon = null;
            _capturedCursorEnabled = false;
            _capturedCursorSprite = null;
            _capturedCursorColor = Color.white;
        }

        private void ClearPresentationAndRestoreCursor()
        {
            _weaponRequested = false;
            _targetRequested = false;
            _weaponShape = ReticleShape.None;
            _targetShape = ReticleShape.None;
            _weaponConfig = null;
            _weaponAlpha = 0f;
            _targetAlpha = 0f;
            _lastActiveTargetKey = 0;
            ReleaseCursorCapture();

            if (_hitGroup != null)
                _hitGroup.alpha = 0f;
            HideAllSegments();
            gameObject.SetActive(false);
        }

        private void Update()
        {
            UpdateVisuals();
        }

        private void UpdateVisuals()
        {
            if (!ArmoryUiStyle.GameplayUiVisible)
            {
                SetPresentationVisible(false);
                return;
            }

            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (!ReferenceEquals(_capturedCursorPlayer, null)
                && _capturedCursorPlayer != localPlayer)
            {
                _targetRequested = false;
                _lastActiveTargetKey = 0;
                ReleaseCursorCapture();
            }

            transform.SetAsLastSibling();

            float now = Time.unscaledTime;
            bool fireFeedbackEnabled = Plugin.CombatFeedbackWeaponFirePulseEnabled != null
                                       && Plugin.CombatFeedbackWeaponFirePulseEnabled.Value;
            float fireStrength = 0f;
            if (_weaponRequested && fireFeedbackEnabled)
            {
                float fireAge = now - CrosshairSignals.LatestCommittedLocalShotTime;
                if (fireAge >= 0f && fireAge < FirePulseDuration)
                    fireStrength = 1f - fireAge / FirePulseDuration;
            }

            float hitT = Mathf.Clamp01((now - _hitPulseStart) / HitPulseDuration);
            float hitStrength = hitT < 1f ? 1f - hitT * hitT : 0f;
            bool streamOpen = _weaponRequested
                              && _weaponShape == ReticleShape.Stream
                              && fireFeedbackEnabled
                              && CrosshairSignals.ContinuousStreamActive;

            float requestedWeaponAlpha = _weaponRequested
                ? Mathf.Clamp01(WeaponAlpha + fireStrength * 0.22f + (streamOpen ? 0.10f : 0f))
                : 0f;
            _weaponAlpha = Mathf.MoveTowards(
                _weaponAlpha,
                requestedWeaponAlpha,
                Time.unscaledDeltaTime * CrosshairFadeSpeed);

            float requestedTargetAlpha = 0f;
            if (_targetRequested)
            {
                requestedTargetAlpha = _targetShape == ReticleShape.DisabledInteractable
                    ? DisabledTargetAlpha
                    : ActiveTargetAlpha;
            }
            _targetAlpha = Mathf.MoveTowards(
                _targetAlpha,
                requestedTargetAlpha,
                Time.unscaledDeltaTime * InteractionFadeSpeed);

            if (_hitGroup != null)
            {
                _hitGroup.alpha = hitStrength;
                _hitGroup.transform.localScale = Vector3.one
                    * Mathf.Lerp(0.9f, 1.34f, hitT < 1f ? hitT : 1f);
            }

            if (_weaponRequested)
            {
                _lastWeaponRadius = ResolveCrosshairInnerRadius(
                    fireStrength,
                    hitStrength,
                    streamOpen);
            }

            float targetScale = 1f;
            if (_targetRequested && _targetShape != ReticleShape.DisabledInteractable)
            {
                float acquireT = Mathf.Clamp01((now - _targetAcquireStart) / TargetAcquireDuration);
                targetScale = Mathf.Lerp(1f, 1.25f, acquireT);
            }

            DrawCombinedGeometry(_lastWeaponRadius, targetScale);

            if (!_weaponRequested && _weaponAlpha <= 0.001f)
            {
                _weaponShape = ReticleShape.None;
                _weaponConfig = null;
            }
            if (!_targetRequested && _targetAlpha <= 0.001f)
                _targetShape = ReticleShape.None;

            bool anyVisible = _weaponAlpha > 0.001f
                              || _targetAlpha > 0.001f
                              || hitStrength > 0.01f;
            if (!anyVisible)
                gameObject.SetActive(false);
        }

        private void DrawCombinedGeometry(float weaponRadius, float targetScale)
        {
            int weaponCount = 0;
            if (_weaponShape != ReticleShape.None && _weaponAlpha > 0.001f)
            {
                weaponCount = ReticleGeometry.BuildWeapon(
                    _weaponShape,
                    weaponRadius,
                    _segments,
                    0);
            }

            int targetCount = 0;
            if (_targetShape != ReticleShape.None && _targetAlpha > 0.001f)
            {
                targetCount = ReticleGeometry.BuildTarget(
                    _targetShape,
                    targetScale,
                    _segments,
                    weaponCount);
            }

            int total = weaponCount + targetCount;
            for (int i = 0; i < total; i++)
            {
                float alpha = i < weaponCount ? _weaponAlpha : _targetAlpha;
                ApplySegment(i, _segments[i], alpha);
            }

            for (int i = total; i < ReticleGeometry.PoolSize; i++)
            {
                if (_segmentRects[i].gameObject.activeSelf)
                    _segmentRects[i].gameObject.SetActive(false);
            }
        }

        private void ApplySegment(int index, ReticleSegment segment, float alpha)
        {
            RectTransform rect = _segmentRects[index];
            rect.anchoredPosition = new Vector2(segment.X, segment.Y);
            rect.sizeDelta = new Vector2(segment.Width, segment.Height);
            rect.localRotation = Quaternion.Euler(0f, 0f, segment.RotationDegrees);

            Color color = ReticleColor;
            color.a = Mathf.Clamp01(alpha * segment.Opacity);
            _segmentImages[index].color = color;

            if (!rect.gameObject.activeSelf)
                rect.gameObject.SetActive(true);
        }

        private void HideAllSegments()
        {
            if (_segmentRects == null)
                return;
            for (int i = 0; i < _segmentRects.Length; i++)
            {
                if (_segmentRects[i] != null && _segmentRects[i].gameObject.activeSelf)
                    _segmentRects[i].gameObject.SetActive(false);
            }
        }

        private float ResolveCrosshairInnerRadius(
            float fireStrength,
            float hitStrength,
            bool streamOpen)
        {
            float radius = ResolveConeViewRadius();
            if (radius < 0f)
                radius = ResolveFixedFamilyRadius(_weaponShape);

            float pulse = Mathf.Max(fireStrength, hitStrength * 0.75f);
            radius += FirePulseGapBoost * pulse;
            if (streamOpen)
                radius += StreamOpenGapBoost;
            return radius;
        }

        private static float ResolveFixedFamilyRadius(ReticleShape shape)
        {
            switch (shape)
            {
                case ReticleShape.Marksman:
                    return 9f;
                case ReticleShape.Rifle:
                    return 12f;
                case ReticleShape.Shotgun:
                    return 16f;
                case ReticleShape.Stream:
                    return 14f;
                default:
                    return 10f;
            }
        }

        /// <summary>
        /// Radius of the held weapon's current cone in rendered-view units, or -1 when there is no
        /// configured cone. FOV, rendered height, movement, recoil bloom and shot bloom are sampled
        /// every rendered frame through the same WeaponAccuracy authority used by ballistics.
        /// </summary>
        private float ResolveConeViewRadius()
        {
            if (!_weaponRequested || _weaponConfig == null)
                return -1f;
            if (Plugin.CrosshairAccuracySizingEnabled != null
                && !Plugin.CrosshairAccuracySizingEnabled.Value)
            {
                return -1f;
            }
            if (HUDManager.Instance == null || HUDManager.Instance.playerScreenTexture == null)
                return -1f;

            RectTransform screenRect = HUDManager.Instance.playerScreenTexture.rectTransform;
            if (screenRect == null)
                return -1f;

            float viewHeight = screenRect.rect.height;
            if (viewHeight <= 0f)
                return -1f;

            FamilySizing sizing = SizingFor(_weaponConfig.CrosshairFamily);
            bool honestOnly = Plugin.CrosshairHonestSizingOnly == null
                              || Plugin.CrosshairHonestSizingOnly.Value;
            if (_weaponConfig.SpreadIsCosmetic && honestOnly)
                return viewHeight * sizing.CosmeticFraction;

            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController;
            Camera camera = player != null ? player.gameplayCamera : null;
            float fov = camera != null ? camera.fieldOfView : DefaultVerticalFov;

            float radius = WeaponAccuracy.HalfAngleToViewRadius(
                WeaponAccuracy.Sample(player, _weaponConfig),
                viewHeight,
                fov);
            return Mathf.Clamp(
                radius,
                viewHeight * sizing.MinFraction,
                viewHeight * sizing.MaxFraction);
        }

        private readonly struct FamilySizing
        {
            internal readonly float MinFraction;
            internal readonly float MaxFraction;
            internal readonly float CosmeticFraction;

            internal FamilySizing(float minFraction, float maxFraction, float cosmeticFraction)
            {
                MinFraction = minFraction;
                MaxFraction = maxFraction;
                CosmeticFraction = cosmeticFraction;
            }
        }

        private static FamilySizing SizingFor(WeaponCrosshairFamily family)
        {
            switch (family)
            {
                case WeaponCrosshairFamily.Marksman:
                    return new FamilySizing(0.0056f, 0.10f, 0.012f);
                case WeaponCrosshairFamily.Pistol:
                    return new FamilySizing(0.0056f, 0.12f, 0.017f);
                case WeaponCrosshairFamily.ShotgunBracket:
                    return new FamilySizing(0.0200f, 0.34f, 0.150f);
                case WeaponCrosshairFamily.Stream:
                    return new FamilySizing(0.0200f, 0.34f, 0.060f);
                case WeaponCrosshairFamily.Projectile:
                    return new FamilySizing(0.0056f, 0.12f, 0.018f);
                default:
                    return new FamilySizing(0.0056f, 0.14f, 0.027f);
            }
        }

        private static Sprite GetPixelSprite()
        {
            if (_pixelSprite != null)
                return _pixelSprite;

            Texture2D texture = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            texture.SetPixel(0, 0, Color.white);
            texture.Apply();
            texture.hideFlags = HideFlags.HideAndDontSave;
            _pixelSprite = Sprite.Create(
                texture,
                new Rect(0f, 0f, 1f, 1f),
                new Vector2(0.5f, 0.5f));
            _pixelSprite.hideFlags = HideFlags.HideAndDontSave;
            return _pixelSprite;
        }

        private static AudioClip GetHitTickClip()
        {
            if (_hitTickClip != null)
                return _hitTickClip;

            const int sampleRate = 44100;
            const float duration = 0.035f;
            int sampleCount = Mathf.CeilToInt(sampleRate * duration);
            float[] data = new float[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                float time = (float)i / sampleRate;
                float envelope = Mathf.Exp(-time * 95f);
                float tone = Mathf.Sin(2f * Mathf.PI * 1850f * time);
                data[i] = tone * envelope * 0.55f;
            }

            _hitTickClip = AudioClip.Create(
                "Y4NGZ_CombatHitTick",
                sampleCount,
                1,
                sampleRate,
                false);
            _hitTickClip.SetData(data, 0);
            _hitTickClip.hideFlags = HideFlags.HideAndDontSave;
            return _hitTickClip;
        }

        private static void PlayInteractTick()
        {
            if (HUDManager.Instance == null || HUDManager.Instance.UIAudio == null)
                return;
            HUDManager.Instance.UIAudio.PlayOneShot(GetInteractTickClip(), 0.045f);
        }

        private static AudioClip GetInteractTickClip()
        {
            if (_interactTickClip != null)
                return _interactTickClip;

            const int sampleRate = 44100;
            const float duration = 0.028f;
            int sampleCount = Mathf.CeilToInt(sampleRate * duration);
            float[] data = new float[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                float time = (float)i / sampleRate;
                float envelope = Mathf.Exp(-time * 125f);
                float tone = Mathf.Sin(2f * Mathf.PI * 1250f * time);
                data[i] = tone * envelope * 0.28f;
            }

            _interactTickClip = AudioClip.Create(
                "Y4NGZ_InteractTargetTick",
                sampleCount,
                1,
                sampleRate,
                false);
            _interactTickClip.SetData(data, 0);
            _interactTickClip.hideFlags = HideFlags.HideAndDontSave;
            return _interactTickClip;
        }
    }
}
