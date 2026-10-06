using System;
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
        /// inverse-grip mount, rescaled from the old clone root's 0.281323 scale into a unit native
        /// root so the gun remains 1.374 m long in world space.
        /// </summary>
        internal static readonly WeaponLandmarks HeavyShotgun = new WeaponLandmarks
        {
            ConfigId = HeavyShotgunId,

            // Accepted clone grip mount, now authored on the native visual root. The existing
            // Heavy Shotgun Visual Pos/Rot/Scale config remains a delta on top of these values.
            VisualLocalPosition = new Vector3(-0.004141f, 0.022855f, -0.146531f),
            VisualLocalEuler = new Vector3(12.888f, 179.373f, 302.417f),
            VisualLocalScale = 1.5523f,

            MuzzlePosition = new Vector3(0f, 0.098780f, 0.827574f),
            MuzzleForward = Vector3.forward,

            // No ejection effect consumes a port yet (#87); do not invent a point from bounds.
            HasAimPoint = false,

            // BOTH SEATS RE-DERIVED 2026-08-07 for the corrected third-person pack (#67), by
            // `Y4NGZHeavyShotgunThirdPersonContactProbe.DeriveLandmarkSeats`, on this weapon's own
            // `arms@shotgun` take at its base pose, in the `shotgun` node's frame — which is the
            // same frame as the shipped mesh's and is PROVEN so in the same pass.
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
            // the take's base pose where the pump is at rest; what moves during a reload is the
            // HAND, and the third-person action clip carries that.
            //
            // RE-SEATED 5.70 cm BACK ALONG THE PUMP from the raw palm rule's
            // (-0.016201, 0.024059, 0.379926), and the reason is the whole of this weapon's stage 2.
            // The raw span is 0.43779 m; at the accepted world scale that is a 0.6796 m palm span
            // and no two-handed hold on this body reaches it (measured: the left arm locks dead
            // straight at 0.6383 and is 19 cm short at 0.6796). The authored hold's own palm span is
            // 0.59215 m, so the seat is slid back until 0.38150 x 1.5523 == 0.59220 and the hand
            // lands where the hold actually puts it. z = 0.3230 is still well inside the pump
            // (0.1385 .. 0.6269), and its standoff to the mesh, 0.45 cm, is TIGHTER than the
            // dominant seat's 0.69 cm.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.016201f, 0.024059f, 0.322970f),

            // A pump gun's right hand never leaves the grip; the LEFT hand works the pump and feeds
            // shells. Anchoring to hand.L would send the shotgun on the pump stroke.
            DominantHandCarries = true,

            // The span ORIENTS this weapon and must not SIZE it (§4.6.1, the X18 rule reached from
            // the other direction). The Heavy Shotgun's world size is already accepted — the model
            // is 0.885112 m long in this frame and ships at VisualLocalScale 1.5523, i.e. 1.3740 m.
            // A span-solved scale would ship it at 0.886 m, 36 % short, and the 0.78-1.22 clamp
            // cannot even reach the right answer. Declaring the authored size is what lets the
            // re-seated support grip above do its job.
            UsesFixedVisualScale = true,
            FixedVisualScale = 1.5523f,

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

        /// <summary>
        /// MX16A4. MEASURED 2026-07-29 against
        /// <c>Assets/KINEMATION/FPSAnimationPack/Animations/MX16A4/Weapon/MX16A4.prefab</c> in
        /// the weapon authoring Unity project — vertex measurement in the PREFAB ROOT frame,
        /// never inferred from the nesting rotation (the inner node carries 270 deg about X). The
        /// prefab-root frame IS the landmark frame: longest axis z (1.023 m, rifle-class), muzzle
        /// extent on +z. Sources: <c>weapon-frame-measurement.md</c>
        /// and <c>grip-submesh-measurement.md</c>. These values MUST agree with the measured
        /// constants in <c>Y4NGZMX16A4SourcePrefabBuilder</c> — the MX16A4 static regression suite
        /// compares the two (the M1911 rule, extended to this weapon).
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
            // What this does NOT fix: the authored left hand is an open cradle, not a wrap
            // (closure 0.73-0.94 against the right hand's 0.50-0.55), so fingers 2-5 stay 7-10 cm
            // off the wood either way. Closing them needs Y4NGZ_TP_Kar98K_Hold rebuilt, not a
            // landmark edit. Do not chase it by moving this value further in — that trades the
            // palm contact this fix buys for a fore-end driven through the hand.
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
        /// That value is a WRIST, though, and the carrier consumes a PALM SEAT, so the seats below
        /// are the palm rule applied on top of it.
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
            // GripPos (0.0279, -0.0221, -0.0887) / GripEuler (7.4, 169.4, 301.8) at its
            // VisualLocalScale 1.5523, it reproduces that weapon's shipped, accepted, in-game
            // mount above to 0.00017 mm and 0.00065 deg — the residual is the rounding in the
            // shipped 3-decimal euler. Same construction, this weapon's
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

            // Anatomical palm seats, the 40 mm along-fingers / -10 mm into-palm construction every
            // weapon in this table uses. Standoff to the triangle mesh: dominant 0.79 cm.
            DominantGripPosition = new Vector3(0.017549f, -0.027088f, -0.047411f),
            // Principal axis of the grip submesh, pointing down the backstrap.
            DominantGripAxis = new Vector3(0f, -0.873481f, 0.486858f),
            DominantGripRakeDegrees = 29.1f,

            // A TWO-HANDED FIRST-PERSON GRIP ON A ONE-HANDED WEAPON, and the support hand CUPS the
            // dominant hand rather than gripping the gun. Measured on the source rig's own
            // fingertips against the revolver mesh at the base pose: the dominant hand is on the
            // grip (0.02 .. 1.47 cm) while the support hand's thumb and index reach the weapon
            // (2.17 / 2.32 cm) and its middle, ring and pinky sit 4.07 .. 4.74 cm off. That is a
            // cup-and-saddle, and it is why the support finger gate on this weapon is scored
            // against the SOURCE row rather than against the dominant hand's grip-wrapping numbers.
            //
            // The seat is real and it must ship: the carrier reads BOTH seats to solve the
            // orientation, and HasSupportGrip = false is precisely what left the X18's and the
            // Heavy Shotgun's world weapons unplaced. Its standoff is 1.67 cm.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.015687f, -0.095114f, -0.042546f),

            // The two hands are stacked on one 7.6 cm grip baseline — the SHORTEST in the whole
            // set, shorter than the X18's 4.6 cm relative to the weapon's length. The 0.12 m
            // long-gun default would make the carrier decline forever. Lowered on the X18's terms
            // and only because this weapon also declares a fixed scale below: the guard exists to
            // protect the SCALE solve on a short baseline, and there is no scale solve here. The
            // rifles keep 0.12 m untouched.
            MinimumGripSeparation = 0.035f,

            // THE SPAN ORIENTS THIS WEAPON AND MUST NOT SIZE IT (§4.6.1, the X18 rule). Measured:
            // the palm span the authored hold produces on the body is 0.13707 m against a model
            // span of 0.07587 m, so a span-SOLVED scale would be 1.8065 and would ship a 0.6882 m
            // revolver — 25 % longer than the size Lawson playtested and accepted on 2026-07-09.
            //
            // THE FIXED SCALE IS DERIVED, AND IT PRESERVES THAT ACCEPTED SIZE EXACTLY. This weapon
            // has never had a landmark row, so its world size comes from WeaponVisuals' legacy
            // bounds fit, which makes the shipped world longest axis exactly
            // vanWorldLongest * WorldSizeFraction, independent of the model:
            //     accepted world longest = 1.3740 * 0.4    = 0.54960 m
            //     model longest (gun-local bounds z)       = 0.380955 m
            //     FixedVisualScale = 0.54960 / 0.380955    = 1.4427
            // (1.3740 m is the same vanWorldLongest the Heavy Shotgun's VisualLocalScale 1.5523
            // was chosen to reproduce when it left this path at WorldSizeFraction 1.0.) Declaring
            // it changes no pixel of the shipped weapon; it moves the number from a runtime fit the
            // carrier cannot see into a landmark the carrier can.
            //
            // DIAL, measured (Y4NGZRevolverThirdPersonContactProbe.MeasureAtVisualScale, exact
            // triangle-mesh distances in cm) if a live verdict wants the weapon larger. Bore yaw is
            // bit-identical (0.00 deg) at every row, because scale is applied about the pinned
            // dominant grip:
            //     scale    world     sup palm   dom palm   sup residual
            //     1.2000   0.4571 m    6.48       0.95        0.0460
            //     1.4427   0.5496 m    5.07       1.14        0.0276   SHIPS (accepted size)
            //     1.7000   0.6476 m    3.60       1.35        0.0081
            //     2.0000   0.7619 m    2.06       1.58        0.0147
            UsesFixedVisualScale = true,
            FixedVisualScale = 1.4427f,

            // The right hand holds the grip through fire and reload; the LEFT hand cups it and
            // leaves to work the reload. Anchor to the hand that never leaves.
            DominantHandCarries = true,

            // THE SOLVE RESIDUAL, MOVED ONTO THE SUPPORT HAND (#474, Lawson's 2026-09-28 decision 1:
            // keep the two-handed cup, tune it with an offset). The fixed scale above leaves the
            // model span at 0.075867 * 1.4427 = 0.109453 m against the authored 0.13707 m palm span,
            // so the support palm sits 0.027616 m past the model's support seat along the grip line
            // — the logged supportResidual=0.0276m (2026-09-28 playtest) and the "support hand below
            // the frame" in that video. In this frame that residual is
            //     unit(SupportGripPosition - DominantGripPosition) = (-0.438081, -0.896645, 0.064125)
            //     * 0.027616 / 1.4427                               = (-0.008386, -0.017164, 0.001227)
            // and translating the model by it lands the support seat on the left palm (residual
            // ~0). The cost is the same 2.76 cm on the dominant seat, mostly up the grip toward the
            // frame; the calibration line prints both residuals. Any fraction f of this vector
            // splits it as support (1 - f) * 2.76 cm / dominant f * 2.76 cm.
            ThirdPersonOffsetPosition = new Vector3(-0.008386f, -0.017164f, 0.001227f),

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
            // RE-SEATED 10.10 cm BACK ALONG THE SEAT LINE from the raw palm rule's
            // (-0.113435, 0.112850, 0.251519), and this is the Heavy Shotgun's stage-2 answer
            // (§4.6.1) reached for the same reason. The raw span is 0.36745 m; at this weapon's
            // accepted world scale that demands a 0.45292 m palm span, and NO two-handed hold on
            // this body reaches it — the authored hold produces 0.32839 m and Lethal Company's own
            // accepted `ShotgunHold` only 0.38296 m, so even the reference falls 7.0 cm short.
            // Solving the scale from the span instead would ship a 0.9963 m gun, 27 % short of a
            // size that is accepted and live.
            //
            // Sliding ALONG THE SEAT LINE (rather than along the part, as on the Heavy Shotgun's
            // pump) leaves the model grip AXIS bit-identical — measured 0.0000 deg — so stage 4
            // converges to exactly the same pose and no aim number moves:
            //     required model span = 0.32839 / 1.2326 = 0.26644 m
            //     slide               = 0.36745 - 0.26644 = 0.10101 m
            // z = 0.1676 is still well inside the barrel/body run (-0.0988 .. 1.0159). Its standoff
            // to the mesh is 4.47 cm against the raw seat's 4.05 — a palm CENTRE that floats, which
            // is the cost, and the shipped support fingertips (1.58 .. 3.90 cm) are still TIGHTER
            // than the dominant hand's (3.61 .. 7.62 cm), so §4.6.1's calibration rule passes with
            // room.
            HasSupportGrip = true,
            SupportGripPosition = new Vector3(-0.077458f, 0.069597f, 0.167627f),

            // 0.26644 m is well over the 0.12 m long-gun default, so the guard is UNCHANGED. This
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
            // THE RE-SEAT AND THE DECLARED SCALE AGREE, WHICH IS THE CHECK THAT MAKES BOTH
            // TRUSTWORTHY: after the re-seat, the span-SOLVED scale comes out 1.2323 against the
            // declared 1.2326 — 0.02 %, a 0.07 mm support residual — so the two independent routes
            // to this weapon's size land on the same number.
            //
            // DIAL, measured (Y4NGZFlamethrowerThirdPersonContactProbe.MeasureAtVisualScale, exact
            // triangle-mesh distances in cm). Bore yaw is bit-identical (0.02 deg) at every row,
            // because scale is applied about the pinned dominant grip:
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
            if (string.Equals(id, HeavyShotgunId, StringComparison.Ordinal))
                return HeavyShotgun;
            return null;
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

        /// <summary>True when the host came from the named visual root rather than a fallback. A
        /// false here plus a failing <see cref="MatchesAuthoredGeometry"/> is the signature of a prop
        /// whose landmarks will be in the wrong place.</summary>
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

        /// <summary>Compare a loaded prop's real extents against the geometry the landmarks were
        /// measured on. A mismatch means every landmark is silently in the wrong place, so callers
        /// should log once and fall back rather than emit effects at bad positions.</summary>
        internal static bool MatchesAuthoredGeometry(
            GameObject instance, WeaponLandmarks landmarks, float tolerance, out Vector3 measuredSize)
        {
            measuredSize = Vector3.zero;
            if (instance == null || landmarks == null)
                return false;

            Transform host = HostFor(instance, landmarks);
            if (host == null)
                return false;

            Renderer[] renderers = instance.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0)
                return false;

            bool any = false;
            Bounds local = new Bounds();
            foreach (Renderer renderer in renderers)
            {
                Mesh mesh = MeshOf(renderer);
                if (mesh == null)
                    continue;

                Bounds b = mesh.bounds;
                Vector3 c = b.center;
                Vector3 e = b.extents;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = c + new Vector3(
                        (i & 1) == 0 ? -e.x : e.x,
                        (i & 2) == 0 ? -e.y : e.y,
                        (i & 4) == 0 ? -e.z : e.z);
                    Vector3 p = host.InverseTransformPoint(renderer.transform.TransformPoint(corner));
                    if (!any) { local = new Bounds(p, Vector3.zero); any = true; }
                    else local.Encapsulate(p);
                }
            }

            if (!any)
                return false;

            measuredSize = local.size;
            Vector3 expected = landmarks.ModelBounds.size;
            return Mathf.Abs(measuredSize.x - expected.x) <= tolerance
                && Mathf.Abs(measuredSize.y - expected.y) <= tolerance
                && Mathf.Abs(measuredSize.z - expected.z) <= tolerance;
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

        private static Mesh MeshOf(Renderer renderer)
        {
            if (renderer == null)
                return null;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter != null && filter.sharedMesh != null)
                return filter.sharedMesh;
            SkinnedMeshRenderer skinned = renderer as SkinnedMeshRenderer;
            return skinned != null ? skinned.sharedMesh : null;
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
