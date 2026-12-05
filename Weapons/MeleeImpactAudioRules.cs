using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Which of a melee swing's three sounds a take or pitch is for (#722 W7-S). The value is part
    /// of the hash key, so one swing's whoosh, creature hit and world hit do not pick in lockstep.
    /// </summary>
    internal enum MeleeAudioClass : byte
    {
        Swing = 0,
        Creature = 1,
        World = 2,
    }

    /// <summary>
    /// Where a melee clip comes from (#722 W7-S). Every source is an asset the game or this
    /// package already has: the shipped FAB impact bundle, or the vanilla knife's clips read at
    /// runtime by name and never copied.
    /// </summary>
    internal enum MeleeClipSource : byte
    {
        /// <summary>A clip in <c>y4ngz-upgrades-impactaudio.armorybundle</c>, by family and variant.</summary>
        ImpactBundle = 0,
        /// <summary>A vanilla <c>KnifeItem.hitSFX</c> clip, by <c>AudioClip.name</c>.</summary>
        VanillaKnifeHit = 1,
        /// <summary>A vanilla <c>KnifeItem.swingSFX</c> clip, by <c>AudioClip.name</c>.</summary>
        VanillaKnifeSwing = 2,
    }

    /// <summary>
    /// One clip a melee weapon can play (#722 W7-S), named without Unity so the console checks can
    /// prove every reference resolves to a clip that exists.
    /// </summary>
    internal readonly struct MeleeClipRef
    {
        public readonly MeleeClipSource Source;

        /// <summary>The bundle family; meaningful for <see cref="MeleeClipSource.ImpactBundle"/> only.</summary>
        public readonly WeaponImpactSoundFamily Family;

        /// <summary>The 0-based bundle variant; meaningful for <see cref="MeleeClipSource.ImpactBundle"/> only.</summary>
        public readonly int Variant;

        /// <summary>The vanilla <c>AudioClip.name</c>; null for <see cref="MeleeClipSource.ImpactBundle"/>.</summary>
        public readonly string VanillaName;

        private MeleeClipRef(MeleeClipSource source, WeaponImpactSoundFamily family, int variant, string vanillaName, string name)
        {
            Source = source;
            Family = family;
            Variant = variant;
            VanillaName = vanillaName;
            Name = name;
        }

        /// <summary>A FAB impact-bundle clip. A variant the family does not have names nothing, so
        /// a bad table row misses its clip (the runtime's declared shovel fallback) instead of
        /// failing the table's initialiser.</summary>
        public static MeleeClipRef Impact(WeaponImpactSoundFamily family, int zeroBasedVariant) =>
            new MeleeClipRef(MeleeClipSource.ImpactBundle, family, zeroBasedVariant, null,
                zeroBasedVariant >= 0 && zeroBasedVariant < WeaponImpactAudioModel.VariantCount(family)
                    ? WeaponImpactAudioModel.AddressFor(family, zeroBasedVariant)
                    : string.Empty);

        /// <summary>A vanilla knife hit clip, by name.</summary>
        public static MeleeClipRef KnifeHit(string clipName) =>
            new MeleeClipRef(MeleeClipSource.VanillaKnifeHit, default, 0, clipName, clipName ?? string.Empty);

        /// <summary>A vanilla knife swing clip, by name.</summary>
        public static MeleeClipRef KnifeSwing(string clipName) =>
            new MeleeClipRef(MeleeClipSource.VanillaKnifeSwing, default, 0, clipName, clipName ?? string.Empty);

        /// <summary>The bundle address (<see cref="WeaponImpactAudioModel.AddressFor"/>) or the
        /// vanilla <c>AudioClip.name</c>, built once so a hit never formats a string.</summary>
        public string Name { get; }
    }

    /// <summary>
    /// One melee weapon's sounds (#722 W7-S): the clips and pitch band of the swing and of a
    /// creature or player hit, and the FAB families a Metal or Wood world hit plays. A Default
    /// world hit plays the family its surface tag already picks, so concrete still sounds like
    /// concrete under every weapon.
    /// </summary>
    internal sealed class MeleeAudioSet
    {
        public string WeaponId;
        public MeleeClipRef[] Swing;
        public float SwingPitchMin, SwingPitchMax;
        public MeleeClipRef[] Creature;
        public float CreaturePitchMin, CreaturePitchMax;
        public WeaponImpactSoundFamily WorldMetal, WorldWood;
        public float WorldPitchMin, WorldPitchMax;
    }

    /// <summary>
    /// The Fire Axe, Crowbar and Machete sounds (#722 W7-S), which replace the vanilla Shovel's
    /// clips those weapons played before, and the take and pitch every peer picks for one swing.
    /// Both come from the weapon's NetworkObjectId, the swing serial already on every swing and hit
    /// message, and the sound's class, never from a peer's own random state or history, so the
    /// holder, the host and every remote hear the same take at the same pitch without any new
    /// field on the wire. Pure C# (no Unity), so the console checks link it.
    /// </summary>
    internal static class MeleeImpactAudioRules
    {
        /// <summary>Every band is clamped into this, so a melee sound never drifts far from its
        /// recorded pitch.</summary>
        internal const float MinPitch = 0.85f, MaxPitch = 1.15f;

        /// <summary>Different salts keep a swing's take and its pitch from moving together.</summary>
        private const uint TakeSalt = 0x54414B45u, PitchSalt = 0x50544348u;

        /// <summary>Vanilla <c>KnifeItem.hitSFX</c>, in prefab order.</summary>
        internal static readonly string[] VanillaKnifeHitNames = { "KnifeStab", "KnifeStab2" };

        /// <summary>Vanilla <c>KnifeItem.swingSFX</c>, in prefab order.</summary>
        internal static readonly string[] VanillaKnifeSwingNames = { "SwingKnife", "SwingKnife2", "SwingKnife3" };

        /// <summary>The vanilla Shovel/StopSign/YieldSign clips and the footstep hitSurfaceSFX the
        /// shovel plays on a world hit: the sound these weapons move away from, so no set may name
        /// one.</summary>
        internal static readonly string[] ShovelClipNames =
        {
            "ShovelSwing", "ShovelHitDefault", "ShovelHitDefault2", "ShovelReelUp",
            "HitDirt", "HitMetal", "HitWood", "HitCarpet", "HitWater",
        };

        /// <summary>One row per <c>WeaponFireMode.MeleeSwing</c> weapon. The picks, their sources and
        /// the declared fallbacks are in docs/weapons/24-melee-swing-runtime.md, "Melee audio (#722
        /// W7-S)"; the measurements behind them in that slice's clip audit.</summary>
        internal static readonly MeleeAudioSet[] Sets =
        {
            // A heavy chop: the knife's lowest whoosh, pitched down, and the three Soft thuds with the
            // lowest spectral centroid.
            new MeleeAudioSet
            {
                WeaponId = WeaponLandmarkCatalog.FireAxeId,
                Swing = new[] { MeleeClipRef.KnifeSwing("SwingKnife") },
                SwingPitchMin = 0.85f, SwingPitchMax = 0.92f,
                Creature = new[]
                {
                    MeleeClipRef.Impact(WeaponImpactSoundFamily.Soft, 1),
                    MeleeClipRef.Impact(WeaponImpactSoundFamily.Soft, 2),
                    MeleeClipRef.Impact(WeaponImpactSoundFamily.Soft, 3),
                },
                CreaturePitchMin = 0.85f, CreaturePitchMax = 0.95f,
                WorldMetal = WeaponImpactSoundFamily.Metal,
                WorldWood = WeaponImpactSoundFamily.Wood,
                WorldPitchMin = 0.85f, WorldPitchMax = 0.95f,
            },
            // A metal bar: the lowest and middle knife whooshes and the three General hits with the
            // lowest spectral centroid.
            new MeleeAudioSet
            {
                WeaponId = WeaponLandmarkCatalog.CrowbarId,
                Swing = new[] { MeleeClipRef.KnifeSwing("SwingKnife"), MeleeClipRef.KnifeSwing("SwingKnife3") },
                SwingPitchMin = 0.92f, SwingPitchMax = 1.00f,
                Creature = new[]
                {
                    MeleeClipRef.Impact(WeaponImpactSoundFamily.General, 1),
                    MeleeClipRef.Impact(WeaponImpactSoundFamily.General, 3),
                    MeleeClipRef.Impact(WeaponImpactSoundFamily.General, 4),
                },
                CreaturePitchMin = 0.92f, CreaturePitchMax = 1.02f,
                WorldMetal = WeaponImpactSoundFamily.Metal,
                WorldWood = WeaponImpactSoundFamily.Wood,
                WorldPitchMin = 0.95f, WorldPitchMax = 1.08f,
            },
            // A blade: the two brightest knife whooshes, the knife's own stabs, and Tinplate's
            // shorter, lighter ring on metal.
            new MeleeAudioSet
            {
                WeaponId = WeaponLandmarkCatalog.MacheteId,
                Swing = new[] { MeleeClipRef.KnifeSwing("SwingKnife2"), MeleeClipRef.KnifeSwing("SwingKnife3") },
                SwingPitchMin = 1.02f, SwingPitchMax = 1.15f,
                Creature = new[] { MeleeClipRef.KnifeHit("KnifeStab"), MeleeClipRef.KnifeHit("KnifeStab2") },
                CreaturePitchMin = 1.00f, CreaturePitchMax = 1.12f,
                WorldMetal = WeaponImpactSoundFamily.Tinplate,
                WorldWood = WeaponImpactSoundFamily.Wood,
                WorldPitchMin = 1.05f, WorldPitchMax = 1.15f,
            },
        };

        /// <summary>The weapon's set, matched by ordinal id; null for every other weapon (the
        /// chainsaw included), which keeps the sounds it already had.</summary>
        internal static MeleeAudioSet For(string weaponId)
        {
            if (weaponId == null)
                return null;

            for (int i = 0; i < Sets.Length; i++)
            {
                if (string.Equals(Sets[i].WeaponId, weaponId, StringComparison.Ordinal))
                    return Sets[i];
            }
            return null;
        }

        /// <summary>
        /// The take of one swing's sound: -1 when <paramref name="count"/> is 0 or less, else in
        /// [0, count). Every peer derives the same index from the same swing.
        /// </summary>
        internal static int Take(ulong weaponNetworkObjectId, ushort serial, MeleeAudioClass cls, int count)
        {
            if (count <= 0)
                return -1;

            uint h = Mix(Seed(weaponNetworkObjectId, TakeSalt), Key(serial, cls));
            return (int)(h % (uint)count);
        }

        /// <summary>
        /// The pitch of one swing's sound, in [min, max] after both bounds are clamped into
        /// [<see cref="MinPitch"/>, <see cref="MaxPitch"/>] and swapped if min is above max. A NaN
        /// or infinite bound counts as 1, the clip's recorded pitch.
        /// </summary>
        internal static float Pitch(ulong weaponNetworkObjectId, ushort serial, MeleeAudioClass cls, float min, float max)
        {
            float lo = BandBound(min), hi = BandBound(max);
            if (lo > hi)
            {
                float swap = lo;
                lo = hi;
                hi = swap;
            }

            uint h = Mix(Seed(weaponNetworkObjectId, PitchSalt), Key(serial, cls));
            return (float)(lo + (hi - lo) * (h / 4294967296d));
        }

        /// <summary>
        /// The FAB family a world hit plays: the set's Metal or Wood family for those wire
        /// families, otherwise <paramref name="tagFamily"/>, the family the surface tag already
        /// picks. A null set keeps the tag family.
        /// </summary>
        internal static WeaponImpactSoundFamily WorldFamily(MeleeAudioSet set, WeaponWorldImpactFamily wire, WeaponImpactSoundFamily tagFamily)
        {
            if (set == null)
                return tagFamily;

            switch (wire)
            {
                case WeaponWorldImpactFamily.Metal:
                    return set.WorldMetal;
                case WeaponWorldImpactFamily.Wood:
                    return set.WorldWood;
                default:
                    return tagFamily;
            }
        }

        /// <summary>The world hit's 0-based variant of <paramref name="family"/>:
        /// <c>Take(id, serial, World, WeaponImpactAudioModel.VariantCount(family))</c>.</summary>
        internal static int WorldVariant(ulong weaponNetworkObjectId, ushort serial, WeaponImpactSoundFamily family) =>
            Take(weaponNetworkObjectId, serial, MeleeAudioClass.World, WeaponImpactAudioModel.VariantCount(family));

        /// <summary>Non-finite counts as 1; finite clamps into [MinPitch, MaxPitch].</summary>
        private static float BandBound(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 1f;
            if (value < MinPitch)
                return MinPitch;
            return value > MaxPitch ? MaxPitch : value;
        }

        /// <summary>Folds the id's high word in, so an id above 2^32 still moves the hash.</summary>
        private static uint Seed(ulong weaponNetworkObjectId, uint salt) =>
            (uint)weaponNetworkObjectId ^ (uint)(weaponNetworkObjectId >> 32) ^ salt;

        private static uint Key(ushort serial, MeleeAudioClass cls) => serial | ((uint)cls << 16);

        /// <summary>The integer mix of <c>LguFirearmMath.Unit</c> (and the ballistics spread),
        /// copied so this file stays standalone.</summary>
        private static uint Mix(uint a, uint b)
        {
            unchecked
            {
                uint h = a ^ (b * 0x9E3779B9u);
                h ^= h >> 15;
                h *= 0x2C1B3C6Du;
                h ^= h >> 12;
                h *= 0x297A2D39u;
                h ^= h >> 15;
                return h;
            }
        }
    }
}
