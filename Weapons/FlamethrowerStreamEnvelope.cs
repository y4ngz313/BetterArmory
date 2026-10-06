using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Client presentation timing only. This state never authorizes fuel use or damage.</summary>
    internal struct FlamethrowerStreamEnvelope
    {
        internal const float DefaultAttackSeconds = 0.25f;
        internal const float DefaultReleaseSeconds = 1f;
        internal const float DefaultLightLumens = 900f;
        internal const float DefaultFlameBrightness = 0.4f;

        internal bool Firing { get; private set; }
        internal bool Active => Firing || _releasing;
        internal bool ShouldEmit => Firing || (_releasing && _elapsed < _emissionSeconds);
        internal float Intensity { get; private set; }
        internal float Emission { get; private set; }

        private bool _releasing;
        private float _elapsed;
        private float _releaseSeconds;
        private float _emissionSeconds;
        private float _releaseIntensity;

        internal void Start()
        {
            Firing = true;
            _releasing = false;
            Emission = Intensity;
        }

        internal bool Release(float seconds, float particleLifetime)
        {
            // Repeated replicated idle states must not restart a tail or postpone cleanup.
            if (!Firing)
                return false;
            Firing = false;
            _releaseIntensity = Intensity;
            _elapsed = 0f;
            float lifetime = Bounded(particleLifetime, 0.4f, 0f, 2f);
            _releaseSeconds = Math.Max(lifetime, Bounded(seconds, DefaultReleaseSeconds, 0.05f, 5f));
            // Leave enough time for the last emitted particle to finish its natural lifetime.
            _emissionSeconds = Math.Max(0f, _releaseSeconds - lifetime);
            _releasing = _releaseIntensity > 0f;
            Emission = ShouldEmit ? _releaseIntensity : 0f;
            return true;
        }

        internal void Tick(float deltaSeconds, float attackSeconds)
        {
            float delta = Bounded(deltaSeconds, 0f, 0f, float.MaxValue);
            if (Firing)
            {
                Intensity = Math.Min(1f, Intensity + delta /
                    Bounded(attackSeconds, DefaultAttackSeconds, 0.01f, 5f));
                Emission = Intensity;
            }
            else if (_releasing)
            {
                _elapsed = Math.Min(_releaseSeconds, _elapsed + delta);
                Intensity = _releaseIntensity * EaseOut(_elapsed / _releaseSeconds);
                Emission = ShouldEmit
                    ? _releaseIntensity * EaseOut(_elapsed / _emissionSeconds) : 0f;
                if (_elapsed >= _releaseSeconds)
                    Stop();
            }
        }

        internal void Stop() => this = default;

        private static float EaseOut(float t) => 1f - t * t * (3f - 2f * t);

        internal static float Bounded(float value, float fallback, float minimum, float maximum)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                value = fallback;
            return Math.Max(minimum, Math.Min(maximum, value));
        }
    }
}
