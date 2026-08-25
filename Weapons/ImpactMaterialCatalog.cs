using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>What a creature is made of, for the purpose of drawing a hit on it (#119).</summary>
    internal enum ImpactMaterial
    {
        /// <summary>Unclassified. The load-bearing default: a creature nobody has judged draws the
        /// plain treatment, never the wrong one.</summary>
        Neutral = 0,

        /// <summary>Bleeds red (#120).</summary>
        Flesh,

        /// <summary>Bleeds a different colour (#120).</summary>
        Insect,

        /// <summary>Throws sparks and never bleeds (#121).</summary>
        Metal,

        /// <summary>Intangible. Draws nothing at all, on purpose.</summary>
        Ethereal,

        /// <summary>
        /// Physical, but neither bleeds nor sparks (#146). The maintainer's verdict for the Barber and the
        /// Dreadweaver: solid things that take a hit and produce no signature effect.
        ///
        /// <b>Deliberately not <see cref="Neutral"/> and not <see cref="Ethereal"/>.</b> Neutral
        /// means "nobody has judged this yet", so parking an authored refusal there would make a
        /// decision look like an omission to the next reader. Ethereal means intangible, which the
        /// Barber's clay visibly is not. This member draws the same thing both of those do today
        /// (nothing — see <c>WeaponImpactEffects.PlayCreatureImpact</c>), so it buys no visual
        /// difference; it buys the ability to tell an answered question from an unasked one, in
        /// code and in the log, where Inert reports <c>matchedOn=typeName</c> against Neutral's
        /// <c>matchedOn=default</c>.
        /// </summary>
        Inert,
    }

    /// <summary>
    /// Which impact material a creature is made of (#119) — the classification layer under creature
    /// sparks (#121) and creature blood (#120).
    ///
    /// <b>An explicit table with a safe default, not runtime inference.</b> Decided with the maintainer:
    /// every entry here is an auditable authored decision, and anything unlisted resolves to
    /// <see cref="ImpactMaterial.Neutral"/> — so a creature nobody has classified looks plain rather
    /// than wrong. Inferring from a renderer's materials or a name substring would get most things
    /// right and be silently, unfixably wrong about the rest.
    ///
    /// <b>Keyed on strings, because the types are not reachable from here.</b> The eleven custom
    /// creatures each ship their own plugin DLL (<c>EyeMonster.dll</c>,
    /// <c>Y4NGZScissorsCreature.dll</c>, ...) which neither this mod nor Company references, so
    /// <c>typeof()</c> is not an option for the half of the roster that most needed classifying.
    /// Two lookups, in this order:
    /// <list type="number">
    /// <item><c>enemyType.enemyName</c> — the authored display name, already used as an identity key
    /// in Company's progression code.</item>
    /// <item><c>GetType().Name</c> — the class name, set in code and stable across game updates.</item>
    /// </list>
    ///
    /// <b>Only enemyName strings that were actually read off the creature are listed.</b> The custom
    /// monsters' names came from their own bestiary entries ("Snipjack", "Hushdoll", "Warden",
    /// "Arthrapod", "Passenger"). Vanilla's <c>enemyName</c> values live on prefabs and nobody in
    /// this repo has dumped them, so no vanilla creature is keyed on one — they all resolve by class
    /// name, which IS known. Guessing a vanilla display name buys nothing (the class-name lookup
    /// already catches it) and risks matching the wrong creature, which is the one failure mode this
    /// table's whole design is trying to avoid. <see cref="LogClassification"/> reports what each
    /// creature actually resolved as, so the real strings can be read off a run the way
    /// <see cref="WeaponSurfaceClassifier.LogSurfaceTable"/> settled the surface tags.
    ///
    /// <b>No cache, for the same reason the surface classifier has none.</b> A lookup is two
    /// dictionary probes off a component reference the hit already carries.
    ///
    /// <b>The roster is a verdict, not an audit (#146, 2026-08-04).</b> #119 authored this table
    /// from an anatomy audit with no live verdict behind it. After the first in-game look at
    /// creature blood, the maintainer overruled thirteen of those entries: eight creatures moved to Insect
    /// because green is what actually read on dark interior metal, the Nutcracker and the Jester
    /// moved to Metal as wind-up constructs, and the Barber and Dreadweaver became
    /// <see cref="ImpactMaterial.Inert"/> — a fifth material added by that same verdict, meaning
    /// "physical, but neither bleeds nor sparks". Where an entry's plausibility and the maintainer's ruling
    /// disagree, the ruling is the one to keep: this table decides how a hit READS, not what a
    /// creature is made of.
    /// </summary>
    internal static class ImpactMaterialCatalog
    {
        /// <summary>
        /// The roster. Both key kinds share one table: an <c>enemyName</c> and a class name cannot
        /// collide meaningfully, and a single table keeps every classification visible in one place
        /// rather than split across two that could disagree.
        ///
        /// Ordinal, not ignore-case: these are authored identifiers, and an exact table that misses
        /// reports the miss through <see cref="LogClassification"/>, where a forgiving one would
        /// quietly absorb a typo.
        /// </summary>
        private static readonly Dictionary<string, ImpactMaterial> Table =
            new Dictionary<string, ImpactMaterial>(StringComparer.Ordinal)
            {
                // --- Flesh: bleeds red ---------------------------------------------------------
                // Custom (Y4NGZMonsters), by class name.
                { "BundyAIChainsaw", ImpactMaterial.Flesh },
                { "BundyAIBase", ImpactMaterial.Flesh },
                { "BlacksiteSoldierAI", ImpactMaterial.Flesh },
                { "CongregantAI", ImpactMaterial.Flesh },
                { "WhistleblowerEnemyAI", ImpactMaterial.Flesh },
                { "CookMonsterAI", ImpactMaterial.Flesh },
                { "StriderAI", ImpactMaterial.Flesh },
                // Modded. Shy Guy ships in AuroraBytes-Scopophobia, not vanilla — it is NOT
                // DressGirlAI, which is the Ghost Girl and stays Ethereal below. It resolved
                // matchedOn=default on 2026-08-03 because it had never been listed at all.
                { "ShyGuyAI", ImpactMaterial.Flesh },
                // Vanilla.
                { "CrawlerAI", ImpactMaterial.Flesh },
                { "BaboonBirdAI", ImpactMaterial.Flesh },
                { "BushWolfEnemy", ImpactMaterial.Flesh },
                { "CaveDwellerAI", ImpactMaterial.Flesh },
                { "GiantKiwiAI", ImpactMaterial.Flesh },
                { "PumaAI", ImpactMaterial.Flesh },

                // --- Insect: bleeds a different colour ------------------------------------------
                { "SpiderMonsterAI", ImpactMaterial.Insect },
                { "Arthrapod", ImpactMaterial.Insect },
                { "SandSpiderAI", ImpactMaterial.Insect },
                { "CentipedeAI", ImpactMaterial.Insect },
                { "HoarderBugAI", ImpactMaterial.Insect },
                { "ButlerBeesEnemyAI", ImpactMaterial.Insect },
                { "RedLocustBees", ImpactMaterial.Insect },
                { "DocileLocustBeesAI", ImpactMaterial.Insect },
                { "FlowerSnakeEnemy", ImpactMaterial.Insect },
                // Moved off Flesh by the maintainer's 2026-08-04 verdicts (#146). These are NOT an
                // entomological claim — #119 authored them as flesh from an anatomy audit and the
                // audit was overruled by how they should READ when shot. Green was the one colour
                // legible on dark interior metal in the 2026-08-03 run; red was drawn on two
                // creatures that night and went entirely unnoticed. Butler had never been listed.
                { "ForestGiantAI", ImpactMaterial.Insect },
                { "PufferAI", ImpactMaterial.Insect },
                { "FlowermanAI", ImpactMaterial.Insect },
                { "MouthDogAI", ImpactMaterial.Insect },
                { "MaskedPlayerEnemy", ImpactMaterial.Insect },
                { "EyeMonsterAI", ImpactMaterial.Insect },
                { "HarmonicAI", ImpactMaterial.Insect },
                { "ButlerEnemyAI", ImpactMaterial.Insect },
                // #151, 2026-08-04. Everything organic that was still drawing nothing. Green rather
                // than red for the same reason the #146 batch went green: red on dark interior
                // metal went unnoticed in game and green did not. Vanilla first.
                { "BlobAI", ImpactMaterial.Insect },          // Hygrodere
                { "DoublewingAI", ImpactMaterial.Insect },    // Manticoil
                { "SandWormAI", ImpactMaterial.Insect },      // Earth Leviathan
                { "StingrayAI", ImpactMaterial.Insect },
                { "CadaverBloomAI", ImpactMaterial.Insect },
                { "CadaverGrowthAI", ImpactMaterial.Insect },
                // Biodiversity (super_fucking_cool_and_badass_team-Biodiversity).
                { "CoilCrabAI", ImpactMaterial.Insect },
                { "VerminAI", ImpactMaterial.Insect },
                { "HoneyFeederAI", ImpactMaterial.Insect },
                { "MicBirdAI", ImpactMaterial.Insect },
                { "MurkydereAI", ImpactMaterial.Insect },
                { "OgopogoAI", ImpactMaterial.Insect },
                { "LeafyBoiAI", ImpactMaterial.Insect },

                // --- Metal: sparks, never blood -------------------------------------------------
                // The bestiary text is what settles these: Snipjack is "a slow-moving construct with
                // a clockwork wheel", Hushdoll "an unstable doll-shaped animatronic", Warden "a
                // floating television".
                { "ScissorsCreatureAI", ImpactMaterial.Metal },
                { "Snipjack", ImpactMaterial.Metal },
                { "CreepyDollAI", ImpactMaterial.Metal },
                { "Hushdoll", ImpactMaterial.Metal },
                { "SimonSaysAI", ImpactMaterial.Metal },
                { "FlyingTVAi", ImpactMaterial.Metal },
                { "Warden", ImpactMaterial.Metal },
                { "RadMechAI", ImpactMaterial.Metal },
                { "SpringManAI", ImpactMaterial.Metal },
                // #146. Both are wind-up constructs under the costume — the Nutcracker is a
                // clockwork soldier and the Jester a jack-in-the-box — so sparks, not blood.
                // Jester had never been listed.
                { "NutcrackerEnemyAI", ImpactMaterial.Metal },
                { "JesterAI", ImpactMaterial.Metal },
                // #151. zealsprince-Locker: a steel locker on legs.
                { "LockerAI", ImpactMaterial.Metal },

                // --- Ethereal: nothing at all ---------------------------------------------------
                // Passenger ignores walls; Seraphim is beam/energy; DressGirl is a ghost. A burst on
                // any of them would assert a physical surface that is not there.
                { "PoltergeistAI", ImpactMaterial.Ethereal },
                { "Passenger", ImpactMaterial.Ethereal },
                { "SeraphimEnemyAI", ImpactMaterial.Ethereal },
                { "DressGirlAI", ImpactMaterial.Ethereal },

                // --- Inert: solid, and draws nothing on purpose (#146) --------------------------
                // The maintainer's verdict, not an inference. Both were Flesh under #119's audit. See
                // ImpactMaterial.Inert for why these are not filed under Neutral or Ethereal.
                { "ClaySurgeonAI", ImpactMaterial.Inert },
                { "DreadweaverAI", ImpactMaterial.Inert },
                // #151. Biodiversity: a rock and a fungus. Alive enough to be an EnemyAI, not alive
                // enough to bleed — which is exactly the gap Inert was added to name.
                { "RockAI", ImpactMaterial.Inert },
                { "FungiAI", ImpactMaterial.Inert },
            };

        /// <summary>
        /// The material for a creature, or <see cref="ImpactMaterial.Neutral"/> if it is unlisted.
        /// </summary>
        internal static ImpactMaterial Resolve(EnemyAI enemy)
        {
            if (enemy == null)
                return ImpactMaterial.Neutral;

            string enemyName = enemy.enemyType != null ? enemy.enemyType.enemyName : null;
            if (!string.IsNullOrEmpty(enemyName) && Table.TryGetValue(enemyName, out ImpactMaterial byName))
            {
                LogClassification(enemyName, enemy, byName, "enemyName");
                return byName;
            }

            string typeName = enemy.GetType().Name;
            if (Table.TryGetValue(typeName, out ImpactMaterial byType))
            {
                LogClassification(enemyName, enemy, byType, "typeName");
                return byType;
            }

            LogClassification(enemyName, enemy, ImpactMaterial.Neutral, "default");
            return ImpactMaterial.Neutral;
        }

        /// <summary>
        /// The material for whatever a hit landed on.
        ///
        /// Takes the collider rather than the <see cref="EnemyAI"/> because that is what
        /// <see cref="WeaponHit"/> carries, and it must walk to the parent rather than read the
        /// collider's own GameObject: a creature hitbox under a <c>Rigidbody</c> reports the body's
        /// transform from a cast, not the collider's, so the two are not interchangeable.
        /// </summary>
        internal static ImpactMaterial ResolveFromCollider(Collider collider)
        {
            EnemyAI enemy = EnemyFor(collider);
            if (enemy != null)
                return Resolve(enemy);

            return IsMetalHazard(collider) ? ImpactMaterial.Metal : ImpactMaterial.Neutral;
        }

        /// <summary>
        /// The creature a collider belongs to, or null if it is not part of one.
        ///
        /// Split out of <see cref="ResolveFromCollider"/> because the blood path needs the creature
        /// ITSELF, not only its material: blood is rate limited per creature and coalesced per
        /// creature per shot, and both of those need an identity to key on (#120).
        ///
        /// <c>GetComponentInParent</c>, not <c>GetComponent</c>: a creature hitbox parented under a
        /// <c>Rigidbody</c> reports the body's transform from a cast while the hit's collider is the
        /// hitbox, so the two are not interchangeable.
        /// </summary>
        internal static EnemyAI EnemyFor(Collider collider)
        {
            if (collider == null)
                return null;

            EnemyAICollisionDetect detect = collider.GetComponentInParent<EnemyAICollisionDetect>();
            return detect != null ? detect.mainScript : null;
        }

        /// <summary>
        /// Turrets and landmines: metal, and the two members of the roster that are not
        /// <see cref="EnemyAI"/> at all.
        ///
        /// They never reach the enemy path — the enemy cast filters on
        /// <see cref="EnemyAICollisionDetect"/>, which neither carries — so a round striking one
        /// arrives as an ordinary WORLD hit and is routed by its collider's surface tag. Nobody has
        /// read those tags off a live turret; if they are untagged, the hit currently draws concrete
        /// dust off a steel casing. This is the override that makes the answer not depend on that.
        /// </summary>
        internal static bool IsMetalHazard(Collider collider)
        {
            if (collider == null)
                return false;

            return collider.GetComponentInParent<Turret>() != null
                || collider.GetComponentInParent<Landmine>() != null;
        }

        /// <summary>The insect green, before config. Authored, not measured: no arthropod in the
        /// game bleeds on screen today, so this is a starting position for a live verdict rather
        /// than a value derived from anything.</summary>
        internal static readonly Color DefaultInsectTint = new Color(0.32f, 0.44f, 0.06f, 1f);

        /// <summary>
        /// Per-material blood colours, overridable from config (bound in <c>Plugin.Awake</c>).
        ///
        /// <b>Flesh defaults to <see cref="Color.clear"/> and that is not "no blood".</b> Clear is
        /// the blood system's "draw the authored asset colour" sentinel. Human blood is already red
        /// in the bundle — the decal masks are greyscale and the material carries the hue — so
        /// tinting flesh red-on-red could only flatten the authored variation, and it would do it to
        /// the one path that already has an in-game verdict behind it. Insect is the species that
        /// actually needs a colour it was not authored with, so it is the only one that pays.
        /// </summary>
        internal static Color FleshTint = Color.clear;

        /// <summary>See <see cref="FleshTint"/>. Config-overridable; an empty config value keeps
        /// <see cref="DefaultInsectTint"/>.</summary>
        internal static Color InsectTint = DefaultInsectTint;

        /// <summary>
        /// Whether a material bleeds at all (#120) — the guard that keeps blood off a robot.
        ///
        /// <b>This, not <see cref="BloodTint"/>, is the predicate to branch on.</b> A tint of
        /// <see cref="Color.clear"/> is ambiguous by design: it means "draw the authored colour" for
        /// something that bleeds and "nothing to draw" for something that does not, and only this
        /// method can tell those two apart. A caller that reads the tint and infers permission from
        /// it would bleed a Coilhead the moment flesh stopped carrying an explicit colour.
        /// </summary>
        internal static bool Bleeds(ImpactMaterial material)
        {
            return material == ImpactMaterial.Flesh || material == ImpactMaterial.Insect;
        }

        /// <summary>
        /// The colour a material bleeds (#120), or <see cref="Color.clear"/> for the bundle's
        /// authored colour. Read <see cref="Bleeds"/> first — see why there.
        ///
        /// Metal, Ethereal and Neutral fall to clear along with flesh, which is safe precisely
        /// because clear is never an instruction to draw: on a material that does not bleed nothing
        /// asks for a colour in the first place.
        /// </summary>
        internal static Color BloodTint(ImpactMaterial material)
        {
            switch (material)
            {
                case ImpactMaterial.Flesh:
                    return FleshTint;
                case ImpactMaterial.Insect:
                    return InsectTint;
                default:
                    return Color.clear;
            }
        }

        /// <summary>
        /// Report how one creature classified, once per creature per session.
        ///
        /// Same job as <see cref="WeaponSurfaceClassifier.LogSurfaceTable"/>, and filed under the
        /// same lesson: the surface families spent a session drawing the wrong material because the
        /// authored tag strings had never been read off a running game. This table has the same
        /// exposure — a creature whose <c>enemyName</c> and class name are both absent resolves to
        /// Neutral and draws nothing, which is indistinguishable from the effect being broken. The
        /// log line separates those two, and it names the exact string to add to the table.
        ///
        /// Keyed per creature rather than once overall, so one landing enumerates everything shot.
        /// </summary>
        private static void LogClassification(
            string enemyName, EnemyAI enemy, ImpactMaterial material, string matchedOn)
        {
            string typeName = enemy.GetType().Name;
            if (!WeaponVfxDiagnostics.Once("impact.creature." + typeName))
                return;

            WeaponVfxDiagnostics.Emit(
                $"Creature impact material (#119). enemyName='{enemyName ?? "<null>"}' " +
                $"type='{typeName}' material={material} matchedOn={matchedOn}.");
        }
    }
}
