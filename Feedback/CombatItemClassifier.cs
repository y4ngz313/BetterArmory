using System.Collections.Generic;
using GameNetcodeStuff;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.Interactive.Feedback
{
    internal static class CombatItemClassifier
    {
        private static readonly Dictionary<int, ItemClassification> ClassificationCache =
            new Dictionary<int, ItemClassification>();

        internal static bool IsAimedWeapon(GrabbableObject held)
        {
            return held != null && GetClassification(held).Aimed;
        }

        internal static bool IsMeleeWeapon(GrabbableObject held)
        {
            return held != null && GetClassification(held).Melee;
        }

        internal static bool IsInteractiveHeldItem(GrabbableObject held)
        {
            return held != null && GetClassification(held).Interactive;
        }

        /// <summary>
        /// True when the held item draws a weapon reticle: any configured Y4NGZ weapon or a
        /// ShotgunItem. This is the weapon-context gate for the interaction cue (#384): the
        /// vanilla interaction icon is only replaced while one of these is in hand.
        /// </summary>
        internal static bool PresentsWeaponReticle(GrabbableObject held)
        {
            return held != null && GetClassification(held).Shape != ReticleShape.None;
        }

        internal static ReticleShape ResolveReticleShape(
            GrabbableObject held,
            out WeaponConfig weaponConfig)
        {
            if (held == null)
            {
                weaponConfig = null;
                return ReticleShape.None;
            }

            ItemClassification classification = GetClassification(held);
            weaponConfig = classification.WeaponConfig;
            return classification.Shape;
        }

        internal static void ClearCache()
        {
            ClassificationCache.Clear();
        }

        internal static bool IsLikelyLocalAimedWeaponHit(PlayerControllerB playerWhoHit)
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null) return false;
            if (playerWhoHit == localPlayer) return true;
            return playerWhoHit == null && IsAimedWeapon(localPlayer.currentlyHeldObjectServer);
        }

        internal static string GetHeldItemDebugName(PlayerControllerB player)
        {
            GrabbableObject held = player != null ? player.currentlyHeldObjectServer : null;
            if (held == null) return string.Empty;

            Item item = held.itemProperties;
            if (item != null && !string.IsNullOrWhiteSpace(item.itemName))
                return item.itemName;

            return held.name ?? string.Empty;
        }

        private static string BuildItemHaystack(GrabbableObject held)
        {
            Item item = held.itemProperties;
            return string.Concat(
                    held.GetType().FullName, " ",
                    held.GetType().Name, " ",
                    held.name, " ",
                    item != null ? item.itemName : string.Empty, " ",
                    item != null ? item.name : string.Empty)
                .ToLowerInvariant();
        }

        private static ItemClassification GetClassification(GrabbableObject held)
        {
            int id = held.GetInstanceID();
            if (ClassificationCache.TryGetValue(id, out ItemClassification cached))
                return cached;

            ItemClassification classification = Classify(held);
            ClassificationCache[id] = classification;
            return classification;
        }

        private static ItemClassification Classify(GrabbableObject held)
        {
            Item item = held.itemProperties;

            // Y4NGZ configuration is authoritative and must run before every heuristic. Native and
            // first-generation cloned weapons have different runtime bases, so resolve both paths.
            if (held is Y4NGZWeaponBase nativeWeapon)
                return ClassifyConfiguredWeapon(nativeWeapon.Config);

            Y4NGZWeaponItem companion = held.GetComponent<Y4NGZWeaponItem>();
            if (companion != null)
                return ClassifyConfiguredWeapon(companion.Config);

            // An ammo box is carried only to be loaded. Its name ("Shotgun Shells", "Rifle Rounds",
            // "Rocket") would otherwise match the aimed-weapon heuristic below.
            if (held.GetComponent<AmmoPickupItem>() != null)
                return new ItemClassification { Interactive = true };

            // Any remaining ShotgunItem is genuinely non-Y4NGZ. Its type is a stronger signal than
            // names supplied by mods and always receives the inward-facing shotgun brackets.
            if (held is ShotgunItem)
            {
                return new ItemClassification
                {
                    Aimed = true,
                    Interactive = true,
                    Shape = ReticleShape.Shotgun,
                };
            }

            string haystack = BuildItemHaystack(held);
            if (string.IsNullOrWhiteSpace(haystack))
            {
                return new ItemClassification
                {
                    Interactive = item == null || (item.toolTips != null && item.toolTips.Length > 0)
                };
            }

            bool melee = ContainsAny(haystack,
                "shovel", "knife", "kitchen knife", "stop sign", "stopsign",
                "yield sign", "yieldsign", "melee", "hammer", "axe")
                || ContainsWholeToken(haystack, "bat");

            bool excludedFromAimed = melee || ContainsAny(haystack,
                "spray", "flashlight", "walkie", "boombox", "jetpack", "key", "lockpicker");

            bool aimed = !excludedFromAimed && ContainsAny(haystack,
                "flamethrower", "flame thrower", "flame_thrower", "flame-thrower",
                "shotgun", "gun", "pistol", "revolver", "rifle", "smg",
                "launcher", "rocket", "cannon", "blaster", "laser", "zap",
                "taser", "stun gun", "crossbow", "bow", "dart");

            if (!aimed && item != null && item.isDefensiveWeapon && item.itemIsTrigger && item.twoHanded)
                aimed = true;

            if (!melee && item != null && item.isDefensiveWeapon && !aimed)
                melee = true;

            bool interactive = item == null
                               || item.itemIsTrigger
                               || item.holdButtonUse
                               || item.canBeInspected
                               || (item.toolTips != null && item.toolTips.Length > 0);

            return new ItemClassification
            {
                Aimed = aimed,
                Melee = melee,
                Interactive = interactive,
                // A name-heuristic aimed weapon keeps its Aimed/Melee classification for hit
                // feedback, but draws no reticle (#384): the crosshair and the interaction cue are
                // reserved for configured Y4NGZ weapons and the ShotgunItem type above.
                Shape = ReticleShape.None,
            };
        }

        private static ItemClassification ClassifyConfiguredWeapon(WeaponConfig config)
        {
            // A melee swing weapon (#675) is a melee weapon, not an aimed one: an anonymous enemy hit
            // while it is held was never its shot. Its reticle still comes from its crosshair family.
            bool meleeSwing = config != null && config.FireMode == WeaponFireMode.MeleeSwing;
            // An extinguisher (#675) deals no damage, so an anonymous enemy hit while it is held was
            // never its shot either; it is not a melee weapon. Its reticle also comes from its family.
            bool spray = config != null && config.FireMode == WeaponFireMode.ExtinguisherStream;
            return new ItemClassification
            {
                Aimed = !meleeSwing && !spray,
                Melee = meleeSwing,
                Interactive = true,
                WeaponConfig = config,
                // A missing config is still a declared Y4NGZ weapon; do not fall through to a name
                // heuristic. The compact fallback keeps it usable while making the defect obvious.
                Shape = config != null
                    ? ShapeForFamily(config.CrosshairFamily)
                    : ReticleShape.Pistol,
            };
        }

        private static ReticleShape ShapeForFamily(WeaponCrosshairFamily family)
        {
            switch (family)
            {
                case WeaponCrosshairFamily.Marksman:
                    return ReticleShape.Marksman;
                case WeaponCrosshairFamily.Pistol:
                    return ReticleShape.Pistol;
                case WeaponCrosshairFamily.ShotgunBracket:
                    return ReticleShape.Shotgun;
                case WeaponCrosshairFamily.Stream:
                    return ReticleShape.Stream;
                case WeaponCrosshairFamily.Projectile:
                    return ReticleShape.Projectile;
                default:
                    return ReticleShape.Rifle;
            }
        }

        private static bool ContainsAny(string value, params string[] needles)
        {
            for (int i = 0; i < needles.Length; i++)
            {
                if (value.Contains(needles[i])) return true;
            }

            return false;
        }

        private static bool ContainsWholeToken(string value, string token)
        {
            int start = 0;
            while (start <= value.Length - token.Length)
            {
                int match = value.IndexOf(token, start, System.StringComparison.Ordinal);
                if (match < 0)
                    return false;

                int end = match + token.Length;
                bool leftBoundary = match == 0 || !char.IsLetterOrDigit(value[match - 1]);
                bool rightBoundary = end == value.Length || !char.IsLetterOrDigit(value[end]);
                if (leftBoundary && rightBoundary)
                    return true;

                start = match + 1;
            }

            return false;
        }

        private struct ItemClassification
        {
            public bool Aimed;
            public bool Melee;
            public bool Interactive;
            public ReticleShape Shape;
            public WeaponConfig WeaponConfig;
        }
    }
}
