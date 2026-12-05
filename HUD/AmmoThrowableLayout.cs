namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// Bottom-right HUD geometry in 1080p reference units; no Unity dependencies. The stock rows, or,
    /// while a HUD theme requests the compact layout, the two slices of one 174 px wide envelope.
    /// </summary>
    internal readonly struct AmmoThrowableLayout
    {
        internal const float Right = 28f;
        internal const float Bottom = 28f;
        internal const float Width = 250f;
        internal const float AmmoHeight = 72f;
        internal const float ThrowableHeight = 66f;
        internal const float ThrowBandHeight = 48f;
        internal const float SwapBandHeight = 18f;
        internal const float Gap = 0f;
        internal const float DimmedAlpha = 0.4f;

        // Two stacked bands share the same right edge, 4 px inside the 250 px root.
        internal const float ContentRight = 246f;
        internal const float SwapBandCenterY = 57f;
        internal const float SwapIconSize = 16f;
        internal const float SwapIconGap = 4f;
        internal const float SwapBadgeMaxWidth = 96f;
        internal const float IconLeft = 132f;
        internal const float IconSize = 44f;
        internal const float ThrowableBandCenterY = 24f;
        internal const float BadgeLeft = 182f;
        internal const float BadgeWidth = ContentRight - BadgeLeft;
        internal const float CountLeft = IconLeft;
        internal const float CountTop = 46f;
        internal const float CountWidth = 40f;
        internal const float CountHeight = 14f;
        internal const float HeldUnderlineWidth = ContentRight - IconLeft;

        // TMP's measured width is rounded to a pixel; a longer key stays in its slot.
        internal static float SwapBadgeWidthFor(float preferredWidth) =>
            MeasuredWidth(preferredWidth, SwapBadgeMaxWidth);

        internal static float SwapIconLeftFor(float badgeWidth) =>
            ContentRight - badgeWidth - SwapIconGap - SwapIconSize;

        internal const float DividerAnchorX = 1f;
        internal const float DividerOffsetX = -4f;
        internal const float DividerOffsetY = 4f;
        internal const float DividerWidth = 132f;
        internal const float DividerHeight = 2f;

        // The compact envelope: one 174 px wide box whose bottom-right corner sits 2 px outside the stock
        // inset. The ammo slice is 42 tall and never moves; the throwable slice is 26 tall above it, or
        // 31 tall in its place while no ammo row shows.
        internal const float CompactRight = Right - 2f;
        internal const float CompactBottom = Bottom - 2f;
        internal const float CompactWidth = 174f;
        internal const float CompactAmmoHeight = 42f;
        internal const float CompactStackedThrowableHeight = 26f;
        internal const float CompactLoneThrowableHeight = 31f;

        // The compact throwable line, anchored to its slice's top-right: 20 px tall, centred 15 px under the
        // top. Right to left from 8 px in: throw key, 8, count, 4, icon or fallback name, 12, swap key, 3,
        // swap icon. The held underline lies under the line, 25 to 27 px below the top, from the icon's left
        // edge to 8 px in; the slice keeps 6 px beyond the leftmost shown child.
        internal const float LineCenterY = -15f;
        internal const float LineHeight = 20f;
        internal const float LineInset = 8f;
        internal const float LineKeyGap = 8f;
        internal const float LineCountGap = 4f;
        internal const float LineIconSize = 20f;
        internal const float LineSwapGap = 12f;
        internal const float LineSwapIconGap = 3f;
        internal const float LineSwapIconSize = 12f;
        internal const float LineRuleTop = -25f;
        internal const float LineEdgeGap = 6f;

        internal bool AmmoVisible { get; }
        internal bool ThrowableVisible { get; }
        internal bool HighlightThrowable { get; }
        internal float AmmoAlpha { get; }

        /// <summary>The mode every row and child position follows: a HUD theme's compact request.</summary>
        internal bool Compact { get; }

        internal float RowRight => Compact ? CompactRight : Right;
        internal float RowBottom => Compact ? CompactBottom : Bottom;
        internal float AmmoBottom => Compact ? CompactBottom : ThrowableVisible ? Bottom + ThrowableHeight + Gap : Bottom;
        internal float ThrowableBottom => Compact && AmmoVisible ? CompactBottom + CompactAmmoHeight : RowBottom;
        internal float AmmoRowWidth => Compact ? CompactWidth : Width;
        internal float AmmoRowHeight => Compact ? CompactAmmoHeight : AmmoHeight;

        internal float ThrowableRowHeight =>
            !Compact ? ThrowableHeight : AmmoVisible ? CompactStackedThrowableHeight : CompactLoneThrowableHeight;

        private AmmoThrowableLayout(bool ammoVisible, bool throwableVisible, bool highlight, float ammoAlpha, bool compact)
        {
            AmmoVisible = ammoVisible;
            ThrowableVisible = throwableVisible;
            HighlightThrowable = highlight;
            AmmoAlpha = ammoAlpha;
            Compact = compact;
        }

        /// <summary>The bottom-right layout. While <paramref name="visorOwnsReadout"/> (Y4NGZUI's
        /// Immersive hotbar draws the ammo and the throwable) neither the panel nor the row draws, whatever
        /// <paramref name="compactRequested"/> says; otherwise the rows take the compact envelope exactly
        /// while a HUD theme requests it.</summary>
        internal static AmmoThrowableLayout Resolve(
            bool weaponHeld, bool throwableRowVisible, bool throwableHeld, bool lastWeaponAvailable, bool visorOwnsReadout,
            bool compactRequested = false) =>
            new AmmoThrowableLayout(
                !visorOwnsReadout && (weaponHeld || (throwableHeld && lastWeaponAvailable)),
                !visorOwnsReadout && throwableRowVisible,
                !visorOwnsReadout && throwableHeld && throwableRowVisible,
                throwableHeld ? DimmedAlpha : 1f,
                compactRequested);

        /// <summary>Whether the swap key, its icon and the <c>&lt;&gt;</c> fallback show: always in the
        /// stock rows; in the compact line only while another throwable kind has a reserve to switch to.</summary>
        internal static bool SwapShown(bool compact, bool otherKindHasReserve) => !compact || otherKindHasReserve;

        /// <summary>The rows' compensating scale: the 1080p reference over the host canvas's own scale
        /// factor, each floored at 0.001.</summary>
        internal static float HostScale(float screenHeight, float canvasScaleFactor) =>
            System.Math.Max(0.001f, screenHeight / 1080f) / System.Math.Max(0.001f, canvasScaleFactor);

        /// <summary>A TMP preferred width rounded up to a whole pixel, at least 1 and at most <paramref name="cap"/>.</summary>
        internal static float MeasuredWidth(float preferredWidth, float cap) =>
            System.Math.Min(cap, System.Math.Max(1f, (float)System.Math.Ceiling(preferredWidth)));

        /// <summary>
        /// Every throwable-row child's rect and the row's width. Stock: the two bands as built, with the
        /// measured swap key (<see cref="SwapBadgeWidthFor"/>); the other widths are unused. Compact: one
        /// right-aligned line from the TMP preferred widths, the throw key capped at <see cref="BadgeWidth"/>
        /// and the swap key at <see cref="SwapBadgeMaxWidth"/> (past a cap the text ellipses); the icon is
        /// <see cref="LineIconSize"/> square, or the fallback name's width while
        /// <paramref name="iconShown"/> is false. The row is <see cref="CompactWidth"/> wide and grows left to
        /// keep <see cref="LineEdgeGap"/> beyond the leftmost shown child.
        /// </summary>
        internal static ThrowableLine Line(
            bool compact,
            float keyPreferred,
            float countPreferred,
            float swapPreferred,
            float labelPreferred,
            bool swapShown,
            bool iconShown)
        {
            float swap = SwapBadgeWidthFor(swapPreferred);
            if (!compact)
            {
                return new ThrowableLine(
                    new RowChildRect(0f, 0f, 0f, 0.5f, IconLeft, ThrowableBandCenterY, IconSize, IconSize),
                    new RowChildRect(0f, 0f, 0f, 0.5f, IconLeft, ThrowableBandCenterY, IconSize, ThrowBandHeight),
                    new RowChildRect(0f, 0f, 0f, 0.5f, BadgeLeft, ThrowableBandCenterY, BadgeWidth, ThrowBandHeight),
                    new RowChildRect(0f, 0f, 0f, 1f, CountLeft, CountTop, CountWidth, CountHeight),
                    new RowChildRect(0f, 0f, 1f, 0.5f, ContentRight, SwapBandCenterY, swap, SwapBandHeight),
                    new RowChildRect(0f, 0f, 0f, 0.5f, SwapIconLeftFor(swap), SwapBandCenterY, SwapIconSize, SwapIconSize),
                    new RowChildRect(0f, 0f, 0f, 0f, IconLeft, 0f, HeldUnderlineWidth, DividerHeight),
                    Width);
            }

            float key = MeasuredWidth(keyPreferred, BadgeWidth);
            float count = MeasuredWidth(countPreferred, float.PositiveInfinity);
            float art = iconShown ? LineIconSize : MeasuredWidth(labelPreferred, float.PositiveInfinity);
            const float keyRight = -LineInset;
            float countRight = keyRight - key - LineKeyGap;
            float artRight = countRight - count - LineCountGap;
            float artLeft = artRight - art;
            float swapRight = artLeft - LineSwapGap;
            float swapIconRight = swapRight - swap - LineSwapIconGap;
            float leftmost = swapShown ? swapIconRight - LineSwapIconSize : artLeft;
            return new ThrowableLine(
                LineRect(artRight, LineIconSize, LineIconSize),
                LineRect(artRight, art, LineHeight),
                LineRect(keyRight, key, LineHeight),
                LineRect(countRight, count, LineHeight),
                LineRect(swapRight, swap, LineHeight),
                LineRect(swapIconRight, LineSwapIconSize, LineSwapIconSize),
                new RowChildRect(1f, 1f, 1f, 1f, keyRight, LineRuleTop, -artLeft - LineInset, DividerHeight),
                System.Math.Max(CompactWidth, LineEdgeGap - leftmost));
        }

        // A line child: anchored to the slice's top-right, its right edge at right, centred on the line.
        private static RowChildRect LineRect(float right, float width, float height) =>
            new RowChildRect(1f, 1f, 1f, 0.5f, right, LineCenterY, width, height);
    }

    /// <summary>One row child's RectTransform: a point anchor (anchorMin = anchorMax), the pivot, the
    /// anchored position and the size, in 1080p reference px.</summary>
    internal readonly struct RowChildRect
    {
        internal readonly float AnchorX;
        internal readonly float AnchorY;
        internal readonly float PivotX;
        internal readonly float PivotY;
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Width;
        internal readonly float Height;

        internal RowChildRect(float anchorX, float anchorY, float pivotX, float pivotY, float x, float y, float width, float height)
        {
            AnchorX = anchorX;
            AnchorY = anchorY;
            PivotX = pivotX;
            PivotY = pivotY;
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }
    }

    /// <summary>The throwable row's children and width for one mode (<see cref="AmmoThrowableLayout.Line"/>).
    /// <see cref="SwapIcon"/> places both the swap sprite and its <c>&lt;&gt;</c> fallback.</summary>
    internal readonly struct ThrowableLine
    {
        internal readonly RowChildRect Icon;
        internal readonly RowChildRect Label;
        internal readonly RowChildRect ThrowKey;
        internal readonly RowChildRect Count;
        internal readonly RowChildRect SwapHint;
        internal readonly RowChildRect SwapIcon;
        internal readonly RowChildRect Rule;
        internal readonly float Width;

        internal ThrowableLine(
            RowChildRect icon,
            RowChildRect label,
            RowChildRect throwKey,
            RowChildRect count,
            RowChildRect swapHint,
            RowChildRect swapIcon,
            RowChildRect rule,
            float width)
        {
            Icon = icon;
            Label = label;
            ThrowKey = throwKey;
            Count = count;
            SwapHint = swapHint;
            SwapIcon = swapIcon;
            Rule = rule;
            Width = width;
        }
    }
}
