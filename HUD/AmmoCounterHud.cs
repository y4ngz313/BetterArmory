using System.Globalization;
using BepInEx.Configuration;
using GameNetcodeStuff;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using BetterArmory.Ui;
using Y4NGZUpgrades.Gui;
using Y4NGZUpgrades.UITheme;
using Y4NGZUpgrades.Weapons;
using Y4NGZUpgrades.Weapons.Patches;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// Compact loaded/spare display for the held Y4NGZ weapon; the spare is the family's
    /// <see cref="AmmoStorage"/> count (the reserve, or the rounds in its boxes in the slots while
    /// <c>[Storage] Mode</c> keeps it as inventory items). Ammo is persistent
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
    ///
    /// THE THROWABLE ROW (#543, #647). A 250x66 sibling stays at the bottom-right inset,
    /// with a compact swap-key band above the large throw-key band. The throwable sprite
    /// carries a small xN overlay; the swap sprite uses <> when its icon is missing.
    /// A held throwable underlines its band and dims the last carried weapon's readout.
    /// Both roots share the vanilla clock font and accent, host scale and pause-menu layering.
    /// The row fades over 0.35 s; a manual swap clicks and flashes its badge for half a second.
    /// "HUD / Throwable Widget" off keeps the row hidden entirely, and so does a
    /// <c>[Storage] Mode</c> that keeps throwables as inventory items: a held one is then an
    /// ordinary item in hand, which neither dims nor remembers the last weapon's readout.
    ///
    /// UNDER Y4NGZUI'S IMMERSIVE HOTBAR. While <c>HotbarAmmoHostBridge.OwnsAmmoReadout</c> is true
    /// (read once per frame), neither the panel nor the row draws; the widget's state, fade and swap
    /// sound keep running and <see cref="TryGetThrowable"/> feeds them to the hotbar, so the row
    /// returns mid-fade when the read turns false.
    ///
    /// UNDER A COMPACT HUD THEME. While a theme requests the compact layout through Y4NGZCore's
    /// <c>HudAmmoReadout</c> (<see cref="AmmoReadoutBridge"/>, read once per frame with the visor's
    /// ownership), both rows are slices of one 174 px envelope: the ammo slice never moves, the
    /// throwable row is one line above it (or in its place) and hides its swap key, sprite and
    /// &lt;&gt; unless another kind has a reserve. A switch either way changes only positions, sizes,
    /// alignment and the swap visibility; the fade, the held state and the swap click carry over.
    /// Each pass publishes what the ammo row shows, and each change of the throwable root's active
    /// state, to that store.
    /// </summary>
    internal static class AmmoCounterHud
    {
        private static readonly Vector2 Anchor = new Vector2(1f, 0f);

        private const float TickInterval = 0.1f;

        private static GameObject _canvasObject;
        private static Canvas _hostCanvas;
        private static Transform _pauseMenuAnchor;
        private static float _scaleRatio = 1f;
        private static bool _hostLayoutLogged;
        private static RectTransform _root;
        private static CanvasGroup _ammoGroup;
        private static AmmoThrowableLayout _layout;
        private static PlayerControllerB _readoutPlayer;
        private static GrabbableObject _lastWeapon;
        private static Image _rule;
        private static TextMeshProUGUI _header;
        private static TextMeshProUGUI _text;
        private static float _nextTickAt;
        // The frame-start read (the visor's ownership, a theme's compact request, the selector stamps)
        // and the throwable fade. _layout.Compact, resolved from it on the pass, is the mode every
        // position writer follows.
        private static readonly AmmoHudFrame Frame = new AmmoHudFrame();
        private static int _lastMagazine = int.MinValue;
        private static int _lastReserve = int.MinValue;
        // The resolved row ink (the palette accent), the palette white the Vanilla digits and the swap
        // flash use, and the palette danger the rev warning uses. Re-resolved on the 10 Hz tick; every
        // stock paint and the swap flash read these, never the provider.
        private static Color _rowInk;
        private static Color _rowWhite;
        private static Color _rowDanger;
        private static bool _rowInkResolved;
        // The drawn HUD theme the ink was resolved under: the digits are white only under Vanilla (#1523 W8-A).
        private static bool _rowVanillaTheme;
        private static Vector2 _motionOffset;
        private static bool _motionSubscribed;
        // The host's AmmoRow slot (#1523): a HUD theme restyles both rows through it, and while it is
        // not themed the rows draw the stock look.
        private static readonly OptionalHudSurfaceSlot AmmoRowSlot =
            OptionalHudSurfaces.CreateSlot(OptionalHudSurfaces.AmmoRow);
        private const float TitleStripHeight = 22f;
        private static bool _shown;

        // The idle row reuses the selector snapshot. A held kind reads the post-consumption
        // reserve on the same 10 Hz pass, then includes the unit still in hand.
        private const float SwapBadgeFontSize = 13f;
        private const float ThrowBadgeFontSize = AmmoHudLook.NumbersFontSize;
        private const float ThrowCountFontSize = 12f;
        private const float ThrowLabelFontSize = AmmoHudLook.NumbersFontSize * 0.5f;
        private const float ThrowMinFontSize = 9f;
        // The throwable texts' stock alignment; the compact line right-aligns each of them.
        private const TextAlignmentOptions LabelStockAlignment = TextAlignmentOptions.Left;
        private const TextAlignmentOptions ThrowKeyStockAlignment = TextAlignmentOptions.Center;
        private const TextAlignmentOptions CountStockAlignment = TextAlignmentOptions.Left;
        private const float ThrowFlashSeconds = 0.5f;
        // Re-read both resolved key labels together so rebinds appear without per-tick strings.
        private const float ThrowableKeyLabelRefreshSeconds = 1f;

        // The reserve of one kind, for "another kind has a reserve"; cached, because a method-group
        // conversion allocates every time.
        private static readonly System.Func<ThrowableKind, int> ReserveOfKind = ThrowableSelector.ReserveOf;
        // Icon sprites per kind, resolved once each (a miss is cached as null and falls back to text).
        private static readonly Sprite[] ThrowIcons = new Sprite[ThrowableSelectorModel.KindCount];
        private static readonly bool[] ThrowIconResolved = new bool[ThrowableSelectorModel.KindCount];

        private static RectTransform _throwRoot;
        private static CanvasGroup _throwGroup;
        private static Image _throwIcon;
        private static Image _throwHighlight;
        private static TextMeshProUGUI _throwLabel;
        private static TextMeshProUGUI _throwBadge;
        private static TextMeshProUGUI _throwKeyBadge;
        private static Image _swapIcon;
        private static TextMeshProUGUI _swapGlyph;
        private static TextMeshProUGUI _swapBadge;
        private static bool _hasSwapArt;
        // What the throwable line was last laid out from: the mode, the swap and icon choices and each
        // measured text's typography. A content change of a measured text clears _lineValid.
        private static bool _lineValid;
        private static bool _lineCompact;
        private static bool _lineSwapShown;
        private static bool _lineIconShown;
        private static float _lineWidth = AmmoThrowableLayout.Width;
        private static MeasuredText _measuredKey;
        private static MeasuredText _measuredCount;
        private static MeasuredText _measuredSwap;
        private static MeasuredText _measuredLabel;
        private static QuickMenuManager _throwMenu;
        private static bool _throwRunning;
        private static bool _throwHasReserve;
        private static bool _throwGameplayVisible;
        private static float _lastThrowAlpha = -1f;
        private static bool _throwShown;
        private static bool _throwFlashing;
        private static int _lastThrowKind = int.MinValue;
        private static int _lastThrowCount = int.MinValue;
        private static string _swapKeyLabel;
        private static string _throwKeyLabel;
        private static float _nextThrowableKeyLabelAt;
        // What the 10 Hz pass last gave the widget, for the hotbar feed (TryGetThrowable): the kind,
        // the widget's count and whether a throwable is in hand.
        private static ThrowableKind _feedKind;
        private static int _feedCount;
        private static bool _feedHeld;

        // Chainsaw rev meter (#531). The panel shows it instead of magazine/reserve while the held
        // weapon is a melee native with an IChainsawHudSource, headed REV, or an extinguisher
        // (#675), whose charge meter is the same form headed TANK; every other weapon never enters it.
        private const string AmmoHeader = "AMMO";
        private const string RevHeader = "REV";
        private const string TankHeader = "TANK";
        private const string PullingText = "PULLING";
        // Re-read the reload key label at this cadence while the "PULL [key]" prompt shows (Empty or
        // Starting), so a rebind appears; KeyLabel builds a new string per read, which is why it is
        // not per tick.
        private const float PullKeyLabelRefreshSeconds = 1f;
        private const int NoRevState = -1;

        private static bool _revHeader;
        // The meter header for the weapon last resolved into rev mode (REV or TANK), chosen in
        // TryResolveWeaponAmmo, and the one SetRevHeader last wrote, so a switch between two
        // meter weapons rewrites it.
        private static string _revHeaderText = RevHeader;
        private static string _shownRevHeaderText;
        private static GameObject _revBar;
        private static Image _revBack;
        private static Image _revFill;
        private static RectTransform _revFillRect;
        private static int _lastRevState = NoRevState;
        private static int _lastRevPercent = int.MinValue;
        private static float _lastRevFill = -1f;
        private static string _pullKeyLabel;
        private static string _pullText;
        // The Starting prompt as drawn and published, rebuilt only when the key or a pull count changes.
        private static string _startPrompt;
        private static float _nextPullKeyLabelAt;
        private static int _lastStartPulls = int.MinValue;
        private static int _lastPullsToStart = int.MinValue;

        internal static void TickLocalPlayer(PlayerControllerB player)
        {
            if (player == null
                || player != GameNetworkManager.Instance?.localPlayerController)
            {
                return;
            }

            AmmoCounterHud.Tick();
        }

        internal static void Tick()
        {
            // A change of the visor's ownership or of a theme's compact request runs this frame's 10 Hz
            // pass, so the rows hide, return or change layout at once; so does any change of the active
            // throwable kind, so the icon follows a swap in the same frame.
            if (Frame.Begin(
                    BetterArmory.HotbarAmmoHostBridge.OwnsAmmoReadout(),
                    AmmoReadoutBridge.IsCompactRequested(),
                    ThrowableSelector.LastChangedAt,
                    ThrowableSelector.LastManualSwapAt,
                    out bool swapped))
                _nextTickAt = 0f;

            // Every frame, not every tick: the fade and the flash are short ramps that 10 Hz would step.
            TickThrowableWidgetFrame(swapped);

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
            if (player != _readoutPlayer || player == null || player.isPlayerDead)
            {
                _readoutPlayer = player;
                _lastWeapon = null;
            }
            if (player == null || player.isPlayerDead)
            {
                Hide();
                return;
            }

            bool throwablesInInventory = AmmoStorage.ThrowablesInInventory;
            ThrowableKind heldKind = default;
            bool heldThrowable = !throwablesInInventory && GrenadeThrowPatches.TryGetLocalHeldThrowable(out heldKind);
            GrabbableObject held = player.currentlyHeldObjectServer;
            bool weapon = TryResolveWeaponAmmo(
                held != null && !held.isPocketed ? held : null,
                out int magazine, out int size, out int reserve, out int readout, out ChainsawHudReadout rev);
            if (weapon)
                _lastWeapon = held;
            if (!StillCarried(player, _lastWeapon))
                _lastWeapon = null;
            // Stow clears the held object synchronously. Resolve the selected inventory slot,
            // not only the previous 10 Hz HUD sample, so a switch immediately followed by a
            // throw remembers the new weapon (including the vanilla item-only slot).
            GrabbableObject stowed = heldThrowable ? WeaponHolderReconciliation.SelectedItem(player) : null;
            if (heldThrowable && WeaponHolderReconciliation.IsArmoryWeapon(stowed))
                _lastWeapon = stowed;
            bool remembered = heldThrowable && _lastWeapon != null && TryResolveWeaponAmmo(
                _lastWeapon, out magazine, out size, out reserve, out readout, out rev);
            // The weapon whose ammo the row shows: the remembered one while a throwable is in hand.
            GrabbableObject shownWeapon = remembered ? _lastWeapon : held;
            ThrowableKind kind = default;
            int throwables = 0;
            if (!throwablesInInventory)
            {
                kind = heldThrowable ? heldKind : ThrowableSelector.LastActive;
                // Read the post-consumption reserve while holding: the selector's pre-throw
                // snapshot can still include the unit now in hand.
                bool heldCounted = ThrowableSelector.TryGetAmmoType(kind, out WeaponAmmoType ammo) && heldThrowable;
                throwables = ThrowableSelectorModel.WidgetCount(
                    heldCounted, heldCounted ? AmmoStorage.Get(ammo) : 0, ThrowableSelector.LastActiveReserve);
            }
            ConfigEntry<bool> widgetConfig = ArmoryContentConfig.ThrowableWidget;
            bool widget = !throwablesInInventory && ThrowableSelectorModel.WidgetShouldRun(
                widgetConfig == null || widgetConfig.Value, throwables > 0, Frame.Fade.Visible);
            _layout = AmmoThrowableLayout.Resolve(
                weapon, widget, heldThrowable, remembered, Frame.VisorOwnsReadout, Frame.Compact);
            if (!_layout.AmmoVisible && !widget)
            {
                Hide();
                return;
            }

            EnsureCounter();
            if (_text == null || _swapBadge == null)
                return;

            KeepBeneathPauseMenu();
            ApplyHostScaleIfChanged();
            ApplyRootPosition();
            SetSize(_root, _layout.AmmoRowWidth, _layout.AmmoRowHeight);
            _ammoGroup.alpha = _layout.AmmoAlpha;
            if (_layout.AmmoVisible)
            {
                Show();
                if (readout != AmmoReadoutBridge.KindMagazine)
                {
                    ApplyRevReadout(rev, shownWeapon.GetInstanceID(), readout);
                }
                else
                {
                    SetRevHeader(false);
                    if (_lastMagazine != magazine || _lastReserve != reserve)
                    {
                        _lastMagazine = magazine;
                        _lastReserve = reserve;
                        _text.SetText("{0:0} / {1:0}", magazine, reserve);
                    }

                    AmmoReadoutBridge.PublishMagazine(shownWeapon.GetInstanceID(), magazine, size, reserve);
                }
            }
            else
            {
                HidePanel();
            }

            if (widget)
                UpdateThrowableWidget(player, kind, throwables, heldThrowable);
            else
                HideThrowableWidget();

            if (ResolveRowInk())
                ApplyTheme();
        }

        internal static void RefreshTheme()
        {
            ResolveRowInk();
            ApplyTheme();
        }

        /// <summary>
        /// Resolves the row ink (the palette accent), white and danger slots and the drawn HUD theme, and
        /// returns whether any changed. Runs on the 10 Hz tick and once before a row is built, never per
        /// frame; an ink change logs one line.
        /// </summary>
        private static bool ResolveRowInk()
        {
            bool vanillaTheme = ArmoryUiStyle.VanillaHudTheme;
            Color ink = ArmoryUiStyle.CurrentAccentColor;
            Color white = ArmoryUiStyle.WhiteColor;
            Color danger = ArmoryUiStyle.DangerColor;
            if (_rowInkResolved && ink == _rowInk && white == _rowWhite && danger == _rowDanger
                && vanillaTheme == _rowVanillaTheme)
                return false;

            bool inkChanged = !_rowInkResolved || ink != _rowInk;
            _rowInkResolved = true;
            _rowInk = ink;
            _rowWhite = white;
            _rowDanger = danger;
            _rowVanillaTheme = vanillaTheme;
            if (inkChanged)
                BetterArmory.Plugin.Log?.LogInfo("[AmmoCounterHud] Ammo row ink: " + DescribeInk(ink));
            return true;
        }

        /// <summary>"RGB(r, g, b) #RRGGBB", three decimals. Allocates: log paths only.</summary>
        private static string DescribeInk(Color color)
        {
            return string.Format(CultureInfo.InvariantCulture, "RGB({0:F3}, {1:F3}, {2:F3}) #{3}",
                color.r, color.g, color.b, ColorUtility.ToHtmlStringRGB(color));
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

        /// <summary>Both roots at the resolved layout's places plus the HUD motion offset, times the host
        /// scale, so the motion moves both rows in either mode.</summary>
        private static void ApplyRootPosition()
        {
            float scale = Mathf.Max(0.001f, _scaleRatio);
            if (_root != null)
            {
                _root.anchoredPosition = new Vector2(
                    -_layout.RowRight + _motionOffset.x,
                    _layout.AmmoBottom + _motionOffset.y) * scale;
            }

            if (_throwRoot != null)
            {
                _throwRoot.anchoredPosition = new Vector2(
                    -_layout.RowRight + _motionOffset.x,
                    _layout.ThrowableBottom + _motionOffset.y) * scale;
            }
        }

        private static void OnHudMotionSampled(Vector2 offset)
        {
            _motionOffset = offset;
            ApplyRootPosition();
        }

        /// <summary>What the row shows for <paramref name="held"/>: the loaded rounds, the magazine size
        /// (0 when unknown, as for the stock shotgun) and the family's spare rounds
        /// (<see cref="AmmoStorage.Get"/>), or a meter. <paramref name="readout"/>
        /// is the Core readout kind: magazine, REV or TANK.</summary>
        private static bool TryResolveWeaponAmmo(
            GrabbableObject held,
            out int magazine,
            out int size,
            out int reserve,
            out int readout,
            out ChainsawHudReadout rev)
        {
            magazine = 0;
            size = 0;
            reserve = 0;
            readout = AmmoReadoutBridge.KindMagazine;
            rev = default;

            switch (AmmoReadout.Read(held, out int loaded, out int capacity, out WeaponAmmoType ammoType))
            {
                case AmmoReadoutKind.RevMeter:
                    readout = AmmoReadoutBridge.KindRev;
                    _revHeaderText = RevHeader;
                    return AmmoReadout.TryReadMeter((Y4NGZWeaponBase)held, out rev);
                case AmmoReadoutKind.ChargeMeter:
                    readout = AmmoReadoutBridge.KindTank;
                    _revHeaderText = TankHeader;
                    return AmmoReadout.TryReadMeter((Y4NGZWeaponBase)held, out rev);
                case AmmoReadoutKind.StockShotgun:
                    if (!AmmoReadout.StockShotgunShown((ShotgunItem)held))
                        return false;

                    goto case AmmoReadoutKind.Magazine;
                case AmmoReadoutKind.Magazine:
                case AmmoReadoutKind.FuelTank:
                    magazine = loaded;
                    size = capacity;
                    reserve = AmmoStorage.Get(ammoType);
                    return true;
                default:
                    return false;
            }
        }

        private static bool StillCarried(PlayerControllerB player, GrabbableObject weapon)
        {
            if (weapon == null)
                return false;
            if (player.ItemOnlySlot == weapon)
                return true;
            if (player.ItemSlots == null)
                return false;
            for (int i = 0; i < player.ItemSlots.Length; i++)
            {
                if (player.ItemSlots[i] == weapon)
                    return true;
            }
            return false;
        }

        private static void Hide()
        {
            HidePanel();
            HideThrowableWidget();
            AmmoReadoutBridge.Clear();
        }

        private static void HidePanel()
        {
            _shown = false;
            _lastMagazine = int.MinValue;
            _lastReserve = int.MinValue;
            ResetRevReadout();
            if (_revBar != null && _revBar.activeSelf)
                _revBar.SetActive(false);
            if (_root != null && _root.gameObject.activeSelf)
                _root.gameObject.SetActive(false);
            AmmoReadoutBridge.ClearAmmo();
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

        /// <summary>
        /// The throwable row's 10 Hz pass (#543). The state the fade and the hotbar feed read is kept
        /// on every pass; while the row is not drawn (the visor owns the readout) nothing is written to
        /// it, and the next drawn pass redraws text and labels in full. The icon, count and key labels
        /// change only when their inputs do; the held-kind underline is independent of the manual-swap flash.
        /// </summary>
        private static void UpdateThrowableWidget(PlayerControllerB player, ThrowableKind kind, int count, bool held)
        {
            _throwRunning = true;
            _throwHasReserve = count > 0;
            _throwMenu = player.quickMenuManager;
            // Reaching here means the gameplay UI is up and the player alive (Tick hid everything
            // otherwise); the menu and hudHidden are re-read every frame by the fade.
            _throwGameplayVisible = true;
            _feedKind = kind;
            _feedCount = count;
            _feedHeld = held;
            UiClipLoader.EnsureSwapClipLoading();
            if (!_layout.ThrowableVisible)
            {
                _throwShown = false;
                return;
            }

            bool appeared = !_throwShown;
            _throwShown = true;
            _throwHighlight.gameObject.SetActive(_layout.HighlightThrowable);

            if (_lastThrowKind != (int)kind)
            {
                _lastThrowKind = (int)kind;
                ApplyThrowableKind(kind);
            }

            if (_lastThrowCount != count)
            {
                _lastThrowCount = count;
                _throwBadge.SetText("x{0:0}", count);
                InvalidateCompactLine();
            }

            if (appeared || Time.unscaledTime >= _nextThrowableKeyLabelAt)
            {
                _nextThrowableKeyLabelAt = Time.unscaledTime + ThrowableKeyLabelRefreshSeconds;
                string label = KeyLabels.Of(KeyAction.SwitchThrowable);
                if (appeared || !string.Equals(label, _swapKeyLabel, System.StringComparison.Ordinal))
                {
                    _swapKeyLabel = label;
                    SetSwapKeyBadge(label);
                }

                label = KeyLabels.Of(KeyAction.Throw);
                if (appeared || !string.Equals(label, _throwKeyLabel, System.StringComparison.Ordinal))
                {
                    _throwKeyLabel = label;
                    _throwKeyBadge.text = ThrowableSelectorModel.FormatKeyBadge(label);
                    InvalidateCompactLine();
                }
            }

            // The compact line shows the swap key only while the shown kind has another to switch to.
            bool swapShown = AmmoThrowableLayout.SwapShown(
                _layout.Compact, _layout.Compact && ThrowableSelectorModel.Next(kind, ReserveOfKind) != kind);
            UpdateThrowableLine(swapShown);
            SetSize(_throwRoot, _lineWidth, _layout.ThrowableRowHeight);
        }

        private static void SetSwapKeyBadge(string label)
        {
            _swapBadge.text = ThrowableSelectorModel.FormatKeyBadge(label);
            _lineValid = false;
        }

        // A text only the compact line measures changed content.
        private static void InvalidateCompactLine()
        {
            if (_layout.Compact)
                _lineValid = false;
        }

        /// <summary>Lays the throwable line out again when the mode, the swap or icon choice, or a measured
        /// text's content, font, font size, style or spacing changed since the last layout (theme attachments
        /// can change typography without hiding the widget or rebinding a key). Stock measures only the swap
        /// key; compact measures every text on the line.</summary>
        private static void UpdateThrowableLine(bool swapShown)
        {
            bool compact = _layout.Compact;
            bool iconShown = !_throwLabel.gameObject.activeSelf;
            if (_lineValid && compact == _lineCompact && swapShown == _lineSwapShown && iconShown == _lineIconShown
                && (!swapShown || _measuredSwap.Matches(_swapBadge))
                && (!compact || (_measuredKey.Matches(_throwKeyBadge) && _measuredCount.Matches(_throwBadge)
                    && (iconShown || _measuredLabel.Matches(_throwLabel)))))
                return;

            ReflowThrowableLine(compact, swapShown, iconShown);
        }

        /// <summary>
        /// Places every throwable child for the mode from <see cref="AmmoThrowableLayout.Line"/> and the TMP
        /// preferred widths, sets the texts' alignment and shows the swap key with the sprite or, without
        /// swap art, the <c>&lt;&gt;</c> glyph, or hides all three. A RectTransform, alignment or active state is
        /// written only where it changed. Stock restores every child as built; the fade, the held underline's
        /// visibility and the flash are not touched.
        /// </summary>
        private static void ReflowThrowableLine(bool compact, bool swapShown, bool iconShown)
        {
            _lineValid = true;
            _lineCompact = compact;
            _lineSwapShown = swapShown;
            _lineIconShown = iconShown;

            // GetPreferredValues() measures the text as it is drawn. Reading .text after a numeric SetText
            // allocates and can return a stale string, and the string overload writes what it measures back
            // into the text.
            float swap = 0f, key = 0f, count = 0f, label = 0f;
            if (swapShown)
            {
                swap = _swapBadge.GetPreferredValues().x;
                _measuredSwap.Capture(_swapBadge);
            }

            if (compact)
            {
                key = _throwKeyBadge.GetPreferredValues().x;
                _measuredKey.Capture(_throwKeyBadge);
                count = _throwBadge.GetPreferredValues().x;
                _measuredCount.Capture(_throwBadge);
                if (!iconShown)
                {
                    label = _throwLabel.GetPreferredValues().x;
                    _measuredLabel.Capture(_throwLabel);
                }
            }

            ThrowableLine line = AmmoThrowableLayout.Line(compact, key, count, swap, label, swapShown, iconShown);
            Place(_throwIcon.rectTransform, line.Icon);
            Place(_throwLabel.rectTransform, line.Label);
            Place(_throwKeyBadge.rectTransform, line.ThrowKey);
            Place(_throwBadge.rectTransform, line.Count);
            Place(_swapBadge.rectTransform, line.SwapHint);
            Place(_swapIcon.rectTransform, line.SwapIcon);
            Place(_swapGlyph.rectTransform, line.SwapIcon);
            Place(_throwHighlight.rectTransform, line.Rule);
            _lineWidth = line.Width;

            SetAlignment(_throwLabel, compact ? TextAlignmentOptions.Right : LabelStockAlignment);
            SetAlignment(_throwKeyBadge, compact ? TextAlignmentOptions.Right : ThrowKeyStockAlignment);
            SetAlignment(_throwBadge, compact ? TextAlignmentOptions.Right : CountStockAlignment);
            SetActive(_swapBadge.gameObject, swapShown);
            SetActive(_swapIcon.gameObject, swapShown && _hasSwapArt);
            SetActive(_swapGlyph.gameObject, swapShown && !_hasSwapArt);
        }

        /// <summary>The icon for <paramref name="kind"/>, or its HUD name in the icon's place when
        /// no icon art ships for it.</summary>
        private static void ApplyThrowableKind(ThrowableKind kind)
        {
            Sprite icon = ThrowableIcon(kind);
            bool hasIcon = icon != null;
            _throwIcon.sprite = icon;
            if (_throwIcon.gameObject.activeSelf != hasIcon)
                _throwIcon.gameObject.SetActive(hasIcon);
            if (_throwLabel.gameObject.activeSelf == hasIcon)
                _throwLabel.gameObject.SetActive(!hasIcon);
            if (!hasIcon)
            {
                _throwLabel.text = ThrowableSelectorModel.HudLabel(kind);
                InvalidateCompactLine();
            }
        }

        /// <summary>The kind's inventory icon (<c>WeaponAssets/Icons/&lt;pickup id&gt;.png</c>),
        /// looked up once per kind; null when none ships.</summary>
        private static Sprite ThrowableIcon(ThrowableKind kind)
        {
            int index = (int)kind;
            if (index < 0 || index >= ThrowIcons.Length)
                return null;

            if (!ThrowIconResolved[index])
            {
                ThrowIconResolved[index] = true;
                string iconId = AmmoPickupCatalog.GrenadeId;
                if (kind == ThrowableKind.Molotov) iconId = AmmoPickupCatalog.MolotovId;
                else if (kind == ThrowableKind.Flare) iconId = AmmoPickupCatalog.FlareId;
                else if (kind == ThrowableKind.CryoGrenade) iconId = AmmoPickupCatalog.CryoGrenadeId;
                ThrowIcons[index] = WeaponAssetLoader.LoadIconSprite(iconId);
            }

            return ThrowIcons[index];
        }

        /// <summary>
        /// The throwable widget for the hotbar feed: true while it runs (its fade-out after the last
        /// one included, false from the frame that fade ends), with the kind's icon (null when none
        /// ships), the count the row shows and whether a throwable is in hand. False while the widget
        /// root is missing or destroyed: it lives under vanilla's HUD canvas, which a disconnect
        /// unloads with the scene, so no answer outlives the session (the fade stops with it too).
        /// False while throwables are inventory items, which have no widget.
        /// </summary>
        internal static bool TryGetThrowable(out Sprite icon, out int count, out bool held)
        {
            bool running = _throwRunning && _throwRoot != null && !AmmoStorage.ThrowablesInInventory
                && ThrowableSelectorModel.WidgetShouldRun(true, _throwHasReserve, Frame.Fade.Visible);
            icon = running ? ThrowableIcon(_feedKind) : null;
            count = running ? _feedCount : 0;
            held = running && _feedHeld;
            return running;
        }

        /// <summary>Hide the widget outright: alpha 0, root inactive, fade and caches reset, so the
        /// next appearance fades in and redraws in full.</summary>
        private static void HideThrowableWidget()
        {
            _throwRunning = false;
            _throwShown = false;
            _throwHasReserve = false;
            _throwGameplayVisible = false;
            _throwMenu = null;
            _lastThrowKind = int.MinValue;
            _lastThrowCount = int.MinValue;
            _swapKeyLabel = null;
            _throwKeyLabel = null;
            _nextThrowableKeyLabelAt = 0f;
            Frame.Fade.Reset();
            _lastThrowAlpha = -1f;
            if (_throwFlashing)
                EndThrowableFlash();
            if (_throwRoot != null && _throwRoot.gameObject.activeSelf)
            {
                _throwRoot.gameObject.SetActive(false);
                AmmoReadoutBridge.PublishThrowable(false);
            }
        }

        /// <summary>
        /// The widget's per-frame part, after the frame-start read (<see cref="AmmoHudFrame.Begin"/>), which
        /// pulls the next 10 Hz pass forward on any change of the active kind. While the widget runs, the fade
        /// steps on unscaled time and drives the CanvasGroup (the root goes inactive at alpha 0, and each
        /// change of its active state is published), and a manual swap plays the UI click once and starts the
        /// flash. While the visor owns the readout the fade and the click go on with the root inactive and no flash.
        /// </summary>
        private static void TickThrowableWidgetFrame(bool swapped)
        {
            if (!_throwRunning || _throwRoot == null)
                return;

            bool visorOwns = Frame.VisorOwnsReadout;
            ThrowableWidgetFade fade = Frame.Fade;
            fade.Step(_throwHasReserve, ThrowableGameplayVisibleNow(), Time.unscaledDeltaTime);
            // -1 while the visor owns the readout, so the first frame drawn again re-applies the alpha.
            float alpha = visorOwns ? -1f : fade.Alpha;
            if (alpha != _lastThrowAlpha)
            {
                _lastThrowAlpha = alpha;
                if (_throwGroup != null && !visorOwns)
                    _throwGroup.alpha = alpha;
            }

            bool visible = !visorOwns && fade.Visible;
            if (_throwRoot.gameObject.activeSelf != visible)
            {
                _throwRoot.gameObject.SetActive(visible);
                AmmoReadoutBridge.PublishThrowable(visible);
            }

            if (swapped)
                PlaySwapClip();
            if (!visorOwns)
                TickThrowableFlash(Frame.SwapSeen);
            else if (_throwFlashing)
                EndThrowableFlash();
        }

        /// <summary>The fade's "gameplay visible" input: the 10 Hz pass's verdict (gameplay UI up,
        /// player alive) and, read every frame, no quick menu open and the HUD not hidden.</summary>
        private static bool ThrowableGameplayVisibleNow()
        {
            if (!_throwGameplayVisible)
                return false;
            HUDManager hud = HUDManager.Instance;
            if (hud != null && hud.hudHidden)
                return false;
            return _throwMenu == null || !_throwMenu.isMenuOpen;
        }

        private static void PlaySwapClip()
        {
            AudioClip clip = UiClipLoader.SwapClip;
            HUDManager hud = HUDManager.Instance;
            if (clip != null && hud != null && hud.UIAudio != null)
                hud.UIAudio.PlayOneShot(clip);
        }

        /// <summary>The swap badge flashes the palette white on a manual swap, then returns to the row ink.
        /// An auto-advance off an empty kind never flashes.</summary>
        private static void TickThrowableFlash(float swapAt)
        {
            if (_swapBadge == null)
                return;

            float elapsed = Time.unscaledTime - swapAt;
            if (elapsed >= 0f && elapsed < ThrowFlashSeconds)
            {
                float strength = 1f - elapsed / ThrowFlashSeconds;
                _throwFlashing = true;
                _swapBadge.color = Color.Lerp(_rowInk, _rowWhite, strength);
            }
            else if (_throwFlashing)
            {
                EndThrowableFlash();
            }
        }

        private static void EndThrowableFlash()
        {
            _throwFlashing = false;
            if (_swapBadge != null)
                _swapBadge.color = _rowInk;
        }

        /// <summary>The throwable root (#543): the sprite or its fallback name, the throw key, the count
        /// (created after the sprite, so it draws on top), the swap sprite or its <c>&lt;&gt;</c>, the swap key
        /// and the held underline, each placed for the resolved mode by <see cref="ReflowThrowableLine"/>.
        /// The CanvasGroup carries only the fade.</summary>
        private static void CreateThrowableWidget()
        {
            var rootObject = new GameObject("ThrowableWidget", typeof(RectTransform), typeof(CanvasGroup));
            rootObject.transform.SetParent(_canvasObject.transform, false);
            _throwRoot = rootObject.GetComponent<RectTransform>();
            _throwRoot.anchorMin = Anchor;
            _throwRoot.anchorMax = Anchor;
            _throwRoot.pivot = Anchor;
            _throwGroup = rootObject.GetComponent<CanvasGroup>();
            _throwGroup.alpha = 0f;
            _throwGroup.interactable = false;
            _throwGroup.blocksRaycasts = false;
            CreatePlate(_throwRoot, "Plate");

            _throwIcon = CreateThrowableImage("Icon");
            _throwIcon.color = _rowInk;

            _throwLabel = CreateThrowableText("Label", ThrowLabelFontSize, LabelStockAlignment);
            _throwLabel.gameObject.SetActive(false);

            _throwKeyBadge = CreateThrowableText("ThrowKey", ThrowBadgeFontSize, ThrowKeyStockAlignment);
            _throwKeyBadge.text = ThrowableSelectorModel.FormatKeyBadge(null);

            // Created after the sprite so the count is drawn on top of it.
            _throwBadge = CreateThrowableText("Count", ThrowCountFontSize, CountStockAlignment);

            _swapIcon = CreateThrowableImage("SwapIcon");
            Sprite swapSprite = WeaponAssetLoader.LoadIconSprite("swap");
            _swapIcon.sprite = swapSprite;
            _hasSwapArt = swapSprite != null;

            _swapGlyph = CreateThrowableText("SwapGlyph", SwapBadgeFontSize, TextAlignmentOptions.Center);
            _swapGlyph.richText = false;
            _swapGlyph.text = "<>";

            // Y4NGZUI theme attachments classify this child by its established name.
            _swapBadge = CreateThrowableText("SwapHint", SwapBadgeFontSize, TextAlignmentOptions.Right);
            SetSwapKeyBadge(null);

            _throwHighlight = CreateRule(_throwRoot);
            _throwHighlight.gameObject.SetActive(false);

            foreach (Transform child in _throwRoot.GetComponentsInChildren<Transform>(true))
                child.gameObject.layer = _canvasObject.layer;

            _throwRunning = false;
            _throwShown = false;
            _throwFlashing = false;
            _throwHasReserve = false;
            _throwGameplayVisible = false;
            _throwMenu = null;
            _lastThrowKind = int.MinValue;
            _lastThrowCount = int.MinValue;
            _lastThrowAlpha = -1f;
            _swapKeyLabel = null;
            _throwKeyLabel = null;
            _nextThrowableKeyLabelAt = 0f;
            Frame.Fade.Reset();
            _faceState = -1;
            ApplyTheme();
            // Every child at its place for the resolved mode, measured in the face ApplyTheme just set; the
            // first drawn pass settles the compact swap visibility before the root ever shows.
            ReflowThrowableLine(_layout.Compact, AmmoThrowableLayout.SwapShown(_layout.Compact, false), true);
            SetSize(_throwRoot, _lineWidth, _layout.ThrowableRowHeight);
            // The next host-scale check rescales and places every root, this one included.
            _scaleRatio = -1f;
            rootObject.SetActive(false);
        }

        private static Image CreateThrowableImage(string name)
        {
            var imageObject = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            imageObject.transform.SetParent(_throwRoot, false);
            Image image = imageObject.GetComponent<Image>();
            image.preserveAspect = true;
            image.raycastTarget = false;
            return image;
        }

        private static TextMeshProUGUI CreateThrowableText(
            string name,
            float fontSize,
            TextAlignmentOptions alignment)
        {
            var textObject = new GameObject(name, typeof(RectTransform));
            textObject.transform.SetParent(_throwRoot, false);
            TextMeshProUGUI text = textObject.AddComponent<TextMeshProUGUI>();
            text.fontSize = fontSize;
            text.fontStyle = FontStyles.Normal;
            text.alignment = alignment;
            text.characterSpacing = 0f;
            // Keep fallback names and multi-character bindings inside their own row slots.
            text.enableAutoSizing = true;
            text.fontSizeMin = ThrowMinFontSize;
            text.fontSizeMax = fontSize;
            text.enableWordWrapping = false;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.raycastTarget = false;
            return text;
        }

        /// <summary>The vanilla clock font, whose material carries the HUD's underlay drop shadow; null when absent.</summary>
        private static TMP_FontAsset ResolveClockFont()
        {
            HUDManager hud = HUDManager.Instance;
            if (hud == null || hud.clockNumber == null)
                return null;

            return hud.clockNumber.font;
        }

        private static void EnsureCounter()
        {
            // Unity's overloaded null: a scene teardown that took the vanilla canvas with it
            // leaves every reference destroyed, and the panel and widget rebuild on the next canvas.
            if (_text != null && _root != null && _swapBadge != null && _throwRoot != null)
                return;

            // A destroyed or missing row shows nothing any more: empty the published readout before
            // anything is rebuilt or bound, so a theme never reads the previous scene's values.
            AmmoReadoutBridge.Clear();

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
                // The old host went with its canvas (a scene change): release the theme's hold on it
                // before the replacement is built.
                AmmoRowSlot.Unbind();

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

            // The ink both rows are painted with, resolved before either row's first ApplyTheme.
            ResolveRowInk();
            if (_swapBadge == null || _throwRoot == null)
                CreateThrowableWidget();
            if (_text == null || _root == null)
                CreateAmmoCounter();
            // Clear above hid the throwable from the theme; a row that survived the rebuild may still show.
            AmmoReadoutBridge.PublishThrowable(_throwRoot.gameObject.activeSelf);

            // After both rows exist, so the theme finds every part on attach; the same host is a no-op.
            AmmoRowSlot.Bind(_canvasObject.transform);
        }

        private static void CreateAmmoCounter()
        {
            var rootObject = new GameObject(
                "AmmoCounter",
                typeof(RectTransform), typeof(CanvasGroup));
            rootObject.layer = _canvasObject.layer;
            rootObject.transform.SetParent(_canvasObject.transform, false);
            _root = rootObject.GetComponent<RectTransform>();
            _ammoGroup = rootObject.GetComponent<CanvasGroup>();
            _ammoGroup.interactable = false;
            _ammoGroup.blocksRaycasts = false;
            _root.anchorMin = Anchor;
            _root.anchorMax = Anchor;
            _root.pivot = Anchor;
            _root.sizeDelta = new Vector2(_layout.AmmoRowWidth, _layout.AmmoRowHeight);
            _root.anchoredPosition = new Vector2(-_layout.RowRight, _layout.RowBottom);

            CreatePlate(_root, "Plate");
            RectTransform stripRect = CreatePlate(_root, "TitleStrip").rectTransform;
            stripRect.anchorMin = new Vector2(0f, 1f);
            stripRect.anchorMax = new Vector2(1f, 1f);
            stripRect.pivot = new Vector2(0.5f, 1f);
            stripRect.offsetMin = new Vector2(0f, -TitleStripHeight);
            stripRect.offsetMax = Vector2.zero;
            _rule = CreateRule(_root);

            var headerObject = new GameObject("Header", typeof(RectTransform));
            headerObject.transform.SetParent(_root, false);
            _header = headerObject.AddComponent<TextMeshProUGUI>();

            var roundsObject = new GameObject("Rounds", typeof(RectTransform));
            roundsObject.transform.SetParent(_root, false);
            _text = roundsObject.AddComponent<TextMeshProUGUI>();

            _faceState = -1;

            _header.text = AmmoHeader;
            _revHeader = false;
            ResetRevReadout();
            _header.fontSize = AmmoHudLook.HeadingFontSize;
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

            _text.fontSize = AmmoHudLook.NumbersFontSize;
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

            CreateRevBar(_root);

            foreach (Transform child in _root.GetComponentsInChildren<Transform>(true))
                child.gameObject.layer = _canvasObject.layer;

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

            GameplayHudBounds.Sync((RectTransform)_canvasObject.transform);
            float ratio = AmmoThrowableLayout.HostScale(Screen.height, _hostCanvas.scaleFactor);
            if (Mathf.Abs(ratio - _scaleRatio) <= 0.0005f)
                return;

            _scaleRatio = ratio;
            _root.localScale = Vector3.one * ratio;
            if (_throwRoot != null)
                _throwRoot.localScale = Vector3.one * ratio;
            ApplyRootPosition();

            if (!_hostLayoutLogged)
            {
                _hostLayoutLogged = true;
                BetterArmory.Plugin.Log?.LogInfo(
                    $"[AmmoCounterHud] hosted under vanilla canvas '{_hostCanvas.name}' " +
                    $"({_hostCanvas.renderMode}, scaleFactor {_hostCanvas.scaleFactor:F3}); panel scale ratio " +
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
            rect.anchorMin = new Vector2(AmmoThrowableLayout.DividerAnchorX, 0f);
            rect.anchorMax = new Vector2(AmmoThrowableLayout.DividerAnchorX, 0f);
            rect.pivot = new Vector2(AmmoThrowableLayout.DividerAnchorX, 0.5f);
            rect.anchoredPosition = new Vector2(
                AmmoThrowableLayout.DividerOffsetX, AmmoThrowableLayout.DividerOffsetY);
            rect.sizeDelta = new Vector2(AmmoThrowableLayout.DividerWidth, AmmoThrowableLayout.DividerHeight);

            Image image = ruleObject.GetComponent<Image>();
            image.raycastTarget = false;
            return image;
        }

        /// <summary>
        /// The rev meter's bar (#531): a dim back and an accent fill, flat colour like the rule
        /// beneath them, sitting just above the rule under the readout. The fill is a child
        /// stretched from the back's left edge, so its width is one anchor write. Hidden until the
        /// panel draws a rev readout.
        /// </summary>
        private static void CreateRevBar(RectTransform parent)
        {
            var backObject = new GameObject(
                "RevBar",
                typeof(RectTransform),
                typeof(CanvasRenderer),
                typeof(Image));
            RectTransform backRect = backObject.GetComponent<RectTransform>();
            backRect.SetParent(parent, false);
            backRect.anchorMin = new Vector2(1f, 0f);
            backRect.anchorMax = new Vector2(1f, 0f);
            backRect.pivot = new Vector2(1f, 0.5f);
            backRect.anchoredPosition = new Vector2(-4f, 10f);
            backRect.sizeDelta = new Vector2(132f, 4f);
            _revBack = backObject.GetComponent<Image>();
            _revBack.raycastTarget = false;

            var fillObject = new GameObject(
                "Fill",
                typeof(RectTransform),
                typeof(CanvasRenderer),
                typeof(Image));
            _revFillRect = fillObject.GetComponent<RectTransform>();
            _revFillRect.SetParent(backRect, false);
            _revFillRect.anchorMin = Vector2.zero;
            _revFillRect.anchorMax = new Vector2(0f, 1f);
            _revFillRect.pivot = new Vector2(0f, 0.5f);
            _revFillRect.offsetMin = Vector2.zero;
            _revFillRect.offsetMax = Vector2.zero;
            _revFill = fillObject.GetComponent<Image>();
            _revFill.raycastTarget = false;

            _revBar = backObject;
            _revBar.SetActive(false);
        }

        /// <summary>Header and bar for the mode the panel is in. Only a change writes anything, so
        /// an ordinary weapon's tick costs one bool compare here. Leaving rev mode drops the ammo
        /// cache (the text still shows the rev readout) and re-themes (the text may still be in the
        /// warning colour).</summary>
        private static void SetRevHeader(bool rev)
        {
            if (_revHeader == rev && (!rev || ReferenceEquals(_shownRevHeaderText, _revHeaderText)))
                return;

            _revHeader = rev;
            _shownRevHeaderText = rev ? _revHeaderText : null;
            _header.text = rev ? _revHeaderText : AmmoHeader;
            _lastMagazine = int.MinValue;
            _lastReserve = int.MinValue;
            ResetRevReadout();
            if (_revBar != null && _revBar.activeSelf != rev)
                _revBar.SetActive(rev);
            ApplyTheme();
        }

        /// <summary>
        /// Draw one rev readout (#531). Running: <c>N%</c> in the accent, the bar filled to the
        /// meter. Empty: <c>PULL [key]</c> in the warning colour over an empty bar. Starting:
        /// <c>PULL [key]  n/N</c> in the warning colour, the bar filled to n/N. Pulling:
        /// <c>PULLING</c> in the accent, the bar filling with the pull's progress. The key is the
        /// live reload binding the pull rides. Text, colour and bar are each written only when
        /// they change. The same readout is published for <paramref name="weapon"/> as the meter
        /// <paramref name="kind"/>: the percent, the drawn fill and the drawn prompt (null while the
        /// number shows), a danger prompt in Empty and Starting.
        /// </summary>
        private static void ApplyRevReadout(ChainsawHudReadout rev, int weapon, int kind)
        {
            SetRevHeader(true);
            if (_revBar != null && !_revBar.activeSelf)
                _revBar.SetActive(true);

            int state = (int)rev.State;
            bool entered = state != _lastRevState;
            if (entered)
            {
                _lastRevState = state;
                // Colour follows the state: warning for Empty and Starting, accent otherwise.
                ApplyTheme();
            }

            string prompt = null;
            switch (rev.State)
            {
                case ChainsawHudState.Running:
                    if (entered || rev.Percent != _lastRevPercent)
                    {
                        _lastRevPercent = rev.Percent;
                        _text.SetText("{0:0}%", rev.Percent);
                    }
                    break;

                case ChainsawHudState.Empty:
                case ChainsawHudState.Starting:
                    bool labelChanged = false;
                    if (entered || Time.unscaledTime >= _nextPullKeyLabelAt)
                    {
                        _nextPullKeyLabelAt = Time.unscaledTime + PullKeyLabelRefreshSeconds;
                        string label = KeyLabels.Of(KeyAction.ReloadWeapon);
                        labelChanged = !string.Equals(label, _pullKeyLabel, System.StringComparison.Ordinal);
                        if (labelChanged)
                        {
                            _pullKeyLabel = label;
                            _pullText = KeyLabels.Resolve("PULL [{ReloadWeapon}]");
                        }
                    }

                    if (rev.State == ChainsawHudState.Empty)
                    {
                        if (entered || labelChanged)
                            _text.text = _pullText;
                        prompt = _pullText;
                    }
                    else
                    {
                        if (entered || labelChanged
                            || rev.StartPulls != _lastStartPulls || rev.PullsToStart != _lastPullsToStart)
                        {
                            _lastStartPulls = rev.StartPulls;
                            _lastPullsToStart = rev.PullsToStart;
                            _startPrompt = _pullText + "  " + rev.StartPulls + "/" + rev.PullsToStart;
                            _text.text = _startPrompt;
                        }

                        prompt = _startPrompt;
                    }
                    break;

                default:
                    if (entered)
                        _text.text = PullingText;
                    prompt = PullingText;
                    break;
            }

            float fill = rev.State == ChainsawHudState.Empty ? 0f : Mathf.Clamp01(rev.Fill01);
            if (_revFillRect != null && Mathf.Abs(fill - _lastRevFill) > 0.0005f)
            {
                _lastRevFill = fill;
                _revFillRect.anchorMax = new Vector2(fill, 1f);
            }

            AmmoReadoutBridge.PublishMeter(weapon, kind, rev.Percent, fill, prompt,
                rev.State == ChainsawHudState.Empty || rev.State == ChainsawHudState.Starting);
        }

        /// <summary>Forget what the rev readout last drew, so the next one redraws in full.</summary>
        private static void ResetRevReadout()
        {
            _lastRevState = NoRevState;
            _lastRevPercent = int.MinValue;
            _lastRevFill = -1f;
            _lastStartPulls = int.MinValue;
            _lastPullsToStart = int.MinValue;
        }

        // Which face the texts last got: -1 none yet (reset when a row is built), 0 own face, 1 the stock face.
        private static int _faceState = -1;
        private static bool _loggedCounterFace;

        /// <summary>
        /// Draws every row text with one face (#1523 W8-A). Under the Vanilla HUD theme it is the true SDF 3270 with
        /// its own plain material, shared (the weight counter's font and material when the SDF lookup fails, logged
        /// once); otherwise it is the SDF 3270 with the clock's underlay clone, so Hairline, which
        /// restyles font and material through the AmmoRow slot, keeps its look. Runs when the theme flag changes or a
        /// row is built, never per frame.
        /// </summary>
        private static void ApplyTextFace()
        {
            int wanted = _rowVanillaTheme ? 1 : 0;
            if (_faceState == wanted)
                return;

            HUDManager hud = HUDManager.Instance;
            TMP_Text counter = hud != null ? hud.weightCounter : null;
            TMP_FontAsset sdf = _rowVanillaTheme ? TerminalFontLookup.ResolveDistanceField() : null;
            AmmoTextFaceSource source = AmmoTextFace.TryResolveStock(
                _rowVanillaTheme, sdf, counter, out TMP_FontAsset font, out Material material);
            if (source != AmmoTextFaceSource.None)
            {
                _faceState = 1;
                if (source == AmmoTextFaceSource.WeightCounter && !_loggedCounterFace)
                {
                    _loggedCounterFace = true;
                    BetterArmory.Plugin.Log?.LogInfo(
                        "[AmmoCounterHud] No distance-field 3270 found; the ammo row uses the vanilla weight counter's font and material.");
                }
            }
            else
            {
                font = ResolveVanillaFont();
                material = font != null ? TerminalFontLookup.HudMaterial(font, ResolveClockFont()) : null;
                // Vanilla with no source yet: try again on the next apply.
                _faceState = _rowVanillaTheme ? -1 : 0;
            }

            AmmoTextFace.Apply(_header, font, material);
            AmmoTextFace.Apply(_text, font, material);
            AmmoTextFace.Apply(_throwLabel, font, material);
            AmmoTextFace.Apply(_throwKeyBadge, font, material);
            AmmoTextFace.Apply(_throwBadge, font, material);
            AmmoTextFace.Apply(_swapGlyph, font, material);
            AmmoTextFace.Apply(_swapBadge, font, material);
        }

        /// <summary>Writes the stock look absolutely, so applying twice is a no-op, then refreshes the
        /// AmmoRow slot so a HUD theme reads these writes as the new stock values.</summary>
        private static void ApplyTheme()
        {
            AmmoHudLook look = AmmoHudLook.Stock(_rowInk.ToRgba(), _rowWhite.ToRgba(), _rowVanillaTheme);
            ApplyTextFace();
            if (_header != null)
                _header.color = look.Heading.ToColor();
            if (_text != null)
            {
                // Only the rev readout's Empty and Starting states (the saw cannot rev until it is
                // pulled back) are ever drawn in the warning colour; for every other weapon
                // _revHeader is false and the text takes the numbers colour as it always has.
                bool warning = _revHeader && (_lastRevState == (int)ChainsawHudState.Empty
                    || _lastRevState == (int)ChainsawHudState.Starting);
                _text.color = warning ? _rowDanger : look.Numbers.ToColor();
            }
            if (_rule != null)
                _rule.color = look.Rule.ToColor();
            if (_revBack != null)
                _revBack.color = look.RevBack.ToColor();
            if (_revFill != null)
                _revFill.color = look.RevFill.ToColor();

            Color badge = look.Badge.ToColor();
            // A flash in progress repaints this on its next frame and ends on the row ink.
            if (_swapBadge != null)
                _swapBadge.color = badge;
            if (_throwKeyBadge != null)
                _throwKeyBadge.color = badge;
            if (_throwBadge != null)
                _throwBadge.color = badge;
            if (_throwLabel != null)
                _throwLabel.color = badge;
            Color glyph = look.Glyph.ToColor();
            if (_swapGlyph != null)
                _swapGlyph.color = glyph;
            if (_throwIcon != null)
                _throwIcon.color = glyph;
            if (_swapIcon != null)
                _swapIcon.color = glyph;
            if (_throwHighlight != null)
                _throwHighlight.color = glyph;

            AmmoRowSlot.Refresh();
        }

        /// <summary>A full-size flat Image behind a row's content, built once and disabled: the stock look
        /// never draws it. It is created before the row's other children, so it draws beneath them.</summary>
        private static Image CreatePlate(RectTransform parent, string name)
        {
            var plateObject = new GameObject(
                name,
                typeof(RectTransform),
                typeof(CanvasRenderer),
                typeof(Image));
            RectTransform rect = plateObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            Image image = plateObject.GetComponent<Image>();
            image.raycastTarget = false;
            image.enabled = false;
            return image;
        }

        private static TMP_FontAsset ResolveVanillaFont()
        {
            TMP_FontAsset font = TerminalFontLookup.ResolveDistanceField();
            if (font != null)
                return font;

            HUDManager hud = HUDManager.Instance;
            if (hud != null && hud.clockNumber != null && hud.clockNumber.font != null)
                return hud.clockNumber.font;

            return null;
        }

        private static void SetSize(RectTransform rect, float width, float height)
        {
            var size = new Vector2(width, height);
            if (rect.sizeDelta != size)
                rect.sizeDelta = size;
        }

        /// <summary>Writes <paramref name="value"/> to <paramref name="rect"/>, each property only where it differs.</summary>
        private static void Place(RectTransform rect, in RowChildRect value)
        {
            var anchor = new Vector2(value.AnchorX, value.AnchorY);
            if (rect.anchorMin != anchor)
                rect.anchorMin = anchor;
            if (rect.anchorMax != anchor)
                rect.anchorMax = anchor;
            var pivot = new Vector2(value.PivotX, value.PivotY);
            if (rect.pivot != pivot)
                rect.pivot = pivot;
            var position = new Vector2(value.X, value.Y);
            if (rect.anchoredPosition != position)
                rect.anchoredPosition = position;
            SetSize(rect, value.Width, value.Height);
        }

        private static void SetAlignment(TMP_Text text, TextAlignmentOptions alignment)
        {
            if (text.alignment != alignment)
                text.alignment = alignment;
        }

        private static void SetActive(GameObject target, bool active)
        {
            if (target.activeSelf != active)
                target.SetActive(active);
        }

        /// <summary>The typography a text was last measured in. The size is the one TMP measures at: the
        /// auto-size maximum while auto-sizing is on.</summary>
        private struct MeasuredText
        {
            private TMP_FontAsset _font;
            private float _size;
            private FontStyles _style;
            private float _spacing;

            internal bool Matches(TMP_Text text) =>
                _font == text.font && _size == MeasuredSize(text)
                && _style == text.fontStyle && _spacing == text.characterSpacing;

            internal void Capture(TMP_Text text)
            {
                _font = text.font;
                _size = MeasuredSize(text);
                _style = text.fontStyle;
                _spacing = text.characterSpacing;
            }

            private static float MeasuredSize(TMP_Text text) => text.enableAutoSizing ? text.fontSizeMax : text.fontSize;
        }
    }
}
