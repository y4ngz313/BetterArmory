using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Which authored point on a weapon a consumer wants. One shared hit list so muzzle flash, barrel
    /// smoke, shell ejection and the third-person Hold calibration all name the same things.
    /// </summary>
    internal enum WeaponLandmarkKind
    {
        /// <summary>Bore exit. Muzzle flash and barrel smoke parent here; tracers start here.</summary>
        Muzzle,
        /// <summary>Centre of the ejection-port opening. Spent cases spawn here.</summary>
        EjectionPort,
        /// <summary>Sight line / ADS reference, at sight height above the bore.</summary>
        AimPoint,
        /// <summary>Where the dominant palm meets the weapon.</summary>
        DominantGrip,
        /// <summary>Where the support hand contacts the weapon. Not every weapon has one.</summary>
        SupportGrip,
    }

    /// <summary>
    /// Where a weapon's muzzle, ejection port, sights and grips are, as authored data.
    ///
    /// EVERY VALUE IS IN THE WEAPON'S OWN LOCAL SPACE, in the model's authored units, using the
    /// convention <b>+Z forward (out of the muzzle), +Y up, +X to the shooter's right</b>. Positions
    /// are metres from the weapon root; directions are unit vectors. Because the values are local,
    /// the same table serves the world model and the first-person prop — the resolver pushes them
    /// through whichever transform is currently hosting the visual, so scale and mounting offsets
    /// are picked up automatically instead of being baked into the numbers.
    ///
    /// This replaces guessing from renderer bounds. The first weapon generation had no landmarks at
    /// all: <see cref="WeaponVisuals"/> fits its props by matching bounding-box longest axes, which
    /// is why it can express "how big" but never "where the muzzle is".
    /// </summary>
    internal sealed class WeaponLandmarks
    {
        /// <summary>Matches <see cref="WeaponConfig.Id"/>.</summary>
        public string ConfigId;

        // --- Visual root placement, relative to the networked item root. ---
        /// <summary>Local offset of the visual model beneath the item root. The item root itself is
        /// the networked object and must never be moved to place a model.</summary>
        public Vector3 VisualLocalPosition = Vector3.zero;
        public Vector3 VisualLocalEuler = Vector3.zero;
        public float VisualLocalScale = 1f;

        // --- Bore. ---
        public Vector3 MuzzlePosition = Vector3.zero;
        public Vector3 MuzzleForward = Vector3.forward;

        // --- Ejection port. ---
        public Vector3 EjectionPortPosition = Vector3.zero;
        /// <summary>Outward surface normal of the port — where the opening faces. Distinct from
        /// <see cref="EjectionVelocityDirection"/>, which is where brass is actually thrown.</summary>
        public Vector3 EjectionPortNormal = Vector3.right;
        /// <summary>Initial direction spent cases travel. A tuning value, not a geometric one.</summary>
        public Vector3 EjectionVelocityDirection = Vector3.right;
        /// <summary>Size of the port opening: X = along the bore, Y = vertical. Lets a shell effect
        /// scatter its spawn point across the real opening instead of a single dot.</summary>
        public Vector2 EjectionPortSize = Vector2.zero;

        // --- Sights. ---
        public Vector3 AimPointPosition = Vector3.zero;
        public bool HasAimPoint;

        // --- Grips. ---
        /// <summary>Where the dominant palm sits on the weapon.</summary>
        public Vector3 DominantGripPosition = Vector3.zero;
        /// <summary>Unit vector pointing DOWN the grip, from the web of the hand toward the butt.
        /// Stored as an axis rather than an Euler because it is measured from the backstrap line and
        /// survives a re-author of the model; a full hand pose does not.</summary>
        public Vector3 DominantGripAxis = Vector3.down;
        /// <summary>Angle of <see cref="DominantGripAxis"/> off straight-down, degrees. Recorded so a
        /// mis-scaled or re-exported model is caught by a value that should not move.</summary>
        public float DominantGripRakeDegrees;

        public bool HasSupportGrip;
        public Vector3 SupportGripPosition = Vector3.zero;

        /// <summary>Shortest grip-to-grip span <see cref="WeaponThirdPersonVisualCarrier"/> will
        /// calibrate on, metres.
        ///
        /// The 0.12 m default is a LONG-GUN guard and it is correct as one: on a rifle the carrier
        /// derives BOTH the orientation and the SCALE of the world model from this span, and a
        /// mis-mounted or bounds-derived seat that lands short would silently inflate the weapon
        /// toward the scale clamp. It is wrong as a universal. The X18's two hands are stacked on
        /// one grip and span 4.6 cm; under the default the carrier declined forever, which is why
        /// that weapon shipped <c>HasSupportGrip = false</c> and its world pistol was never placed
        /// by a grip solve at all — measured as the live third-person failure on 2026-08-06 (#135).
        ///
        /// Lowering the guard is only safe together with <see cref="UsesFixedVisualScale"/>: the
        /// span may size a weapon or merely orient it, and on a short baseline only the second is
        /// trustworthy.</summary>
        public float MinimumGripSeparation = 0.12f;

        /// <summary>Ship the world visual at <see cref="FixedVisualScale"/> instead of solving the
        /// scale from the grip span.
        ///
        /// On a 4.6 cm baseline, 5 mm of palm-seat error is 11 % of the X18's length — the scale
        /// solve is noise long before the clamp would catch it. The pistol's authored size is
        /// already correct for the world, so there is nothing for the solve to contribute and the
        /// span is used for ORIENTATION only.</summary>
        public bool UsesFixedVisualScale;
        public float FixedVisualScale = 1f;

        /// <summary>Which hand the world visual is anchored to once calibrated.
        ///
        /// The carrier caches the model relative to ONE hand and rides it thereafter, so this must
        /// be the hand the weapon never leaves. On the Kar98K that is <c>hand.L</c> — the support
        /// hand carries the rifle while the right works the bolt. On a magazine-fed weapon it is
        /// the reverse: the DOMINANT hand holds the grip throughout while the support hand leaves
        /// to fetch the magazine, and anchoring to the support hand would send the weapon on the
        /// magazine trip. Default false preserves the Kar98K's behaviour exactly.</summary>
        public bool DominantHandCarries;

        /// <summary>Seat the third-person world visual on the dominant hand alone (#675).
        ///
        /// The two-hand solve in <see cref="WeaponThirdPersonVisualCarrier"/> lays the model's grip
        /// line on the palm-to-palm line, so it needs the support palm on the weapon. A one-handed
        /// weapon whose left hand hangs empty (the crowbar) has no such line. With this set the
        /// carrier takes the rotation from hand.R itself, <c>hand.R.rotation *
        /// OneHandAnchorRotation</c>, and puts <see cref="DominantGripPosition"/> (the right palm
        /// seat, as on every row) on hand.R's palm seat at <see cref="FixedVisualScale"/>: there is
        /// no span to solve a scale from, so a row that sets this also sets
        /// <see cref="UsesFixedVisualScale"/>. <see cref="ThirdPersonOffsetPosition"/> and
        /// <see cref="ThirdPersonOffsetEuler"/> are not applied on this path. Default false keeps
        /// every two-hand row's solve exactly as it was.</summary>
        public bool OneHandedCarry;
        /// <summary>The weapon's rotation in hand.R's frame in a one-hand carry, calibrated by the
        /// weapon's third-person contact probe on its Hold.</summary>
        public Quaternion OneHandAnchorRotation = Quaternion.identity;
        /// <summary>Cancel the turn vanilla head tracking gives spine.003 on the third-person arms
        /// while this weapon is carried (<c>WeaponThirdPersonLookCorrection</c>), so the carry keeps
        /// its level-look pose at any look pitch. Default false leaves a row on the vanilla look.</summary>
        public bool CancelsSpineLook;

        /// <summary>True when the carrier can seat the world visual: both palms on the weapon, or a
        /// one-hand carry at a fixed visual scale (it has no span to size the model from), and a
        /// named visual root to move.</summary>
        internal bool CanSeatThirdPersonCarrier =>
            (HasSupportGrip || (OneHandedCarry && UsesFixedVisualScale)) &&
            !string.IsNullOrWhiteSpace(VisualRootName);

        /// <summary>Post-solve correction to the third-person world visual (#474), in this row's
        /// landmark frame and units: a translation of the model that is scaled with the visual like
        /// every grip above, and a rotation about <see cref="DominantGripPosition"/>.
        /// <see cref="WeaponThirdPersonVisualCarrier"/> applies it after the solve has pinned the
        /// dominant palm seat and before it caches the pose against the carrier hand, so it rides
        /// that hand for the whole session. Zero on every row that does not declare one.
        ///
        /// It is expressed in the landmark frame rather than in carrier-hand space because that is
        /// the only frame the solve residual can be derived in offline: the solve aligns the model's
        /// grip line with the palm-seat line, so the support residual always lies along
        /// <c>SupportGripPosition - DominantGripPosition</c> in this frame, with length
        /// <c>handSpan - modelSpan * scale</c>. Its direction in hand space depends on the live hand
        /// bone and is not knowable until the session runs. The calibration line logs the residual
        /// in this frame so a retune copies it straight across — exactly only while
        /// <see cref="ThirdPersonOffsetEuler"/> is zero, because the translation is applied in the
        /// rotated frame.
        ///
        /// A rigid offset only MOVES the solve residual between the hands; it cannot shrink it. The
        /// model's two grips are a fixed distance apart, so the dominant and support residuals always
        /// sum to at least the solve residual. Reducing the total needs a different scale or a
        /// different pose.</summary>
        public Vector3 ThirdPersonOffsetPosition = Vector3.zero;
        public Vector3 ThirdPersonOffsetEuler = Vector3.zero;

        /// <summary>Where the trigger face is. Drives finger placement on a posed hand.</summary>
        public Vector3 TriggerFacePosition = Vector3.zero;
        public bool HasTriggerFace;

        // --- Prop animation. ---
        /// <summary>Name of the child that <see cref="WeaponVisuals"/> mounts the model under. This is
        /// the transform whose local frame the values above are expressed in, and naming it is what
        /// keeps the contract honest: without it the host has to be inferred from the mesh node's
        /// parent, which quietly resolves to the wrong frame if a bundled prop nests differently.</summary>
        public string VisualRootName;

        /// <summary>Child object name of the animated prop root, relative to the visual root.</summary>
        public string PropAnimationRoot;
        /// <summary>Child object name holding the renderer.</summary>
        public string PropMeshNode;
        /// <summary>Named moving parts the prop clips drive, as child names under
        /// <see cref="PropAnimationRoot"/>.</summary>
        public string[] ArticulatedDescendants = Array.Empty<string>();

        /// <summary>Prop children to keep hidden while a third-person presentation owns the body,
        /// as child names under <see cref="PropAnimationRoot"/>.
        ///
        /// These are parts whose authored motion only reads correctly next to the authored hand.
        /// A third-person body reaches its own way — see
        /// <c>Y4NGZKar98KThirdPersonBuilder.ReloadPositionTransfer</c> — so a part animated at full
        /// magnitude in weapon space separates from the hand that is supposed to be carrying it and
        /// floats. Hiding it is not a cosmetic preference: a detached object reads as a bug, and a
        /// missing one reads as a camera angle.
        ///
        /// The parts are bones of a single skinned mesh, so they cannot be hidden by disabling a
        /// renderer; the pack's own <c>FPSBoneVisibility</c> zeroes their scale and the prop clips
        /// carry the same trick as <c>m_LocalScale</c> curves. Suppression therefore has to be
        /// re-applied after the Animator writes, which is why it lives in
        /// <see cref="WeaponThirdPersonVisualCarrier"/>'s LateUpdate rather than in a one-shot.</summary>
        public string[] ThirdPersonHiddenDescendants = Array.Empty<string>();

        /// <summary>Local-space extents of the model, for sanity-checking a loaded prop against the
        /// geometry these landmarks were measured on. A model that does not match this box will put
        /// every landmark in the wrong place, silently.</summary>
        public Bounds ModelBounds;

        internal Vector3 PositionFor(WeaponLandmarkKind kind)
        {
            switch (kind)
            {
                case WeaponLandmarkKind.Muzzle: return MuzzlePosition;
                case WeaponLandmarkKind.EjectionPort: return EjectionPortPosition;
                case WeaponLandmarkKind.AimPoint: return AimPointPosition;
                case WeaponLandmarkKind.DominantGrip: return DominantGripPosition;
                case WeaponLandmarkKind.SupportGrip: return SupportGripPosition;
                default: return Vector3.zero;
            }
        }

        internal bool Has(WeaponLandmarkKind kind)
        {
            switch (kind)
            {
                case WeaponLandmarkKind.AimPoint: return HasAimPoint;
                case WeaponLandmarkKind.SupportGrip: return HasSupportGrip;
                default: return true;
            }
        }
    }

    /// <summary>
    /// Per-weapon landmark data. Values here are measured against the actual source geometry in the
    /// Unity authoring project, not fitted at runtime — see each entry for how it was obtained.
    /// </summary>
    internal static class WeaponLandmarkCatalog
    {
        // M1911 entry removed 2026-07-29 with the weapon's scrap (glove-geometry verdict; Heavy
        // Pistol precedent). Its measured values — muzzle (0,0,0.13152), ejection port, grip,
        // trigger face, bounds 3.614 x 13.847 x 22.662 cm — remain recorded in
        // docs/weapons/README.md and in git history; no suite references the code entry.

        internal const string MX16A4Id = "mx16a4";
        internal const string HeavyShotgunId = "heavy_shotgun";

        /// <summary>
        /// Heavy Shotgun, measured 2026-08-05 from the shipped
        /// <c>WeaponAssets/heavy_shotgun.mesh</c>. The mesh is the same combined geometry the
        /// accepted clone mounted; moving it under the native visual root therefore changes no
        /// authored asset and no first/third-person animation bundle.
        ///
        /// The raw mesh frame is +Z forward. The muzzle centre is the centre of the 81 vertices on
        /// the farthest 1 mm cap (x=0, y=0.098780, z=0.827574), rather than the model-bounds centre.
        /// The dominant seat and orientation come from the 180-frame <c>arms@shotgun.fbx</c>
        /// measurement already used by <see cref="WeaponVisuals"/>. VisualLocal* is that accepted
        /// inverse-grip mount on a unit native root; VisualLocalScale makes the gun 1.168 m long in
        /// world space (0.885112 m x 1.3195), the length the third-person carrier also gives it.
        /// </summary>
        internal static readonly WeaponLandmarks HeavyShotgun = new WeaponLandmarks
        {
            ConfigId = HeavyShotgunId,

            // Accepted clone grip mount, now authored on the native visual root. The existing
            // Heavy Shotgun Visual Pos/Rot/Scale config remains a delta on top of these values.
            VisualLocalPosition = new Vector3(-0.004141f, 0.022855f, -0.146531f),
            VisualLocalEuler = new Vector3(12.888f, 179.373f, 302.417f),
            VisualLocalScale = 1.3195f,

            MuzzlePosition = new Vector3(0f, 0.098780f, 0.827574f),
            MuzzleForward = Vector3.forward,

            // No ejection effect consumes a port yet (#87); do not invent a point from bounds.
            HasAimPoint = false,

            // BOTH SEATS ARE DERIVED by `Y4NGZHeavyShotgunThirdPersonContactProbe.DeriveLandmarkSeats`
            // on this weapon's own `arms@shotgun` take at its base pose, in the `shotgun` node's
            // frame — which is the same frame as the shipped mesh's and is PROVEN so in the same
            // pass. The support seat is re-seated for the third-person carry span (below).
            //
            // The previous value, (0.0279, -0.0221, -0.0887), was `R_wrist`. A wrist is not a palm
            // seat, and the carrier consumes a palm seat:
            // `visualPosition = dominantSeat - rotation * (DominantGripPosition * scale)`, where
            // `dominantSeat` is `ComputePalmSeat(hand.R)`. Nothing had ever caught it because
            // `HasSupportGrip = false` meant the carrier declined on this weapon every time it was
            // asked — for a year of third-person sessions the world shotgun was never placed by a
            // grip solve at all. The old value is re-derived in the same pass as the check that the
            // frame, the take and the reference time are right: it comes back at
            // (0.027898, -0.022157, -0.088711), 0.06 mm off, and then the palm rule is applied.
            DominantGripPosition = new Vector3(0.009498f, -0.032823f, -0.053388f),

            // Support/left palm seat, ON THE PUMP — this weapon's support anchor is a moving part
            // and it is the only one in the set whose first-person profile names it
            // (`LeftHandAnchorChildName = "pump"`). The landmark is still a static point, read at
            // the take's base pose. The carrier offsets the stock grip onto the moving
            // fore-end after calibration and follows the action layer during the stroke.
            //
            // The raw palm rule's (-0.016201, 0.024059, 0.379926), slid 8.26 cm BACK along the
            // pump and pulled to the dominant seat's 0.69 cm standoff (0.71 cm), so the model span
            // 0.35620 m times the fixed scale 1.3195 equals the third-person carry's palm span,
            // 0.47 m. The carry holds the pump shorter than the first-person hold (0.5922 m): the
            // left arm then reaches with the gun carried forward, in front of the chest. z = 0.2960
            // is inside the pump (0.1385 .. 0.6269), behind its wide forend (z 0.322 and up).
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.013414f, 0.032579f, 0.296001f),

            // A pump gun's right hand never leaves the grip; the LEFT hand works the pump and feeds
            // shells. Anchoring to hand.L would send the shotgun on the pump stroke.
            DominantHandCarries = true,

            // The span ORIENTS this weapon and must not SIZE it (§4.6.1, the X18 rule reached from
            // the other direction). The model is 0.885112 m long in this frame and ships at
            // VisualLocalScale 1.3195, i.e. 1.168 m; the span solve's 0.78-1.22 clamp cannot reach
            // that scale. Declaring the size is what lets the support grip above sit on the pump at
            // the carry's palm span.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1.3195f,

            HasTriggerFace = false,

            VisualRootName = WeaponVisuals.VisualChildName,
            PropMeshNode = "heavy_shotgun",

            // Binary mesh vertex bounds:
            // min=(-0.030977,-0.083639,-0.057538)
            // max=( 0.032242, 0.142540, 0.827574)
            ModelBounds = new Bounds(
                new Vector3(0.000632f, 0.029451f, 0.385018f),
                new Vector3(0.063219f, 0.226180f, 0.885112f)),
        };

        internal const string Kar98KId = "kar98k";
        internal const string X18Id = "x18";
        internal const string Rpg7Id = "rpg7";
        internal const string ChainsawId = "chainsaw";
        internal const string FireAxeId = "fireaxe";
        internal const string ExtinguisherId = "extinguisher";
        internal const string CrowbarId = "crowbar";
        internal const string MacheteId = "machete";
        internal const string GrenadeLauncherId = "grenade_launcher";
        internal const string NetGunId = "net_gun";
        internal const string RiotShieldId = "riot_shield";

        /// <summary>
        /// MX16A4. MEASURED 2026-07-29 against
        /// <c>Assets/KINEMATION/FPSAnimationPack/Animations/MX16A4/Weapon/MX16A4.prefab</c> in
        /// the weapon authoring Unity project — vertex measurement in the PREFAB ROOT frame,
        /// never inferred from the nesting rotation (the inner node carries 270 deg about X). The
        /// prefab-root frame IS the landmark frame: longest axis z (1.023 m, rifle-class), muzzle
        /// extent on +z. Sources: <c>weapon-frame-measurement.md</c>
        /// and <c>grip-submesh-measurement.md</c>. These values MUST agree with the measured
        /// constants in <c>Y4NGZMX16A4SourcePrefabBuilder</c>.
        /// </summary>
        internal static readonly WeaponLandmarks MX16A4 = new WeaponLandmarks
        {
            ConfigId = MX16A4Id,

            // Bore. Muzzle extent measured at +z 0.5963 on the root-local vertex bounds; the frame
            // was verified by that extent lying on +z (aim-point sign +z).
            MuzzlePosition = new Vector3(0f, 0f, 0.5963f),
            MuzzleForward = new Vector3(0f, 0f, 1f),

            // Ejection port: NOT YET DETERMINED — not measured this pass. Nothing consumes it yet
            // (shell ejection is issue #87); measure from the DustCover/port geometry before
            // wiring brass. Left at the type's inert defaults on purpose — do not fill with a
            // guess.

            // Sights: NOT YET DETERMINED. The pack's settings carry only an aimPointOffset
            // (0, 0, -0.1); no AimPoint child was measured on the weapon prefab this pass.
            HasAimPoint = false,

            // Grip. The pistol-grip submesh (material 'polymer_grip') bounds are
            // min=(-0.0159,-0.1455,-0.1616) max=(0.0159,-0.0866,-0.1076); the palm-web seat point
            // is the TOP-REAR of that region and the rake is the top->bottom line of the grip.
            // These are the same numbers Y4NGZMX16A4SourcePrefabBuilder seats the bake with.
            DominantGripPosition = new Vector3(0f, -0.095f, -0.125f),
            DominantGripAxis = new Vector3(0f, -0.760f, -0.650f),
            DominantGripRakeDegrees = 40.5f,

            // Support/left palm seat on the handguard. MEASURED 2026-08-06 for the third-person
            // body (#177) by `Y4NGZMX16A4ThirdPersonContactProbe.DeriveLandmarkSeats`, and consumed
            // by WeaponThirdPersonVisualCarrier alone — the FP profile leaves LeftHandAnchorChildName
            // null, so the authored first-person clip still owns the left arm and is untouched.
            //
            // THE MOUNT IS THE WHOLE STORY OF THIS LINE. Two earlier values were filed here and both
            // were wrong:
            //
            //   2026-07-31: (-0.023612, -0.058590, 0.183564), cited to A_FP_Kar98K_Pose. That is the
            //   KAR98K's seat and has been moved to the Kar98K entry. The tell was in its own
            //   comment — the 39.4 cm span and 40.0 cm authored hand separation are Kar98K figures.
            //
            //   2026-08-01: (-0.035743, -0.050783, 0.131419), correctly derived from this weapon's
            //   own A_FP_MX16A4_Pose but with the prefab mounted on ik_hand_gun at Rx(90), the
            //   convention that is right for the Kar98K. It spans 0.263 m against this rifle's
            //   0.337 m authored hand separation, so it was rejected as inconsistent with the
            //   bounds-derived DominantGripPosition above, and HasSupportGrip stayed false.
            //
            // The 2026-08-06 derivation instead mounts the weapon exactly as this rifle's own
            // accepted FP source prefab does (Y4NGZMX16A4SourcePrefabBuilder's palm-seat arithmetic:
            // bore = -ik_hand_gun.up, up = +ik_hand_gun.forward, weapon positioned so DominantGrip
            // lands on the right palm seat). Two checks make it trustworthy, both printed with it:
            //
            //   - it reproduces the DominantGripPosition above to 0.0000 mm, because it IS the seat
            //     arithmetic that value was authored with — so the pair is consistent after all, and
            //     the 2026-08-01 "adopt both from the pose or neither" objection was really an
            //     objection to the wrong mount;
            //   - the resulting span is 0.33319 m against the 0.33721 m authored hand separation —
            //     agreement to 1.2%, not the 22% shortfall the Rx(90) mount produced.
            //
            // Shipped pulled 0.26 cm along the local surface normal so its standoff (1.21 cm) equals
            // the dominant seat's exactly: a palm seat is a hand POSITION, not a point on the weapon,
            // so the raw seat carries the source rig's palm standoff onto Lethal Company's larger
            // hand. Offline, the carrier then solves scale 0.9997 unclamped for a 1.0228 m rifle with
            // bore yaw, bore pitch and roll all 0.00 deg.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.032779f, -0.042416f, 0.202373f),

            // hand.R carries this rifle throughout — the MX16A4's own validation document names it
            // as the static carrier and the left hand as the one that fetches the magazine — but
            // the carrier had no way to say so and anchored to hand.L unconditionally, which would
            // have sent the rifle on the magazine trip during a reload. Found while adding the
            // field for the X18 (#135); the Kar98K keeps the hand.L default it was written for.
            DominantHandCarries = true,

            // Trigger face: NOT YET DETERMINED — not measured this pass; nothing consumes it.
            HasTriggerFace = false,

            // Must match the child name NativeWeaponRegistry.BuildVisual creates, the same way the
            // first generation names Y4NGZ_HeavyShotgunVisual / Y4NGZ_RevolverVisual.
            VisualRootName = "Y4NGZ_MX16A4Visual",
            PropAnimationRoot = "Root",
            PropMeshNode = "M16A4",
            // The prop clips (A_W_MX16A4_*) drive these by name; measured off the FBX node set.
            // Cartridge is nested under Mag (Root/Mag/Cartridge) and resolves through Mag.
            ArticulatedDescendants = new[]
            {
                "Bolt", "BoltRelease", "ChargingHandle", "DustCover",
                "FireSelector", "Mag", "MagRelease", "Trigger",
            },

            // Root-local vertex bounds: min=(-0.0308,-0.1998,-0.4268) max=(0.0324,0.0565,0.5963).
            // 6.3 cm wide x 25.6 cm tall x 102.3 cm long — rifle-class.
            ModelBounds = new Bounds(
                new Vector3(0.0008f, -0.0716f, 0.0848f),
                new Vector3(0.0632f, 0.2562f, 1.0230f)),
        };

        /// <summary>
        /// Kar98K, measured 2026-07-30 from the FPSAnimationPack prefab in its root frame.
        /// Longest axis and muzzle are +Z; the dominant seat reconstructs the exact authored
        /// SK_Arms_Mono mount with the pipeline's anatomical palm rule.
        /// </summary>
        internal static readonly WeaponLandmarks Kar98K = new WeaponLandmarks
        {
            ConfigId = Kar98KId,
            MuzzlePosition = new Vector3(0f, 0f, 0.712691f),
            MuzzleForward = Vector3.forward,
            AimPointPosition = new Vector3(0f, 0.0249f, 0.2359f),
            HasAimPoint = true,
            DominantGripPosition = new Vector3(0.023005f, -0.060203f, -0.207579f),
            DominantGripAxis = new Vector3(-0.083457f, 0.038273f, -0.995776f),
            DominantGripRakeDegrees = 87.8f,

            // Support/left palm seat on the fore-end. Measured 2026-07-31 from
            // A_FP_Kar98K_Pose; it was filed against the MX16A4 entry by mistake and moved here
            // 2026-08-01 after being re-derived from scratch. The re-derivation samples
            // A_FP_Kar98K_Pose on SK_Arms_Mono with Kar98k.prefab parented to ik_hand_gun at
            // Rx(90) — the rotation that aligns the prefab's inner node, which carries 270 deg
            // about X, with the bone — and applies the same anatomical palm rule
            // WeaponThirdPersonVisualCarrier.ComputePalmSeat uses at runtime. That run reproduces
            // DominantGripPosition above to 1e-6 m, which is what makes this line trustworthy:
            // the same pass that produced it also reproduced a value measured independently a day
            // earlier. Mount the weapon at identity on ik_hand_gun instead and every seat comes
            // out rotated 270 deg about X, on the same axis the MX16A4 comment warns about.
            //
            // The RAW measured seat is (-0.023612, -0.058590, 0.183564). It ships pulled 1.31 cm
            // along the fore-end's surface normal (0.621327, 0.782539, -0.039831), and the reason
            // is the one thing a source-rig measurement cannot carry across: standoff.
            //
            // A palm seat is a HAND position, not a point on the weapon. The raw support seat sits
            // 2.18 cm off the fore-end because that is how far the SOURCE rig's left palm sat from
            // the wood. The carrier reproduces that standoff on Lethal Company's hand, which is
            // larger, so the gap reads as a hand hovering beside the rifle. REJECTED IN GAME
            // 2026-08-01: "one improvement would be for the left hand/arm to better grip the
            // weapon", with the rifle otherwise correct.
            //
            // The dominant seat is the calibration, because it is the one the same screenshot
            // shows reading correctly: it sits 0.87 cm off the surface and the right hand looks
            // like it is holding the rifle. Matching the support standoff to it is therefore not
            // a guess — it is the one number in this weapon with an in-game verdict attached.
            // Measured against the TP body posed by Y4NGZ_TP_Kar98K_Hold with the rig evaluated:
            //
            //                       raw seat -> matched standoff
            //   left palm to wood    2.12 cm -> 0.85 cm   (right palm: 0.85 cm, unchanged)
            //   left wrist to wood   4.10 cm -> 3.09 cm   (right wrist: 0.12 -> 0.09 cm)
            //   sights off world up  2.87 deg -> 1.37 deg
            //   solved scale          0.9722 -> 0.9752, still unclamped
            //
            // Grip-to-grip span 0.39391 -> 0.39269 m; the grip axis turns 1.90 deg. The TP body's
            // palm-seat span is 0.38296 m — note this is the SEAT span, not the 0.3953 m IK-TARGET
            // span quoted in the validation doc.
            //
            // The authored left hand is an open cradle. SupportFingerPose curls the
            // stock glove after seating, so this landmark can stay at the palm.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.015454f, -0.048316f, 0.183041f),

            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_Kar98KVisual",
            PropAnimationRoot = "Root",
            PropMeshNode = "Kar98K",
            ArticulatedDescendants = new[]
            {
                "StaticBolt", "Bolt", "Trigger", "Cartridge", "Clip",
                "CartridgeClip0", "CartridgeClip1", "CartridgeClip2",
                "CartridgeClip3", "CartridgeClip4",
            },

            // The charger assembly: 'Clip' is the five-round stripper clip (CartridgeClip0..4 are
            // its children and go with it) and 'Cartridge' is the single loose round the top-up
            // reload uses. REJECTED IN GAME 2026-08-01: "in third person there are floating
            // cartridges that appear when the player is reloading", with the reload otherwise
            // accepted.
            //
            // They are not misplaced — they are exactly where the authored reload puts them, in
            // weapon space, at full magnitude. The third-person body is the thing that moved: its
            // right hand replays the authored excursion at ReloadPositionTransfer = 0.56, so a
            // hand whose authored reach is 0.3815 m travels about 0.21 m while the charger travels
            // the whole way. The ~17 cm that opens up between them is the float.
            //
            // Hiding is the honest fix at this layer. Scaling the charger's motion to 0.56 to match
            // would leave it short of the receiver it has to end up inside, and raising the
            // transfer to 1.0 would re-open an animation Lawson has already accepted.
            ThirdPersonHiddenDescendants = new[] { "Clip", "Cartridge" },

            ModelBounds = new Bounds(
                new Vector3(0.007754f, 0.000956f, 0.149525f),
                new Vector3(0.061328f, 0.348722f, 1.126332f)),
        };

        /// <summary>
        /// X18, independently measured 2026-08-01 from X18.prefab and A_FP_X18_Pose in the
        /// prefab-root frame. The source builder reconstructs the authored mount with 0.000 mm
        /// grip-seat error and 0.000 degree bore error; these values must remain paired with it.
        /// </summary>
        internal static readonly WeaponLandmarks X18 = new WeaponLandmarks
        {
            ConfigId = X18Id,
            MuzzlePosition = new Vector3(0f, 0f, 0.115489f),
            MuzzleForward = Vector3.forward,

            // Pack-authored AimPoint child on X18.prefab.
            AimPointPosition = new Vector3(0f, 0.014500f, -0.063500f),
            HasAimPoint = true,

            // Anatomical palm seat re-derived from A_FP_X18_Pose, using the same 40 mm
            // along-fingers / -10 mm into-palm construction as the Kar98K builder.
            DominantGripPosition = new Vector3(0.018037f, -0.083691f, -0.102224f),
            DominantGripAxis = new Vector3(-0.922880f, -0.348589f, 0.163643f),
            DominantGripRakeDegrees = 69.6f,

            // X18 is a real stacked two-hand FP grip (hand-bone span 0.066268 m). The support palm
            // seat below was re-derived 2026-08-06 by
            // Y4NGZX18ThirdPersonContactProbe.DeriveLandmarkSeats from this weapon's OWN accepted
            // first-person mount, and it reproduced the shipped DominantGripPosition to 0.0000 mm
            // in the same pass — the check that makes it trustworthy (pipeline §4.6.1). It is the
            // same value that was measured on 2026-08-01 and then declined.
            //
            // It was declined because its 0.046452 m span is under the long-gun carrier's 0.12 m
            // minimum, and the comment that stood here said "a later pistol-specific TP solution
            // must use the measured seat without weakening the rifle guard". That is what
            // MinimumGripSeparation and UsesFixedVisualScale are: the guard is now per-weapon, and
            // the reason it exists — protecting the SCALE solve on a short baseline — is answered
            // by removing the scale solve from this weapon rather than by trusting it. The rifles
            // keep the 0.12 m default untouched.
            //
            // Until 2026-08-06 this false was the measured cause of the X18's live third-person
            // failure: WeaponThirdPersonVisualCarrier.Attach early-returns on it, so the world
            // pistol was never placed by a grip solve and rode the ordinary held-item hierarchy
            // while the body played third-person arms. Same defect class as the Kar98K's #110.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.016639f, -0.091656f, -0.072359f),
            MinimumGripSeparation = 0.035f,
            UsesFixedVisualScale = true,
            // 1.15 since 2026-08-06 (#135). Lawson's live third-person verdict was that the pistol
            // reads "a tad bit too small". The size is DECLARED on this weapon rather than solved
            // (see UsesFixedVisualScale), so it is the only weapon where a size verdict has a dial
            // at all, and the dial is world-visual-only: Y4NGZ_X18Visual is a visual child of the
            // item, so nothing about the grab trigger, the collider or the dropped item moves, and
            // WeaponThirdPersonVisualCarrier restores _originalLocalScale on release.
            //
            // WHY THE GRIPS SURVIVE IT, by construction rather than by luck: TryCalibrate pins the
            // model at visualPosition = dominantSeat - rotation * (DominantGripPosition * scale),
            // so the DOMINANT grip lands exactly on the dominant palm seat at ANY scale, and the
            // rotation is solved from directions, which scale cannot touch. The only thing scale
            // moves is the support seat, by modelSeparation * (scale - 1) = 4.6 cm * 0.15 = 7.0 mm.
            //
            // Measured, not assumed (Y4NGZX18ThirdPersonContactProbe.MeasureAtVisualScale, exact
            // triangle-mesh distances in cm, sweep table in the validation doc). Contact IMPROVES:
            // support palm 2.15 -> 1.66, support f2 2.09 -> 1.14, and the one finger this weapon
            // had flagged as a genuine excess, support f5, 8.77 -> 7.88. The dominant palm goes
            // 2.47 -> 2.84, and the calibration rule this weapon is judged by — a support finger no
            // worse than its dominant counterpart — still holds with more room than before. Bore
            // yaw, bore pitch and sights-off-world-up are bit-identical at every swept scale
            // (-0.02 / -0.01 / 0.00 deg), because scale is applied about the pinned grip.
            //
            // The world-length gate is an EQUALITY against the model, so it must now read
            // 0.2042 m * FixedVisualScale = 0.2348 m; measured 0.2348 m. That gate exists to catch
            // an UNINTENDED scale (the clamp biting on a solved weapon) and a declared scale is
            // exactly what it is not.
            //
            // DIAL, for the live verdict: 1.10 / 1.15 / 1.25 are all measured. Larger keeps
            // improving the support hand and keeps walking the dominant palm out (3.09 cm at 1.25).
            FixedVisualScale = 1.15f,

            // The right hand holds the pistol grip through fire and reload; the LEFT hand leaves to
            // fetch and seat the magazine. Anchor to the hand that never leaves.
            DominantHandCarries = true,

            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_X18Visual",
            PropAnimationRoot = "Root",
            PropMeshNode = "X18",
            ArticulatedDescendants = new[]
            {
                "Barrel", "Mag", "Cartridge", "CartridgeBed",
                "Slider", "FireSelector", "Trigger",
            },

            // Root-local vertex bounds:
            // min=(-0.017979,-0.128570,-0.088692)
            // max=( 0.017909, 0.014879, 0.115489)
            ModelBounds = new Bounds(
                new Vector3(-0.000035f, -0.056845f, 0.013398f),
                new Vector3(0.035888f, 0.143449f, 0.204180f)),
        };

        /// <summary>
        /// RPG-7 (#531), measured by R1 on BA_RPG7_World, 2026-10-06, #531. Frame: the prefab root
        /// (the pack RPG.prefab root), +Z down-range along the bore, +Y up, metres, scale 1.
        /// </summary>
        internal static readonly WeaponLandmarks Rpg7 = new WeaponLandmarks
        {
            ConfigId = Rpg7Id,
            // Front face of the launch tube on the bore axis; the `Muzzle` child sits here. The
            // seated rocket's nose (the `RocketSeat` origin in Hold, = the BA_RPG7_Rocket pivot) is
            // 0.46 m further out at (0.000081, -0.015374, 0.855906); the tube's rear (back-blast
            // exit) is at z -0.788443 on the same bore line.
            MuzzlePosition = new Vector3(0.000081f, -0.015374f, 0.392647f),
            MuzzleForward = Vector3.forward,

            // Pack-authored AimPoint child (rolled 15 degrees about Z).
            AimPointPosition = new Vector3(-0.018900f, 0.095300f, -0.012700f),
            HasAimPoint = true,

            // The axis is the -palm normal with its rake off straight down, the convention the X18
            // row's values follow.
            DominantGripPosition = new Vector3(0.023641f, -0.183674f, 0.094025f),
            DominantGripAxis = new Vector3(-0.995576f, 0.008388f, 0.093586f),
            DominantGripRakeDegrees = 90.5f,

            // Left palm seat from A_FP_RPG7_Pose, raw. The 0.1820 m span clears the 0.12 m
            // long-gun guard, so MinimumGripSeparation keeps its default.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.031253f, -0.148530f, -0.075951f),
            // Authored at metric size; the FP prop is hand-matched separately by its manifest.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            // hand_r stays within 0.2 mm of its gun offset through the whole empty reload; only
            // the left hand leaves.
            DominantHandCarries = true,

            // Trigger mesh centroid. HasTriggerFace stays false as on the X18 row: nothing
            // consumes the trigger face yet.
            TriggerFacePosition = new Vector3(0.000081f, -0.088667f, 0.195230f),
            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_RPG7Visual",
            PropAnimationRoot = "Root",
            // Skinned tube; the seated rocket renders from `RPG7_Rocket` under Root/Rocket/RocketSeat.
            PropMeshNode = "RPG7_Tube",
            ArticulatedDescendants = new[] { "Handle", "Rocket", "Trigger" },

            // Rocket seated (Hold). Tube only, rocket hidden: center (0.000081, -0.048570, -0.197898),
            // size (0.164364, 0.333178, 1.181090).
            ModelBounds = new Bounds(
                new Vector3(0.000081f, -0.048570f, 0.033732f),
                new Vector3(0.164364f, 0.333178f, 1.644349f)),
        };

        /// <summary>
        /// Chainsaw (#531), measured by C1 on BA_Chainsaw_World, 2026-10-06
        /// (<c>Y4NGZChainsawThirdPersonContactProbe.DeriveLandmarkSeats</c> and the world builder).
        /// Frame: the prefab root (the chainsaw.FBX model root), +Z along the bar from its base
        /// toward its tip, +Y up, metres, scale 1. The bar runs from <c>BarBase</c>
        /// (0.0698, 0.0416, 0.3843) to <c>BarTip</c>, 0.3717 m; both children are rotated so +Z
        /// runs base to tip, and the chainsaw driver resolves that contact sweep itself from the
        /// live children. The <c>RearGrip</c> (0.005, 0.0555, -0.010) and <c>FrontGrip</c>
        /// (-0.060, 0.229, 0.297) children are the handle AXIS points (tube centres), not palm
        /// seats, so the grips below are the palm seats instead.
        /// </summary>
        internal static readonly WeaponLandmarks Chainsaw = new WeaponLandmarks
        {
            ConfigId = ChainsawId,
            // The bar tip (Blades vertex max z) on the bar's centre line; the `BarTip` child sits
            // here. Nothing fires from it, but the muzzle is the weapon's forward reference for
            // every landmark consumer. The bar is pitched 3.21 degrees up off +Z.
            MuzzlePosition = new Vector3(0.0698f, 0.0624f, 0.7554f),
            MuzzleForward = new Vector3(0f, 0.0560f, 0.9984f),

            // Right palm seat on the rear (throttle) handle, palm rule, from Chainsaw_Idle at
            // t=0. The axis is the -palm normal with its rake off straight down, the convention
            // the X18 and RPG-7 rows follow.
            DominantGripPosition = new Vector3(0.015591f, 0.112015f, -0.052796f),
            DominantGripAxis = new Vector3(-0.913666f, 0.355407f, -0.197233f),
            DominantGripRakeDegrees = 110.8f,

            // Left palm seat on the wrap handle's top bar, raw (not standoff-pulled). The 0.3610 m
            // span clears the 0.12 m long-gun guard, so MinimumGripSeparation keeps its default.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.069998f, 0.275668f, 0.257430f),
            // Authored at metric size, as the RPG-7 is; the grip span orients the saw only. The FP
            // prop is hand-matched separately by its manifest.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            // The right hand never leaves the rear handle in any clip, the pull included; only the
            // left hand leaves to pull the cord, so anchor to the hand that stays.
            DominantHandCarries = true,

            // C1 measured no post-solve correction.
            ThirdPersonOffsetPosition = Vector3.zero,
            ThirdPersonOffsetEuler = Vector3.zero,

            // Throttle-trigger mesh centroid (BoneTrigger vertices). HasTriggerFace stays false as
            // on the X18 and RPG-7 rows: nothing consumes the trigger face yet.
            TriggerFacePosition = new Vector3(0.007196f, 0.035499f, 0.030067f),
            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_ChainsawVisual",
            // The Animator node, lower-case: the world prop's Animator (controller
            // BA_Chainsaw_Prop) sits on this child, where GetComponentInChildren finds it.
            PropAnimationRoot = "chainsaw",
            // Body SkinnedMeshRenderer, capital C; the chain renders from `Blades`.
            PropMeshNode = "Chainsaw",
            ArticulatedDescendants = new[] { "Blades", "Bone_Saw", "BoneStarter" },
            // No ThirdPersonHiddenDescendants: the world prop never moves the starter cord.

            ModelBounds = new Bounds(
                new Vector3(-0.023640f, 0.110153f, 0.334361f),
                new Vector3(0.243269f, 0.349946f, 0.842153f)),
        };

        /// <summary>
        /// Fire Axe (#675), measured on BA_FireAxe_World in M1 report A1, 2026-10-26.
        /// Frame: the prefab root on the haft's centre line at its butt end, +Z up the haft
        /// toward the head, +Y toward the blade edge, metres, scale 1. <c>GripSeat</c> is the
        /// dominant right-hand seat above <c>GripSupport</c>, the left-hand seat near the butt;
        /// the grip fields hold the PALM seats the carrier places hands on, not those transforms.
        /// <c>EdgeBase</c> and <c>EdgeTip</c> delimit the 0.1312 m blade edge, both rotated so
        /// +Z runs base to tip, 0.79 degrees off the haft. The muzzle mirrors EdgeTip and its
        /// direction as the common forward reference; nothing fires from it. Bounds are the
        /// measured visual bounds, independent of the native pickup collider's extension.
        /// </summary>
        internal static readonly WeaponLandmarks FireAxe = new WeaponLandmarks
        {
            ConfigId = FireAxeId,
            // EdgeTip; the edge starts at EdgeBase (0, 0.15004, 0.76003).
            MuzzlePosition = new Vector3(0f, 0.15185f, 0.89123f),
            MuzzleForward = new Vector3(0f, 0.0138f, 0.9999f),

            HasAimPoint = false,

            // Right PALM seat, frozen with this row's third-person pack (doc 17 lines 43-46), not
            // the haft transform: the carrier places the visual at
            // ComputePalmSeat(hand) - rotation * DominantGripPosition. GripSeat transform is
            // (0, -0.001436, 0.3417). The axis runs down the haft toward the butt.
            DominantGripPosition = new Vector3(0.000027f, -0.077892f, 0.331701f),
            DominantGripAxis = new Vector3(0f, 0f, -1f),
            DominantGripRakeDegrees = 90f,

            // Left PALM seat (doc 17 lines 43-46); GripSupport transform is (0, -0.006549, 0.0717).
            // The measured 0.2700 m haft span clears the 0.12 m long-gun guard, so
            // MinimumGripSeparation keeps its default.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(0.002137f, -0.063068f, 0.061702f),
            // Authored at metric size, as the chainsaw is; the grip span orients the axe only.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            // The dominant hand keeps the haft through the whole swing.
            DominantHandCarries = true,

            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_FireAxeVisual",
            PropMeshNode = "FireAxe",
            // Rigid: no Animator-driven parts.
            ArticulatedDescendants = Array.Empty<string>(),

            // M1 A1 min=(-0.012, -0.1304, 0), max=(0.012, 0.1554, 0.8912).
            ModelBounds = new Bounds(
                new Vector3(0f, 0.0125f, 0.4456f),
                new Vector3(0.024f, 0.2858f, 0.8912f)),
        };

        /// <summary>
        /// Extinguisher (#675), measured on BA_Extinguisher_World (re-prepped in W7-X1: a 160 mm
        /// horn and a 13 mm hose as their own parts) and hand-seated in the third-person contact
        /// probe; the numbers are in docs/weapon-retarget/20-extinguisher-hand-authored-source.md
        /// (§Names and numbers the runtime uses, §What E3 copies). Frame: the prefab root on the
        /// cylinder's axis at the bottom of the base, +Y up the cylinder, +Z toward the side the
        /// hose leaves the valve, +X the frame's right, metres, scale 1. The prefab carries three
        /// children, as the axe's carries its grips and edge: <c>GripSeat</c> (0, 0.503, -0.068),
        /// the right fist's wrap centre on the carry handle and squeezed lever; <c>GripSupport</c>
        /// (-0.171341, 0.511029, -0.071832), the left fist's wrap centre on the horn's grip; and
        /// <c>Nozzle</c>, whose +Z runs along the spray. The muzzle is Nozzle with its direction,
        /// 22.7 degrees below the horizontal in this frame, so the row keeps the tilt. Since #689
        /// <see cref="WeaponLandmarks.DominantGripPosition"/> and
        /// <see cref="WeaponLandmarks.SupportGripPosition"/> are PALM seats (see
        /// docs/weapons/11-landmark-contract.md), not those wrap centres: the right palm seat
        /// on the handle and the left palm seat on the horn, 0.21586 m apart, derived by the
        /// third-person contact probe. The bounds are the resolver's measurement of the world
        /// prefab; the top is the hose's arc, 0.001 m above the bottle.
        /// </summary>
        internal static readonly WeaponLandmarks Extinguisher = new WeaponLandmarks
        {
            ConfigId = ExtinguisherId,
            // Nozzle: the mouth's centre. The forward is tilted down and toward -X, not Vector3.forward.
            MuzzlePosition = new Vector3(-0.278658f, 0.461683f, -0.022516f),
            MuzzleForward = new Vector3(-0.838412f, -0.385519f, 0.38528f),

            HasAimPoint = false,

            // Right palm seat on the carry handle (GripSeat is the fist's wrap centre). The axis is
            // the negated palm normal, recorded for the contract and not read by the carrier; the
            // rake is its angle off straight down.
            DominantGripPosition = new Vector3(0.050328f, 0.479311f, -0.098711f),
            DominantGripAxis = new Vector3(-0.255572f, 0.965876f, -0.042023f),
            DominantGripRakeDegrees = 165.0f,

            // Left palm seat on the horn's grip, raw (GripSupport is the fist's wrap centre). The
            // 0.21586 m span clears the 0.12 m long-gun guard, so MinimumGripSeparation keeps its default.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.165162f, 0.485803f, -0.109577f),
            // The world item is the networked model at its metric size; the grip span orients the
            // extinguisher only.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            // The right hand keeps the carry handle the whole time it sprays.
            DominantHandCarries = true,
            OneHandedCarry = false,

            HasTriggerFace = false,
            // Must match the child NativeWeaponRegistry.BuildVisual creates, which takes it from here.
            VisualRootName = "Y4NGZ_ExtinguisherVisual",
            PropMeshNode = "Extinguisher",
            // Rigid: no Animator-driven parts.
            ArticulatedDescendants = Array.Empty<string>(),

            // World prefab bounds, measured with the resolver's algorithm in the world builder.
            ModelBounds = new Bounds(
                new Vector3(-0.112220f, 0.268899f, -0.007771f),
                new Vector3(0.375374f, 0.537798f, 0.232358f)),
        };

        /// <summary>
        /// Crowbar (#675), measured on BA_Crowbar_World in M2 report A1, 2026-10-26: the second melee
        /// swing row and the first one-handed one. Frame: the prefab root on the shaft's centre line
        /// at its straight end, +Z up the shaft toward the hook, +Y toward the claw, metres, scale 1.
        /// <c>GripSeat</c> is the shaft point the right fist was authored onto; <c>GripSupport</c>,
        /// 0.12 m above it, carries no hand. The grip fields hold the right PALM seat instead (see
        /// <see cref="DominantGripPosition"/>), not those transforms. The muzzle sits on
        /// <c>EdgeTip</c>, the claw's tip and
        /// strike point, and points up the shaft; nothing fires from it. Bounds are the world
        /// prefab's box collider, independent of the native pickup collider's extension.
        /// </summary>
        internal static readonly WeaponLandmarks Crowbar = new WeaponLandmarks
        {
            ConfigId = CrowbarId,
            // EdgeTip. The claw edge runs from EdgeBase (0, 0, 0.6159) to here with forward
            // (0, 0.9993, -0.0385). MuzzleForward is the shaft instead: the landmark contract puts
            // the bore along +Z, and the shelf placement aligns the long axis by it (#660), so the
            // edge direction would point the 0.69 m shaft into the shelf.
            MuzzlePosition = new Vector3(0f, 0.12136f, 0.61123f),
            MuzzleForward = Vector3.forward,

            HasAimPoint = false,

            // Right PALM seat (M2 A1 line 57; doc 18 ~199-201: the carrier places the visual at
            // ComputePalmSeat(hand.R) - rotation * DominantGripPosition), not the haft transform.
            // The GripSeat transform is (0, 0, 0.1213), the shaft point the fist was authored onto.
            // The axis runs down the shaft toward the straight end.
            DominantGripPosition = new Vector3(0.038252f, -0.066200f, 0.111301f),
            DominantGripAxis = new Vector3(0f, 0f, -1f),
            DominantGripRakeDegrees = 90f,

            // GripSupport, contract only: no hand goes there, so the two-hand solve has nothing to
            // align and the one-hand carry below seats the crowbar instead.
            HasSupportGrip = false,
            // GripSupport transform (0, 0, 0.2413): kept as contract only, nothing reads it while
            // HasSupportGrip is false.
            SupportGripPosition = new Vector3(0f, 0f, 0.2413f),
            // Authored at metric size, as the fire axe is; a one-hand carry has no span to size it.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            // The right hand holds it throughout; the left hangs empty.
            DominantHandCarries = true,

            // One-hand carry, from Y4NGZCrowbarThirdPersonContactProbe on the Hold: the crowbar's
            // rotation in hand.R (x, y, z, w; Euler (344.87, 90.85, 314.81)). The carrier applies
            // it as hand.R.rotation * OneHandAnchorRotation and seats DominantGripPosition, the
            // right palm seat above, on hand.R's palm. ThirdPersonOffsetPosition/Euler are not
            // applied on this path.
            OneHandedCarry = true,
            OneHandAnchorRotation = new Quaternion(0.356626f, -0.616407f, 0.180714f, -0.678383f),

            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_CrowbarVisual",
            PropMeshNode = "Crowbar",
            // Rigid: no Animator-driven parts.
            ArticulatedDescendants = Array.Empty<string>(),

            // M2 A1 box collider. Vertex bounds min=(-0.0229, -0.0355, 0), max=(0.0229, 0.1214, 0.69).
            ModelBounds = new Bounds(
                new Vector3(0f, 0.0429f, 0.345f),
                new Vector3(0.0457f, 0.1568f, 0.69f)),
        };

        /// <summary>
        /// Machete (#675), hand-authored in M3 (doc 19, <c>docs/weapon-retarget/19-machete-hand-authored-source.md</c>
        /// lines 41-56): the third melee swing row, the second one-handed one and the first
        /// alternating one. Frame: the origin on the handle's centre line level with the pommel's
        /// lowest vertex, +Z up the handle toward the point, +Y toward the cutting edge, +X the
        /// blade's side normal, metres, scale 1. <c>GripSeat</c> (0, 0, 0.069577) is the handle
        /// point the right palm was authored onto; <c>GripSupport</c>, 0.04 m above it, carries no
        /// hand. The grip fields hold the right PALM seat instead (see
        /// <see cref="DominantGripPosition"/>), not those transforms. The muzzle sits on
        /// <c>EdgeTip</c>, the point's single vertex, and points up the handle; nothing fires from
        /// it. Bounds are the world prefab's box collider, independent of the native pickup
        /// collider's extension.
        /// </summary>
        internal static readonly WeaponLandmarks Machete = new WeaponLandmarks
        {
            ConfigId = MacheteId,
            // EdgeTip (doc 19 line 51). The cutting edge runs from EdgeBase (0, 0.024864, 0.131488)
            // to here, 0.4493 m long and 4.83 deg off +Z (doc 19 lines 50, 55). MuzzleForward is
            // the handle axis instead, as the crowbar's is: the landmark contract puts the bore
            // along +Z, and the shelf placement aligns the long axis by it (#660), so the edge
            // direction would tilt the 0.58 m blade off the shelf's line.
            MuzzlePosition = new Vector3(0f, -0.012962f, 0.579153f),
            MuzzleForward = Vector3.forward,

            HasAimPoint = false,

            // Right PALM seat (doc 19 lines 379-380; the carrier places the visual at
            // ComputePalmSeat(hand.R) - rotation * DominantGripPosition), not the GripSeat
            // transform (0, 0, 0.069577) the palm was authored onto. The axis runs down the
            // handle toward the pommel, as the crowbar's runs down its shaft.
            DominantGripPosition = new Vector3(0.026175f, -0.071837f, 0.059579f),
            DominantGripAxis = new Vector3(0f, 0f, -1f),
            DominantGripRakeDegrees = 90f,

            // GripSupport, contract only: no hand goes there (doc 19 line 49), so the two-hand
            // solve has nothing to align and the one-hand carry below seats the machete instead.
            // Its 0.04 m span from GripSeat is under MinimumGripSeparation (0.12 m, left at its
            // default) but exempt: the one-hand branch of
            // WeaponThirdPersonVisualCarrier.TrySolveSeat returns before reading it.
            HasSupportGrip = false,
            // GripSupport transform (0, 0, 0.109577): kept as contract only, nothing reads it
            // while HasSupportGrip is false.
            SupportGripPosition = new Vector3(0f, 0f, 0.109577f),
            // Authored at metric size, as the crowbar is; a one-hand carry has no span to size it.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            // The right hand holds it throughout; the left hangs empty.
            DominantHandCarries = true,

            // One-hand carry (doc 19 lines 378-379, "One-hand anchor" of the M4b Hold re-measure,
            // §What M4b copies item 5): the machete's rotation in hand.R (x, y, z, w). The carrier
            // applies it as hand.R.rotation * OneHandAnchorRotation and seats
            // DominantGripPosition, the right palm seat above, on hand.R's palm.
            // ThirdPersonOffsetPosition/Euler are not applied on this path.
            OneHandedCarry = true,
            OneHandAnchorRotation = new Quaternion(0.299854f, -0.640721f, 0.119447f, -0.696633f),

            HasTriggerFace = false,
            VisualRootName = "Y4NGZ_MacheteVisual",
            PropMeshNode = "Machete",
            // Rigid: no Animator-driven parts.
            ArticulatedDescendants = Array.Empty<string>(),

            // Doc 19 line 83 box collider: the model is 0.0165 x 0.0642 x 0.5792 m (thickness,
            // edge-to-spine, pommel to point).
            ModelBounds = new Bounds(
                new Vector3(0f, 0.0147f, 0.2896f),
                new Vector3(0.0165f, 0.0642f, 0.5792f)),
        };

        internal const string RevolverId = "revolver";

        /// <summary>
        /// Revolver, MEASURED 2026-08-07 for the corrected third-person pack (#68) by
        /// <c>Y4NGZRevolverThirdPersonContactProbe.DeriveLandmarkSeats</c>, on this weapon's own
        /// <c>arms@revolver</c> take at its base pose (<c>SourceReferenceTime</c> 0, §5), in the
        /// <c>revolver</c> node's own frame.
        ///
        /// THIS ROW HAD NEVER EXISTED, AND THAT WAS THE DEFECT. Until now
        /// <see cref="ById"/> returned null for "revolver", so <c>Y4NGZWeaponBase.Landmarks</c> was
        /// null and <c>WeaponThirdPersonVisualCarrier.Attach</c> could not place the world revolver
        /// by a grip solve in any session. It is the same failure the X18 (#135) and the Heavy
        /// Shotgun (#67) were measured to have — the world weapon riding the ordinary held-item
        /// hierarchy while the body plays third-person arms — reached by a third route: not a false
        /// <c>HasSupportGrip</c>, an absent row.
        ///
        /// The frame is PROVEN before anything is derived on it: <c>R_wrist</c> in it comes back at
        /// (0.031895, -0.011018, -0.082567) against the shipped <c>WeaponVisuals</c> Revolver
        /// <c>GripPos</c> (0.0321, -0.0113, -0.0826) — 0.35 mm, which is that value's own rounding.
        /// That value is a WRIST, though, and the carrier consumes a PALM SEAT, so the seat below
        /// is the palm rule applied on top of it.
        /// </summary>
        internal static readonly WeaponLandmarks Revolver = new WeaponLandmarks
        {
            ConfigId = RevolverId,

            // ACCEPTED CLONE MOUNT, DERIVED IN CLOSED FORM RATHER THAN RE-MEASURED (#117).
            // <see cref="NativeWeaponRegistry.BuildVisual"/> seats the visual root from exactly
            // these three fields, while the clone seated it from
            // <see cref="WeaponVisuals.ApplyTransform"/>. That method is closed-form with a zero
            // config nudge:
            //     localRotation = Inverse(Euler(GripEuler))
            //     localPosition = that * (-GripPos) * worldScale
            // so expressing it for a unit-scaled native root is arithmetic, not measurement.
            //
            // THE CONSTRUCTION IS PROVEN, NOT ASSERTED. Run against the HEAVY SHOTGUN's
            // GripPos (0.0279, -0.0221, -0.0887) / GripEuler (7.4, 169.4, 301.8) at scale 1.5523,
            // it reproduces the mount ApplyTransform gives that weapon at that scale to 0.00017 mm
            // and 0.00065 deg — the residual is the rounding in the 3-decimal euler. Same
            // construction, this weapon's
            // GripPos (0.0321, -0.0113, -0.0826) / GripEuler (0.6, 169.9, 303.4):
            //
            // Migrating WITHOUT these three would ship the world revolver at identity and at
            // 0.38096 m against the accepted 0.54960 m — 30.7 % short, unrotated, unseated.
            // FixedVisualScale does NOT cover it: that field is read by
            // WeaponThirdPersonVisualCarrier, never by BuildVisual.
            VisualLocalPosition = new Vector3(0.001081f, 0.028867f, -0.125605f),
            VisualLocalEuler = new Vector3(8.747f, 185.104f, 303.844f),
            // Cross-checked two independent ways: 0.54960 / 0.380955 = 1.44269, and it is
            // bit-equal to the FixedVisualScale derived below from the same accepted size.
            VisualLocalScale = 1.4427f,

            // Bore exit: the centroid of the 106 vertices on the farthest 1 mm cap, the same
            // construction the Heavy Shotgun's muzzle uses. The bore sits 9.3 cm above the frame
            // origin because the origin is at the grip, not the barrel.
            MuzzlePosition = new Vector3(0f, 0.092908f, 0.328723f),
            MuzzleForward = Vector3.forward,

            // No ejection effect and no authored sight child consume a point on this weapon yet;
            // do not invent either from bounds (#87).
            HasAimPoint = false,

            // The right palm seat the one-hand carry pins on hand.R's palm: the anatomical seat
            // (0.017549, -0.027088, -0.047411), from the 40 mm along-fingers / -10 mm into-palm
            // construction every weapon in this table uses (standoff to the triangle mesh 0.79 cm),
            // less the (-0.008386, -0.017164, 0.001227) translation that seats the gun where the
            // accepted third-person hold carries it.
            DominantGripPosition = new Vector3(
                0.02593500167131424f, -0.009923964738845826f,
                -0.0486379899084568f),
            // Principal axis of the grip submesh, pointing down the backstrap.
            DominantGripAxis = new Vector3(0f, -0.873481f, 0.486858f),
            DominantGripRakeDegrees = 29.1f,

            // THE FIXED SCALE IS DERIVED, AND IT PRESERVES THE ACCEPTED WORLD SIZE EXACTLY. The
            // world size comes from WeaponVisuals' legacy bounds fit, which makes the shipped world
            // longest axis exactly vanWorldLongest * WorldSizeFraction, independent of the model:
            //     accepted world longest = 1.3740 * 0.4    = 0.54960 m
            //     model longest (gun-local bounds z)       = 0.380955 m
            //     FixedVisualScale = 0.54960 / 0.380955    = 1.4427
            // (1.3740 m is vanWorldLongest, the vanilla shotgun's world length; this path ships at
            // WorldSizeFraction 0.4.) Declaring
            // it changes no pixel of the shipped weapon; it moves the number from a runtime fit the
            // carrier cannot see into a landmark the carrier can. A one-hand carry has no span to
            // size from, so this is the carrier's only scale.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1.4427f,

            // The right hand holds the grip throughout; the left hangs free and joins only to work
            // the reload. Anchor to the hand that never leaves.
            DominantHandCarries = true,

            // One-hand carry: the revolver's rotation in hand.R (x, y, z, w), calibrated from the
            // native ShotgunHold at time zero. The carrier applies it as hand.R.rotation *
            // OneHandAnchorRotation and seats DominantGripPosition, the right palm seat above, on
            // hand.R's palm; ThirdPersonOffsetPosition/Euler are not applied on this path. No
            // support seat: the reload's authored left-arm curves bring the left hand to the gun,
            // and the carrier never solves it.
            OneHandedCarry = true,
            OneHandAnchorRotation = new Quaternion(
                -0.42381639366111706f, -0.3227610331361679f,
                -0.5035152345675296f, 0.6802028485791277f),

            HasTriggerFace = false,

            VisualRootName = WeaponVisuals.RevolverVisualChildName,
            PropMeshNode = "revolver",

            // Gun-local vertex bounds, 6345 vertices:
            // min=(-0.025077,-0.080975,-0.052232)
            // max=( 0.025077, 0.129039, 0.328723)
            //
            // VERIFIED AGAINST THE SHIPPED FIRST-PERSON PROP, from captured runtime logs (#284,
            // 2026-08-22) — the M1911 is the only other row with this proof:
            //   prop tuned: ... muzzleLocal=(0,0.024,0.329) landmarkFrame=True
            //               measuredSize=(0.05,0.21,0.381)
            // (Diagnostics\2026-08-18-fik-suit-first-person-arms-run.log, post-migration, plus the
            // 2026-08-11/12 multiplayer host captures.) So
            // WeaponFirstPersonAnimation.PropRootMatchesLandmarkFrame PASSES on this weapon and the
            // FP muzzle flash IS resolving its bore off the prop. The construction agrees with the
            // measurement: the prop prefab is the `revolver` node of arms@revolver.fbx with its TRS
            // zeroed and every child at identity rotation / unit scale, which is the same node this
            // row was measured on, so the runtime's per-mesh-AABB union collapses onto this exact
            // vertex union. The only False line on disk is 2026-07-30, when this row did not yet
            // exist and ById returned null.
            //
            // DO NOT RETUNE THESE NUMBERS TO CHASE A FIRST-PERSON VFX FAULT. They are pinned by
            // test-revolver-native-migration-static-regressions.ps1 and the z extent is the
            // denominator of the accepted FixedVisualScale (0.54960 / 0.380955).
            ModelBounds = new Bounds(
                new Vector3(0f, 0.024032f, 0.138246f),
                new Vector3(0.050154f, 0.210014f, 0.380955f)),
        };

        internal const string FlamethrowerId = "flame_thrower";

        /// <summary>
        /// Flamethrower, MEASURED 2026-08-07 for the corrected third-person pack (#69) by
        /// <c>Y4NGZFlamethrowerThirdPersonContactProbe.DeriveLandmarkSeats</c>, on this weapon's own
        /// <c>arms@flamethrower</c> take at its Hold reference time
        /// (<c>SourceReferenceTime</c> 4.833333, a MID-TAKE return, §5/§7), in the <c>flamer</c>
        /// node's own frame.
        ///
        /// THIS ROW HAD NEVER EXISTED, AND — AS ON THE REVOLVER — THERE WAS A SECOND BLOCK
        /// UNDERNEATH IT. <see cref="ById"/> returned null for "flamethrower", and
        /// <c>WeaponThirdPersonVisualCarrier.Attach</c> took a <c>Y4NGZWeaponBase</c> that this
        /// CLONE-generation weapon's held component (<c>Y4NGZWeaponItem</c>, a plain
        /// <c>MonoBehaviour</c> beside the vanilla <c>ShotgunItem</c>) can never satisfy. The
        /// parameter was widened to <c>GrabbableObject</c> with the Revolver on 2026-08-07 (#68), so
        /// adding this row is now sufficient.
        ///
        /// THE FRAME IS PROVEN TWICE, and the second proof is the load-bearing one:
        ///   - <c>R_wrist</c> in the <c>flamer</c> frame comes back at
        ///     (0.031885, -0.023799, -0.086273) against §7's recorded authored Hold geometry
        ///     (0.03189, -0.02380, -0.08627) — 0.0055 mm;
        ///   - the <c>flamer</c> node's vertex bounds are BIT-IDENTICAL (0.0000 mm) to the shipped
        ///     <c>Y4NGZ_FPSFlamethrowerProp</c> prefab root's, and that prefab IS the world visual
        ///     <see cref="WeaponVisuals"/> instantiates as <c>Y4NGZ_FlamethrowerVisual</c>. So the
        ///     landmark frame is the runtime frame by measurement, not by assumption.
        /// </summary>
        internal static readonly WeaponLandmarks Flamethrower = new WeaponLandmarks
        {
            ConfigId = FlamethrowerId,

            // Bore exit: the centroid of the 18 vertices on the farthest 1 mm cap, the same
            // construction the Heavy Shotgun's and the Revolver's muzzles use.
            MuzzlePosition = new Vector3(0f, 0.012308f, 1.015573f),
            MuzzleForward = Vector3.forward,

            // No ejection effect (this weapon has no brass at all) and no authored sight child.
            HasAimPoint = false,

            // Anatomical palm seats, the 40 mm along-fingers / -10 mm into-palm construction every
            // weapon in this table uses. The dominant seat lands 0.01 cm off the triangle mesh —
            // the tightest in the whole set.
            DominantGripPosition = new Vector3(0.017445f, -0.044490f, -0.053664f),
            // Principal axis of the vertices within 8 cm of the dominant seat, pointing down the
            // rear grip.
            DominantGripAxis = new Vector3(-0.014718f, -0.977637f, -0.209785f),
            DominantGripRakeDegrees = 12.1f,

            // A GENUINE TWO-HANDED HEAVY WEAPON — both hands GRIP, unlike the Revolver's
            // cup-and-saddle. Measured on the source rig's own fingertips at the Hold reference:
            // left 0.52 .. 1.78 cm, right 0.90 .. 1.62 cm. The dominant hand is on the lower/rear
            // grip; the support hand is on the SIDE HANDLE 25 cm forward along the barrel.
            //
            // The support landmark is the measured palm seat on the PHYSICAL side handle (#518,
            // 2026-10-06). That supersedes the #69 re-seat, which slid the landmark 10.10 cm back
            // along the same seat line, behind the handle, so the authored hold's 0.32839 m palm span
            // fit the fixed scale; it left the support hand visibly off the handle. The #518
            // third-person pack now seats the left palm on the handle: a 0.36745 m model span, so
            // 0.45292 m in the world at 1.2326. Both points lie on the same dominant-to-support line,
            // so the line direction, and therefore the carrier's solved orientation, is unchanged; the
            // probe measures the support residual against this row at 0.0002 m (aimed) and 0.0004 m
            // (low carry); the in-game calibration log's supportResidual is not yet confirmed.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.113435f, 0.112850f, 0.251519f),

            // 0.36745 m is well over the 0.12 m long-gun default, so the guard is UNCHANGED. This
            // weapon needs neither the X18's nor the Revolver's relaxation.

            // THE SPAN ORIENTS THIS WEAPON AND MUST NOT SIZE IT — for the Heavy Shotgun's reason
            // rather than the X18's. The baseline is long enough to solve on; the world size is
            // already accepted and live. `WeaponVisuals.ApplyFlamethrower` fits the prop by matching
            // bounding-box longest axes (scale = vanillaLongest / authoredLongest), which makes the
            // shipped world longest axis exactly `vanillaLongest`, independent of the model. There
            // is no WorldSizeFraction on this path — that is the ComputeAutoScale branch the
            // Revolver's 0.4 comes from.
            //     accepted world longest = 1.3740                    = 1.37400 m
            //     model longest (flamer-local bounds z)              = 1.114675 m
            //     FixedVisualScale = 1.37400 / 1.114675              = 1.2326
            // Declaring it changes no pixel of the shipped weapon.
            //
            // AT #69 THE RE-SEAT AND THE DECLARED SCALE AGREED: after the re-seat, the span-solved
            // scale came out 1.2323 against the declared 1.2326 (0.02 %, a 0.07 mm support residual).
            // With the #518 handle seat the span no longer has to fit the scale; the fixed scale
            // alone sizes the gun.
            //
            // DIAL, measured (Y4NGZFlamethrowerThirdPersonContactProbe.MeasureAtVisualScale, exact
            // triangle-mesh distances in cm). Bore yaw is bit-identical (0.02 deg) at every row,
            // because scale is applied about the pinned dominant grip:
            // The sup residual column, and the 1.2323 agreement above, were measured against the #69
            // re-seated support landmark, not the #518 handle seat this row now declares.
            //     scale    world      sup palm   dom palm   sup residual
            //     1.0000   1.1147 m     7.11       0.01        0.0619
            //     1.2326   1.3739 m     5.51       0.01        0.0000   SHIPS (accepted size)
            //     1.3500   1.5048 m     4.89       0.01        0.0313
            //     1.5000   1.6720 m     4.14       0.01        0.0713
            UsesFixedVisualScale = true,
            FixedVisualScale = 1.2326f,

            // MEASURED, not assumed: the authored reload swings the SUPPORT hand 63.34 cm off the
            // hold while the dominant hand moves 16.11 cm. The right hand stays on the rear grip
            // and the left leaves to work the canister, so anchor to the right.
            DominantHandCarries = true,

            // The trigger face measures (0, 0.009364, 0.076064) in this frame; nothing consumes it
            // yet, so it is not declared (the M1911/MX16A4 rule — do not fill an unconsumed
            // landmark).
            HasTriggerFace = false,

            VisualRootName = WeaponVisuals.FlamethrowerVisualChildName,
            // "base", not "flamer": the world visual IS the `flamer` node's contents re-rooted at
            // `Y4NGZ_FlamethrowerVisual`, so there is no child of that name and the mesh-node
            // FALLBACK in WeaponLandmarkResolver.HostFor has to name a real renderer child for its
            // `mesh.parent` to resolve back to the visual root.
            PropMeshNode = "base",

            // The world prop carries its OWN Animator and drives these itself. They are recorded
            // rather than declared as ArticulatedDescendants because no consumer in this repo drives
            // them — the third-person body owns arms and fingers only:
            //   base, canister, trigger, valve1, valve2
            // plus the runtime flame anchors Y4NGZ_FlamethrowerMuzzle / Y4NGZ_FlamethrowerVFX.

            // flamer-local vertex bounds, 6172 vertices:
            // min=(-0.154419,-0.119820,-0.098824)
            // max=( 0.033622, 0.137989, 1.015850)
            ModelBounds = new Bounds(
                new Vector3(-0.060399f, 0.009085f, 0.458513f),
                new Vector3(0.188041f, 0.257809f, 1.114675f)),
        };

        /// <summary>
        /// MGL-6 Grenade Launcher, measured from the painted <c>BA_GrenadeLauncher_World.fbx</c>
        /// (+Z bore, +Y up, +X right, origin at the rear pistol grip four-finger center).
        /// </summary>
        internal static readonly WeaponLandmarks GrenadeLauncher = new WeaponLandmarks
        {
            ConfigId = GrenadeLauncherId,
            VisualRootName = "BA_GrenadeLauncher_World",
            VisualLocalPosition = Vector3.zero,
            VisualLocalEuler = Vector3.zero,
            VisualLocalScale = 1f,

            MuzzlePosition = new Vector3(0f, 0.106730f, 0.585418f),
            MuzzleForward = Vector3.forward,

            HasAimPoint = true,
            AimPointPosition = new Vector3(0f, 0.207340f, 0.173439f),

            DominantGripPosition = Vector3.zero,
            DominantGripAxis = new Vector3(0f, -0.906308f, -0.422618f),
            DominantGripRakeDegrees = 25f,

            HasSupportGrip = true,
            SupportGripPosition = new Vector3(0f, -0.006443f, 0.409395f),
            DominantHandCarries = true,
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            HasTriggerFace = true,
            TriggerFacePosition = new Vector3(0f, 0.043908f, 0.072659f),

            ModelBounds = new Bounds(
                new Vector3(0f, 0.084121f, 0.273714f),
                new Vector3(0.176652f, 0.270339f, 0.623407f)),
        };

        /// <summary>
        /// Pneumatic Net Gun, measured from the painted <c>BA_NetGun_World.fbx</c> (+Z bore, +Y up,
        /// +X right, origin at the rear pistol grip four-finger center <c>NG_GripRight</c>). The
        /// muzzle and support grip are its <c>NG_Muzzle</c> and <c>NG_GripLeft</c> empties; the
        /// CO2 canister on the left makes the bounds lopsided in X.
        /// </summary>
        internal static readonly WeaponLandmarks NetGun = new WeaponLandmarks
        {
            ConfigId = NetGunId,
            VisualRootName = "BA_NetGun_World",
            VisualLocalPosition = Vector3.zero,
            VisualLocalEuler = Vector3.zero,
            VisualLocalScale = 1f,

            MuzzlePosition = new Vector3(0f, 0.105000f, 0.546000f),
            MuzzleForward = Vector3.forward,

            HasAimPoint = true,
            AimPointPosition = new Vector3(0f, 0.175000f, 0.150000f),

            DominantGripPosition = Vector3.zero,
            DominantGripAxis = new Vector3(0f, -0.939693f, -0.342020f),
            DominantGripRakeDegrees = 20f,

            HasSupportGrip = true,
            SupportGripPosition = new Vector3(0f, -0.008000f, 0.335000f),
            DominantHandCarries = true,
            UsesFixedVisualScale = true,
            FixedVisualScale = 1f,

            HasTriggerFace = true,
            TriggerFacePosition = new Vector3(0f, 0.032000f, 0.062000f),

            ModelBounds = new Bounds(
                new Vector3(-0.019102f, 0.052441f, 0.233000f),
                new Vector3(0.229826f, 0.296739f, 0.636000f)),
        };

        /// <summary>
        /// Riot Shield, measured folded from the painted <c>BA_RiotShield_World.fbx</c> (+Z away
        /// from the bearer, +Y up, +X right, origin at the right-hand grip <c>RS_GripRight</c>). Its
        /// plates expand to 0.92 x 1.19 m around the same origin while braced; the bounds, and so the
        /// pickup box, stay folded. The muzzle and aim point sit on the clear pane, 8.5 mm behind the
        /// front of the viewport bezel. MuzzleForward = +Y
        /// (top of shield) so face-down resting rotation (90,0,0) aligns with FloorYOffset = 270.
        /// The world model is drawn at the first-person prop's in-game size, 1.3878: the manifest
        /// mount 1.237295 on hand.R times the body's hand.R lossy scale 1.12163, the ruler the
        /// Portal Gun uses. In the world it is 0.76 x 1.11 m folded and 1.28 x 1.65 m expanded,
        /// the size <c>RiotShieldRules.ModelWorldScale</c> sizes the blocking box from.
        /// </summary>
        internal static readonly WeaponLandmarks RiotShield = new WeaponLandmarks
        {
            ConfigId = RiotShieldId,
            VisualRootName = "BA_RiotShield_World",
            VisualLocalPosition = Vector3.zero,
            VisualLocalEuler = Vector3.zero,
            VisualLocalScale = 1.3878f,

            MuzzlePosition = new Vector3(0f, 0.230000f, 0.127000f),
            MuzzleForward = Vector3.up,

            HasAimPoint = true,
            AimPointPosition = new Vector3(0f, 0.230000f, 0.124000f),

            DominantGripPosition = Vector3.zero,
            DominantGripAxis = Vector3.down,
            DominantGripRakeDegrees = 0f,

            HasSupportGrip = false,
            DominantHandCarries = true,
            OneHandedCarry = true,
            // Hand.R-local orientation from ba-riotshield-livebody.manifest.json Euler (300.37, 347.31, 287.47).
            OneHandAnchorRotation = new Quaternion(0.341730f, 0.369639f, 0.554370f, -0.662768f),
            UsesFixedVisualScale = true,
            FixedVisualScale = 1.3878f,
            CancelsSpineLook = true,

            HasTriggerFace = false,

            ModelBounds = new Bounds(
                new Vector3(0f, -0.040000f, 0.060750f),
                new Vector3(0.550000f, 0.800000f, 0.149500f)),
        };

        internal static WeaponLandmarks ById(string id)
        {
            if (string.Equals(id, RevolverId, StringComparison.Ordinal))
                return Revolver;
            if (string.Equals(id, FlamethrowerId, StringComparison.Ordinal))
                return Flamethrower;
            if (string.Equals(id, MX16A4Id, StringComparison.Ordinal))
                return MX16A4;
            if (string.Equals(id, Kar98KId, StringComparison.Ordinal))
                return Kar98K;
            if (string.Equals(id, X18Id, StringComparison.Ordinal))
                return X18;
            if (string.Equals(id, Rpg7Id, StringComparison.Ordinal))
                return Rpg7;
            if (string.Equals(id, ChainsawId, StringComparison.Ordinal))
                return Chainsaw;
            if (string.Equals(id, FireAxeId, StringComparison.Ordinal))
                return FireAxe;
            if (string.Equals(id, ExtinguisherId, StringComparison.Ordinal))
                return Extinguisher;
            if (string.Equals(id, CrowbarId, StringComparison.Ordinal))
                return Crowbar;
            if (string.Equals(id, MacheteId, StringComparison.Ordinal))
                return Machete;
            if (string.Equals(id, GrenadeLauncherId, StringComparison.Ordinal))
                return GrenadeLauncher;
            if (string.Equals(id, NetGunId, StringComparison.Ordinal))
                return NetGun;
            if (string.Equals(id, RiotShieldId, StringComparison.Ordinal))
                return RiotShield;
            if (string.Equals(id, HeavyShotgunId, StringComparison.Ordinal))
                return HeavyShotgun;
            for (int i = 0; i < Externals.Count; i++)
            {
                if (string.Equals(id, Externals[i].ConfigId, StringComparison.Ordinal))
                    return Externals[i];
            }
            return null;
        }

        /// <summary>Rows registered by external weapons (#595), checked after the built-in rows.</summary>
        private static readonly List<WeaponLandmarks> Externals = new List<WeaponLandmarks>();

        /// <summary>Adds an external weapon's row (#595); <see cref="ById"/> finds it after every
        /// built-in row. A null row or one without a <see cref="WeaponLandmarks.ConfigId"/> is
        /// ignored.</summary>
        internal static void AddExternal(WeaponLandmarks landmarks)
        {
            if (landmarks == null || string.IsNullOrEmpty(landmarks.ConfigId))
                return;

            Externals.Add(landmarks);
        }
    }

    /// <summary>
    /// Turns local landmark data into world-space points and directions on a live instance.
    ///
    /// Everything routes through one host transform, which is the whole point of the contract: the
    /// world model and the first-person prop are different objects with different parents and often
    /// different scales, but both resolve from the same numbers because the host carries the
    /// difference. Nothing here allocates or logs, so it is safe on a per-shot path.
    /// </summary>
    internal static class WeaponLandmarkResolver
    {
        /// <summary>Locate the transform the landmark values are relative to.
        ///
        /// Resolution order is deliberate: the named visual root is authoritative, the mesh node's
        /// parent is a fallback that happens to be correct for the source pack's own prefab layout,
        /// and the instance root is a last resort. Use <see cref="ResolvedHostIsAuthoritative"/> to
        /// tell the first case from the other two before trusting a landmark position.</summary>
        internal static Transform HostFor(GameObject instance, WeaponLandmarks landmarks)
        {
            if (instance == null)
                return null;
            if (landmarks == null)
                return instance.transform;

            if (!string.IsNullOrEmpty(landmarks.VisualRootName))
            {
                Transform visual = FindDeep(instance.transform, landmarks.VisualRootName);
                if (visual != null)
                    return visual;
            }

            if (!string.IsNullOrEmpty(landmarks.PropMeshNode))
            {
                Transform mesh = FindDeep(instance.transform, landmarks.PropMeshNode);
                if (mesh != null && mesh.parent != null)
                    return mesh.parent;
            }

            return instance.transform;
        }

        /// <summary>True when the host came from the named visual root rather than a fallback, whose
        /// frame the landmarks were not measured in.</summary>
        internal static bool ResolvedHostIsAuthoritative(GameObject instance, WeaponLandmarks landmarks)
        {
            return instance != null
                && landmarks != null
                && !string.IsNullOrEmpty(landmarks.VisualRootName)
                && FindDeep(instance.transform, landmarks.VisualRootName) != null;
        }

        internal static bool TryResolve(
            GameObject instance,
            WeaponLandmarks landmarks,
            WeaponLandmarkKind kind,
            out Vector3 worldPosition,
            out Quaternion worldRotation)
        {
            worldPosition = Vector3.zero;
            worldRotation = Quaternion.identity;

            if (landmarks == null || !landmarks.Has(kind))
                return false;

            Transform host = HostFor(instance, landmarks);
            if (host == null)
                return false;

            worldPosition = host.TransformPoint(landmarks.PositionFor(kind));
            worldRotation = Quaternion.LookRotation(
                SafeDirection(host, DirectionFor(landmarks, kind), host.forward),
                SafeDirection(host, UpFor(landmarks, kind), host.up));
            return true;
        }

        /// <summary>Bore ray for a shot: world muzzle point plus world bore direction.</summary>
        internal static bool TryGetBore(
            GameObject instance, WeaponLandmarks landmarks, out Vector3 origin, out Vector3 direction)
        {
            origin = Vector3.zero;
            direction = Vector3.forward;

            Transform host = HostFor(instance, landmarks);
            if (host == null || landmarks == null)
                return false;

            origin = host.TransformPoint(landmarks.MuzzlePosition);
            direction = SafeDirection(host, landmarks.MuzzleForward, host.forward);
            return true;
        }

        /// <summary>Spawn point for one spent case, scattered across the real port opening rather
        /// than emitted from a single point.</summary>
        internal static bool TryGetEjection(
            GameObject instance,
            WeaponLandmarks landmarks,
            float alongBore01,
            float vertical01,
            out Vector3 origin,
            out Vector3 direction)
        {
            origin = Vector3.zero;
            direction = Vector3.right;

            Transform host = HostFor(instance, landmarks);
            if (host == null || landmarks == null)
                return false;

            Vector3 local = landmarks.EjectionPortPosition;
            local.z += (Mathf.Clamp01(alongBore01) - 0.5f) * landmarks.EjectionPortSize.x;
            local.y += (Mathf.Clamp01(vertical01) - 0.5f) * landmarks.EjectionPortSize.y;

            origin = host.TransformPoint(local);
            direction = SafeDirection(host, landmarks.EjectionVelocityDirection, host.right);
            return true;
        }

        private static Vector3 DirectionFor(WeaponLandmarks landmarks, WeaponLandmarkKind kind)
        {
            switch (kind)
            {
                case WeaponLandmarkKind.Muzzle:
                case WeaponLandmarkKind.AimPoint:
                    return landmarks.MuzzleForward;
                case WeaponLandmarkKind.EjectionPort:
                    return landmarks.EjectionVelocityDirection;
                case WeaponLandmarkKind.DominantGrip:
                case WeaponLandmarkKind.SupportGrip:
                    return landmarks.DominantGripAxis;
                default:
                    return Vector3.forward;
            }
        }

        private static Vector3 UpFor(WeaponLandmarks landmarks, WeaponLandmarkKind kind)
        {
            // For the grip the "forward" is the grip axis, so the bore makes a sane up reference.
            if (kind == WeaponLandmarkKind.DominantGrip || kind == WeaponLandmarkKind.SupportGrip)
                return landmarks.MuzzleForward;
            return Vector3.up;
        }

        private static Vector3 SafeDirection(Transform host, Vector3 local, Vector3 fallback)
        {
            if (local.sqrMagnitude < 1e-8f)
                return fallback;
            Vector3 world = host.TransformDirection(local.normalized);
            return world.sqrMagnitude < 1e-8f ? fallback : world.normalized;
        }

        private static Transform FindDeep(Transform root, string name)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, name, StringComparison.Ordinal))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDeep(root.GetChild(i), name);
                if (found != null)
                    return found;
            }

            return null;
        }
    }
}
