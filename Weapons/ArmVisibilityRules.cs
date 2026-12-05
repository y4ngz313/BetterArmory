// Decides vanilla arms, Better Armory presentation, body arms and throw routing
// from the local view, FPV body visibility and held state, without Unity or runtime state.
// Compile-linked into verification/ArmVisibilityChecks.
using System;

namespace Y4NGZUpgrades.Weapons
{
    internal enum ArmViewMode { FirstPerson, DebugThirdPerson }
    internal enum ArmHeldState { None, Weapon, Throw }
    internal enum ArmOverride { Leave, Show, Hide }

    internal readonly struct ArmVisibilityInputs : IEquatable<ArmVisibilityInputs>
    {
        internal ArmVisibilityInputs(ArmViewMode view, bool fpvBodyShown, ArmHeldState held)
        {
            View = view;
            FpvBodyShown = fpvBodyShown;
            Held = held;
        }

        internal ArmViewMode View { get; }
        internal bool FpvBodyShown { get; }
        internal ArmHeldState Held { get; }

        public bool Equals(ArmVisibilityInputs other) =>
            View == other.View && FpvBodyShown == other.FpvBodyShown && Held == other.Held;

        public override bool Equals(object obj) => obj is ArmVisibilityInputs other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)View;
                hash = (hash * 397) ^ FpvBodyShown.GetHashCode();
                return (hash * 397) ^ (int)Held;
            }
        }

        public static bool operator ==(ArmVisibilityInputs left, ArmVisibilityInputs right) => left.Equals(right);
        public static bool operator !=(ArmVisibilityInputs left, ArmVisibilityInputs right) => !left.Equals(right);
    }

    internal readonly struct ArmVisibilityDecision : IEquatable<ArmVisibilityDecision>
    {
        internal ArmVisibilityDecision(ArmOverride vanillaFirstPersonArms, bool baFirstPersonPresentation,
            ArmOverride bodyArms, bool throwUsesBodyGesture, bool steerFirstPersonView)
        {
            VanillaFirstPersonArms = vanillaFirstPersonArms;
            BaFirstPersonPresentation = baFirstPersonPresentation;
            BodyArms = bodyArms;
            ThrowUsesBodyGesture = throwUsesBodyGesture;
            SteerFirstPersonView = steerFirstPersonView;
        }

        internal ArmOverride VanillaFirstPersonArms { get; }
        internal bool BaFirstPersonPresentation { get; }
        internal ArmOverride BodyArms { get; }
        internal bool ThrowUsesBodyGesture { get; }
        internal bool SteerFirstPersonView { get; }

        public bool Equals(ArmVisibilityDecision other) =>
            VanillaFirstPersonArms == other.VanillaFirstPersonArms &&
            BaFirstPersonPresentation == other.BaFirstPersonPresentation &&
            BodyArms == other.BodyArms &&
            ThrowUsesBodyGesture == other.ThrowUsesBodyGesture &&
            SteerFirstPersonView == other.SteerFirstPersonView;

        public override bool Equals(object obj) => obj is ArmVisibilityDecision other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)VanillaFirstPersonArms;
                hash = (hash * 397) ^ BaFirstPersonPresentation.GetHashCode();
                hash = (hash * 397) ^ (int)BodyArms;
                hash = (hash * 397) ^ ThrowUsesBodyGesture.GetHashCode();
                return (hash * 397) ^ SteerFirstPersonView.GetHashCode();
            }
        }

        public static bool operator ==(ArmVisibilityDecision left, ArmVisibilityDecision right) => left.Equals(right);
        public static bool operator !=(ArmVisibilityDecision left, ArmVisibilityDecision right) => !left.Equals(right);
    }

    internal static class ArmVisibilityRules
    {
        internal static ArmVisibilityDecision Decide(in ArmVisibilityInputs inputs)
        {
            if (inputs.Held == ArmHeldState.None)
                return new ArmVisibilityDecision(ArmOverride.Leave, false, ArmOverride.Leave, false, false);

            if (inputs.View == ArmViewMode.DebugThirdPerson)
                return new ArmVisibilityDecision(ArmOverride.Hide, false, ArmOverride.Show,
                    inputs.Held == ArmHeldState.Throw, inputs.FpvBodyShown);

            return new ArmVisibilityDecision(ArmOverride.Show, true, ArmOverride.Hide, false, inputs.FpvBodyShown);
        }

        internal static string Describe(in ArmVisibilityInputs inputs, in ArmVisibilityDecision decision)
        {
            string throwAnimation = inputs.Held != ArmHeldState.Throw
                ? "n/a"
                : decision.ThrowUsesBodyGesture ? "body-gesture" : "fp-pack";
            return $"view={inputs.View} fpv={(inputs.FpvBodyShown ? "shown" : "off")} held={inputs.Held} -> vanillaArms={decision.VanillaFirstPersonArms} baFp={(decision.BaFirstPersonPresentation ? "on" : "off")} bodyArms={decision.BodyArms} throw={throwAnimation} steerFpv={(decision.SteerFirstPersonView ? "yes" : "no")}";
        }
    }
}
