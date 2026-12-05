using UnityEngine;
using BetterArmory.Effects;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Where a chainsaw blood stream comes from: its world origin and spray direction this frame
    /// (#675). False ends the stream. A Better Armory type, so BloodFX's own pose delegate never
    /// appears in a Better Armory signature; <see cref="BloodFxBridge"/> adapts it.
    /// </summary>
    internal delegate bool ChainsawSprayPose(out Vector3 origin, out Vector3 direction);

    /// <summary>
    /// Creature blood (#120) — the bridge from a resolved weapon hit to the Y4NGZBloodFX plugin's
    /// blood system.
    ///
    /// <b>Why this is a bridge and not an implementation.</b> BloodFX already ships a bundle-backed,
    /// pooled, HDRP-decal blood system with a config section, a per-round decal cap, a fade-on-evict
    /// path and a "make this wall receive decals" audit — 2,169 lines whose internals were already
    /// point-and-normal driven and never needed a player for anything but a dictionary key. Building
    /// a second one here to avoid a cross-plugin call would mean a second bundle, a second cap and
    /// two systems competing for the same decal budget. BloodFX is NOT a dependency of this plugin:
    /// the whole call goes through the reflection bridge in <see cref="BloodFxBridge"/> and no-ops
    /// when the plugin is absent, so creature hits simply draw no blood on an install without it.
    /// The contract is one public method (<c>BloodFXCreatureBlood.PlayCreatureBleed</c>).
    ///
    /// <b>What this file decides, and what BloodFX decides.</b> Here: which creatures bleed, in what
    /// colour, from which point, and how many pellets count as one wound. There: how blood looks,
    /// how much of it the world holds, how often it may be placed, and whether the user wants it at
    /// all. The split follows the knowledge — the species roster lives in
    /// <see cref="ImpactMaterialCatalog"/> and the asset budget lives with the assets.
    ///
    /// <b>It draws on every client, like every other weapon cosmetic.</b> Enemy hits are re-traced
    /// identically everywhere (#116), so nothing needs to cross the wire for blood to agree.
    ///
    /// Silent under <c>Weapons / Legacy Enemy Spherecast</c>, for the same reason sparks are: that
    /// path resolves damage without producing a <see cref="WeaponHit"/>, so no creature hit reaches
    /// any of this.
    /// </summary>
    internal static class WeaponCreatureBlood
    {
        /// <summary>Bound from <c>Weapons / Creature Blood</c>. This mod's own switch, on top of
        /// Company's <c>Blood FX / Enabled</c> — turning Company's blood off turns this off too,
        /// but not the reverse, so creature blood can be judged separately from player blood.</summary>
        internal static bool Enabled = true;

        /// <summary>
        /// Global size of every creature blood burst (#147): 1.0, the authored size.
        /// <see cref="AmmoScale"/> is the per-weapon spread layered on top.
        /// </summary>
        internal const float BurstScale = 1f;

        /// <summary>
        /// How much bigger a wound each ammo family makes (#147). Lawson, 2026-08-04: <i>"Could we
        /// make its size dependent on the type of weapon used?"</i>
        ///
        /// <b>Authored, not measured — a starting position for a verdict.</b> The same standing as
        /// <c>ImpactMaterialCatalog.DefaultInsectTint</c> had before the green was seen in game:
        /// nobody has yet watched a shotgun wound next to a pistol wound, so these are a defensible
        /// spread to judge rather than numbers derived from anything. Small caliber is deliberately
        /// pinned at 1.0 as the reference the others are read against.
        ///
        /// <b>The table lives here, not in Company.</b> The ammo families are this plugin's, and
        /// <c>PlayCreatureBleed</c> takes a bare float precisely so the blood system never needs an
        /// opinion about what a shotgun is.
        /// </summary>
        private static float AmmoScale(WeaponAmmoType ammo)
        {
            switch (ammo)
            {
                case WeaponAmmoType.SmallCaliberRounds:
                    return 1.0f;
                case WeaponAmmoType.HeavyCaliberRounds:
                    return 1.45f;
                case WeaponAmmoType.ShotgunShells:
                    return 1.7f;
                case WeaponAmmoType.Grenades:
                    return 2.2f;
                case WeaponAmmoType.Fuel:
                    // The flamethrower resolves damage without producing a WeaponHit, so this arm
                    // is unreachable today. 1.0 rather than a guess at what burning should look
                    // like: an unreachable branch that asserts a number is a claim nobody checked.
                    return 1.0f;
                default:
                    return 1.0f;
            }
        }

        /// <summary>
        /// Bleed a creature at a hit's contact point.
        ///
        /// <b>The direction is the round's, not the surface's.</b> <c>hit.Normal</c> points back out
        /// of the creature toward the shooter, so it is negated: blood follows the bullet through
        /// and sprays onto whatever is behind the target. Handing the raw normal to the spray would
        /// paint the wall the shooter is standing against.
        /// </summary>
        internal static void Play(
            WeaponHit hit, EnemyAI enemy, ImpactMaterial material, int contacts, WeaponAmmoType ammo)
        {
            if (enemy == null)
                return;

            Vector3 travel = hit.Normal.sqrMagnitude > 1e-6f ? -hit.Normal.normalized : Vector3.zero;
            PlayCore(enemy, material, ImpactMaterialCatalog.BloodTint(material), hit.Point, travel, contacts, ammo);
        }

        /// <summary>
        /// Whether a burst can be drawn at all: the same gates <see cref="Play"/> applies (this mod's
        /// <c>Creature Blood</c> switch, the Y4NGZBloodFX plugin, its bundle), without the
        /// per-creature material test. Pure.
        /// </summary>
        internal static bool IsAvailable
        {
            get { return Enabled && BloodFxPluginPresent() && BloodFxBridge.IsAvailable; }
        }

        /// <summary>Whether the creature a collider belongs to bleeds (Flesh or Insect in
        /// <see cref="ImpactMaterialCatalog"/>). False for anything that is not a creature.</summary>
        internal static bool Bleeds(Collider creatureCollider)
        {
            return ImpactMaterialCatalog.Bleeds(ImpactMaterialCatalog.ResolveFromCollider(creatureCollider));
        }

        /// <summary>
        /// One burst at an explicit point travelling along <paramref name="direction"/>, for a
        /// contact the caller located itself (the chainsaw's bar). The caller names the creature and
        /// its material: the saw cuts creature colliders that carry no
        /// <c>EnemyAICollisionDetect</c>, so a collider lookup would find neither. The caller names
        /// the colour too (<paramref name="tint"/>: the chainsaw's contact event carries the
        /// host's). Same gates as <see cref="Play"/>; the burst scale is the saw's ammo scale
        /// (<see cref="WeaponAmmoType.None"/>, 1.0). Returns true only when BloodFX was asked to
        /// play, so a false return lets the caller fall back.
        /// </summary>
        internal static bool PlayAt(
            EnemyAI enemy, ImpactMaterial material, Color tint, Vector3 point, Vector3 direction)
        {
            if (enemy == null || !IsFinite(point) || !IsFinite(direction))
                return false;

            Vector3 travel = direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.zero;
            return PlayCore(enemy, material, tint, point, travel, 1, WeaponAmmoType.None);
        }

        private static bool IsFinite(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsInfinity(v.x)
                && !float.IsNaN(v.y) && !float.IsInfinity(v.y)
                && !float.IsNaN(v.z) && !float.IsInfinity(v.z);
        }

        /// <summary>The one gating, tint and scale path under <see cref="Play"/> and <see cref="PlayAt"/>.</summary>
        private static bool PlayCore(
            EnemyAI enemy, ImpactMaterial material, Color tint, Vector3 point, Vector3 travel,
            int contacts, WeaponAmmoType ammo)
        {
            if (!Enabled || enemy == null || !ImpactMaterialCatalog.Bleeds(material))
                return false;

            // BloodFX ships as its own Y4NGZBloodFX.dll plugin. Neither it nor Company is a
            // dependency of Better Armory, and the blood plugin is separately installable, so
            // touching BloodFXCreatureBlood is never unconditionally safe — the type reference sits
            // in a non-inlined method behind a presence gate, the same idiom the CCTV bridges use.
            if (!BloodFxPluginPresent())
            {
                NoteBloodFxAbsent();
                return false;
            }

            return PlayViaBloodFx(enemy, tint, point, travel, contacts, ammo);
        }

        private static bool? _bloodFxPluginPresent;

        /// <summary>Whether the Y4NGZBloodFX plugin is loaded (cached on the first call; BepInEx's
        /// plugin table is complete once the game is running). Also the chainsaw's session line
        /// (#531).</summary>
        internal static bool BloodFxPluginPresent()
        {
            if (!_bloodFxPluginPresent.HasValue)
                _bloodFxPluginPresent = BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("com.y4ngz.bloodfx");
            return _bloodFxPluginPresent.Value;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool PlayViaBloodFx(
            EnemyAI enemy, Color tint, Vector3 point, Vector3 travel, int contacts, WeaponAmmoType ammo)
        {
            if (!BloodFxBridge.IsAvailable)
            {
                NoteBloodFxUnavailable();
                return false;
            }

            float scale = Mathf.Max(0.01f, BurstScale * AmmoScale(ammo));
            return BloodFxBridge.PlayCreatureBleed(enemy.GetInstanceID(), point, travel, tint, contacts, scale);
        }

        /// <summary>BloodFX is an optional mod: its absence is one Info line per session.</summary>
        private static void NoteBloodFxAbsent()
        {
            if (LogGate.Once("BetterArmory.BloodFx.absent", LogScope.Session))
                Plugin.Log?.LogInfo(
                    "[BetterArmory.BloodFx] Y4NGZBloodFX (com.y4ngz.bloodfx) is not installed; flesh and insect " +
                    "creatures draw no blood; install Y4NGZBloodFX for creature blood.");
        }

        /// <summary>BloodFX installed but reporting its creature blood unavailable, which its own
        /// Enabled setting does on purpose: one Info line per session.</summary>
        private static void NoteBloodFxUnavailable()
        {
            if (LogGate.Once("BetterArmory.BloodFx.unavailable", LogScope.Session))
                Plugin.Log?.LogInfo(
                    "[BetterArmory.BloodFx] Y4NGZBloodFX reports creature blood unavailable; flesh and insect " +
                    "creatures draw no blood; check '[08 - Blood FX] Enabled' in com.y4ngz.bloodfx.cfg " +
                    "and the Y4NGZBloodFX log.");
        }

        /// <summary>
        /// Whether BloodFX also exposes sustained creature streams (BloodVFX 1.1.1 and later; the
        /// released 1.0.1 does not, which is normal).
        /// </summary>
        internal static bool StreamsAvailable
        {
            get { return IsAvailable && BloodFxBridge.StreamsAvailable; }
        }

        /// <summary>
        /// A bleeding cut that found neither a wound nor a stream to open. Silent while this mod's
        /// own <c>Creature Blood</c> switch is off. BloodFX absent or reporting its blood unavailable
        /// is the burst path's Info line; a BloodFX that is available but lacks both the
        /// creature-wound and the creature-stream API is one Warning per session naming the missing
        /// members.
        /// </summary>
        internal static void NoteStreamsUnavailable(string label)
        {
            if (!Enabled)
                return;

            if (!BloodFxPluginPresent())
                NoteBloodFxAbsent();
            else if (!BloodFxBridge.IsAvailable)
                NoteBloodFxUnavailable();
            else if (LogGate.Once("BetterArmory.BloodFx.woundStreamApi", LogScope.Session))
                Plugin.Log?.LogWarning(
                    "[BetterArmory.BloodFx] Y4NGZBloodFX lacks the creature-wound API (missing: " +
                    (BloodFxBridge.WoundApiMissing ?? "?") + ") and the creature-stream API (missing: " +
                    (BloodFxBridge.StreamsMissing ?? "?") + "); " + label + " cuts draw their burst only; " +
                    "update Y4NGZBloodFX (wounds need BloodVFX 1.1.5, streams 1.1.1).");
        }

        /// <summary>
        /// Open a sustained blood stream on <paramref name="creatureRoot"/>, polled each frame for
        /// its origin and direction through <paramref name="pose"/>, in <paramref name="tint"/>, the
        /// colour the creature's burst draws (<see cref="ImpactMaterialCatalog.BloodTint"/>, the
        /// host's for the chainsaw: the Bracken's green, the authored red for flesh). A BloodFX
        /// without the tinted stream call draws the authored colour. False when unavailable, an
        /// argument is null, or BloodFX declines (a normal outcome: caps, config).
        /// </summary>
        internal static bool BeginSpray(
            int key, Transform creatureRoot, ChainsawSprayPose pose, float scale, string label, Color tint)
        {
            if (creatureRoot == null || pose == null || !StreamsAvailable)
                return false;

            float safeScale = float.IsNaN(scale) || float.IsInfinity(scale) ? 1f : Mathf.Max(0.01f, scale);
            return BloodFxBridge.BeginCreatureStream(key, creatureRoot, pose, safeScale, label, tint);
        }

        /// <summary>One spurt on an open stream; a no-op when streams are unavailable.</summary>
        internal static void PulseSpray(int key, float intensity)
        {
            if (!BloodFxBridge.StreamsAvailable)
                return;

            BloodFxBridge.PulseCreatureStream(key, float.IsNaN(intensity) ? 0f : Mathf.Clamp01(intensity));
        }

        /// <summary>
        /// Close a stream. Deliberately not behind <see cref="IsAvailable"/>: a stream opened
        /// before the user switched blood off must still close. Never throws.
        /// </summary>
        internal static void EndSpray(int key, string reason)
        {
            if (!BloodFxBridge.StreamsAvailable)
                return;

            BloodFxBridge.EndCreatureStream(key, reason);
        }

        /// <summary>
        /// Whether BloodFX also exposes the creature-wound API (BloodVFX 1.1.5 and later, #765
        /// W9-D2): a bone-parented gush, a per-cut slash and a body mark. Behind the same gates as
        /// <see cref="IsAvailable"/>; an older BloodFX lacks it, which is normal.
        /// </summary>
        internal static bool WoundsAvailable
        {
            get { return IsAvailable && BloodFxBridge.HasWoundApi; }
        }

        /// <summary>
        /// Open a wound (#765 W9-D2): a gush parented to <paramref name="anchor"/> (a creature bone)
        /// at <paramref name="localPoint"/>, throwing along <paramref name="localDirection"/>, both
        /// in the anchor's local space, in <paramref name="tint"/> (<see cref="Color.clear"/> is the
        /// authored red). Restarting an open <paramref name="key"/> replaces it. False when wounds
        /// are unavailable, <paramref name="key"/> is 0 (<see cref="EndWound"/> could never close
        /// it), the anchor is null, a point or direction is non-finite, or BloodFX declines (a
        /// normal outcome: caps, config).
        /// </summary>
        internal static bool BeginWound(
            int key, Transform anchor, Vector3 localPoint, Vector3 localDirection, Color tint, float scale, string label)
        {
            if (key == 0 || anchor == null || !IsFinite(localPoint) || !IsFinite(localDirection) || !WoundsAvailable)
                return false;

            float safeScale = SafeWoundScale(scale);
            return BloodFxBridge.BeginCreatureWound(key, anchor, localPoint, localDirection, tint, safeScale, label);
        }

        /// <summary>
        /// One pulse on an open wound (#765 W9-D2): a keep-alive, the gush again, and a slash along
        /// the world-space <paramref name="cutDirection"/> (zero is no slash). Intensity is clamped
        /// to [0, 1] (NaN as 0); a non-finite direction is no slash. A no-op when the wound API is
        /// missing, like <see cref="PulseSpray"/>.
        /// </summary>
        internal static void PulseWound(int key, float intensity, Vector3 cutDirection)
        {
            if (!BloodFxBridge.HasWoundApi)
                return;

            BloodFxBridge.PulseCreatureWound(
                key,
                float.IsNaN(intensity) ? 0f : Mathf.Clamp01(intensity),
                IsFinite(cutDirection) ? cutDirection : Vector3.zero);
        }

        /// <summary>
        /// One slash at a world <paramref name="point"/> along <paramref name="direction"/>, for a
        /// cut without a wound (#765 W9-D2: a refused wound, a player). <paramref name="key"/> is
        /// only BloodFX's 0.12 s rate-limit key. False when wounds are unavailable, an input is
        /// non-finite, or BloodFX declines.
        /// </summary>
        internal static bool PlaySlash(int key, Vector3 point, Vector3 direction, Color tint, float scale)
        {
            if (!IsFinite(point) || !IsFinite(direction) || !WoundsAvailable)
                return false;

            return BloodFxBridge.PlayCreatureSlash(key, point, direction, tint, SafeWoundScale(scale));
        }

        /// <summary>
        /// Close a wound; BloodFX lets its drops finish falling. Deliberately not behind
        /// <see cref="IsAvailable"/>: a wound opened before the user switched blood off must still
        /// close. Never throws.
        /// </summary>
        internal static void EndWound(int key, string reason)
        {
            if (key == 0 || !BloodFxBridge.HasWoundApi)
                return;

            BloodFxBridge.EndCreatureWound(key, reason);
        }

        /// <summary>
        /// One body decal on <paramref name="anchor"/> at <paramref name="worldSurface"/>, projecting
        /// along <paramref name="worldDirection"/>, the direction the blow travelled into the body
        /// (#765 W9-D2). <paramref name="key"/> is the creature's mark channel (use a stable
        /// per-creature key: BloodFX caps the marks per key). True when BloodFX placed a mark; false
        /// when wounds are unavailable, the anchor is null, an input is non-finite, or nothing was
        /// placed.
        /// </summary>
        internal static bool PlaceBodyMark(
            int key, Transform anchor, Vector3 worldSurface, Vector3 worldDirection, Color tint, float scale, string label)
        {
            if (anchor == null || !IsFinite(worldSurface) || !IsFinite(worldDirection) || !WoundsAvailable)
                return false;

            GameObject mark = BloodFxBridge.PlaceCreatureBodyMark(
                key, anchor, worldSurface, worldDirection, tint, SafeWoundScale(scale), label);
            return mark != null;
        }

        /// <summary>A wound, slash or mark size for BloodFX (#765 W9-D2): NaN or infinite as 1, at
        /// least 0.01, as <see cref="BeginSpray"/>'s; BloodFX clamps it to [0.25, 4] itself.</summary>
        private static float SafeWoundScale(float scale)
        {
            return float.IsNaN(scale) || float.IsInfinity(scale) ? 1f : Mathf.Max(0.01f, scale);
        }
    }
}
