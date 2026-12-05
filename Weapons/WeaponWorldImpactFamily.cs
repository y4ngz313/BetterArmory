namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The three world-surface families shared by impact bursts and bullet holes.</summary>
    internal enum WeaponWorldImpactFamily
    {
        Default,
        Metal,
        Wood,
    }

    /// <summary>
    /// What struck a world surface (#680, #722). A shot leaves a bullet hole. A melee contact
    /// never does: a plain <see cref="Melee"/> contact draws only the burst and the surface clip,
    /// and the three shaped members also leave a directional mark
    /// (<see cref="WeaponWorldImpactFamilies.LeavesMark"/>): an axe chop, a blade slash or a
    /// blunt hit. The numeric values are the decal classes of the shared decal cache, so a mark
    /// of one shape never replaces a mark of another shape or a bullet hole in place.
    /// </summary>
    internal enum WeaponWorldContactKind
    {
        Shot = 0,
        Melee = 1,
        MeleeChop = 2,
        MeleeSlash = 3,
        MeleeBlunt = 4,
    }

    /// <summary>
    /// Which family a surface tag draws, Unity-free so the chainsaw's rule checks can reach it.
    /// Keyed on the real tag strings of the live 15-entry footstep surface table:
    ///
    /// <code>
    ///  0 Concrete[HitDirt]    1 Gravel[HitDirt]    2 Catwalk[HitMetal]   3 Aluminum[HitMetal]
    ///  4 Grass[HitDirt]       5 Rock[HitDirt]      6 Puddle[HitWater]    7 Tiles[HitDirt]
    ///  8 Snow[HitDirt]        9 Carpet[HitCarpet] 10 Untagged[HitDirt]  11 Wood[HitWood]
    /// 12 Slime[HitWater]     13 Tree[HitWood]     14 AnomalyObject[NO CLIP]
    /// </code>
    ///
    /// <b>The first routing shipped matched the wrong substrings.</b> It looked for
    /// <c>metal</c>/<c>catwalk</c>/<c>grate</c> and <c>wood</c>, which misses BOTH names the game
    /// actually authors for metal — the ship hull is <c>Aluminum</c> — and misses <c>Tree</c>.
    /// The live log recorded the result: <c>surface=3('Aluminum')</c> drawing concrete dust on a
    /// metal hull. Vanilla settles the grouping itself, and this agrees with it: Catwalk and
    /// Aluminum share <c>HitMetal</c>, Wood and Tree share <c>HitWood</c>.
    /// </summary>
    internal static class WeaponWorldImpactFamilies
    {
        /// <summary>
        /// Whether a world surface struck by <paramref name="kind"/> keeps a bullet hole (#680): a
        /// shot does, melee contact does not.
        /// </summary>
        internal static bool LeavesBulletHole(WeaponWorldContactKind kind) => kind == WeaponWorldContactKind.Shot;

        /// <summary>
        /// Whether a world surface struck by <paramref name="kind"/> keeps a melee mark (#722): the
        /// three shaped melee kinds do; a shot (bullet hole instead) and a plain melee contact do not.
        /// </summary>
        internal static bool LeavesMark(WeaponWorldContactKind kind) =>
            kind == WeaponWorldContactKind.MeleeChop
            || kind == WeaponWorldContactKind.MeleeSlash
            || kind == WeaponWorldContactKind.MeleeBlunt;

        /// <summary>
        /// The family <paramref name="tag"/> names. Exact matches first, then a substring net for
        /// tags no vanilla moon authors — a modded interior naming a surface <c>MetalGrate</c>
        /// should spark rather than fall back to rock dust. Null, empty and every other tag are
        /// Default (concrete), the pre-#140 behaviour.
        /// </summary>
        internal static WeaponWorldImpactFamily ForSurfaceTag(string tag)
        {
            if (string.IsNullOrEmpty(tag))
                return WeaponWorldImpactFamily.Default;

            // Vanilla's authored tags, exact — read off a live table, not guessed.
            if (tag == "Catwalk" || tag == "Aluminum")
                return WeaponWorldImpactFamily.Metal;
            if (tag == "Wood" || tag == "Tree")
                return WeaponWorldImpactFamily.Wood;

            // Net for tags outside the vanilla table: modded interiors and moons author their own.
            // Case-insensitive in place rather than through a lowered copy: this runs per hit (#475 L1).
            if (TagContains(tag, "metal") || TagContains(tag, "steel") || TagContains(tag, "alumin")
                || TagContains(tag, "catwalk") || TagContains(tag, "grate"))
                return WeaponWorldImpactFamily.Metal;
            if (TagContains(tag, "wood") || TagContains(tag, "plank") || TagContains(tag, "tree"))
                return WeaponWorldImpactFamily.Wood;

            return WeaponWorldImpactFamily.Default;
        }

        private static bool TagContains(string tag, string fragment)
        {
            return tag.IndexOf(fragment, System.StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
