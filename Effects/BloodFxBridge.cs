using System;
using System.Reflection;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory.Effects
{
    /// <summary>
    /// Reflection bridge to Y4NGZBloodFX's creature-blood entry point (#266).
    ///
    /// <c>WeaponCreatureBlood</c> used to call <c>BloodFXCreatureBlood.PlayCreatureBleed</c>
    /// directly, which is a compile-time link to a Y4NGZ plugin this assembly deliberately does not
    /// reference. That call was ALREADY behind a Chainloader presence gate, because Y4NGZBloodFX is
    /// separately installable (Y4NGZCompany#393) — so this changes how the call is made, not when.
    /// The division of labour is unchanged: this side decides which creatures bleed, in what colour,
    /// from which point and how many pellets make one wound; the blood plugin decides how blood
    /// looks and how much of it the world holds.
    ///
    /// This is the declared cross-plugin bridge surface for this read (#267).
    ///
    /// Since BloodVFX 1.1.5 it also binds the creature-wound API (#765 W9-D2: a bone-parented gush,
    /// a per-cut slash and a body mark), and every per-cut entry point is a typed delegate made once
    /// in <see cref="Resolve"/>, so a cut calls BloodFX with no <c>object[]</c> and no boxing.
    /// BloodVFX 1.1.6 adds the creature-blood prewarm pair (#765 W10-1, <see cref="BindPrewarm"/>),
    /// which the round-start prewarm calls so the first chainsaw creature cut does not hitch.
    /// </summary>
    internal static class BloodFxBridge
    {
        private const string TypeName = "Y4NGZCompany.Experience.BloodFX.BloodFXCreatureBlood";
        private const string GibApiTypeName = "Y4NGZCompany.Experience.BloodFX.BloodFXGibApi";

        private static bool _resolved;
        /// <summary><c>IsAvailable</c>'s getter, bound once by <see cref="BindBleed"/> (#765 W9-D2:
        /// read on every chainsaw cut, so a typed delegate rather than a reflected, boxed read).</summary>
        private static Func<bool> _isAvailable;
        /// <summary><c>PlayCreatureBleed</c>, bound once by <see cref="BindBleed"/> (#765 W9-D2).</summary>
        private static Func<int, Vector3, Vector3, Color, int, float, bool> _playCreatureBleed;
        /// <summary>The wound API as <see cref="BindWounds"/> found it, or null when BloodFX itself
        /// was not found (#765 W9-D2).</summary>
        private static BloodFxWoundApi _woundApi;
        /// <summary><c>PrewarmCreatureBlood()</c>, bound once by <see cref="BindPrewarm"/> with its
        /// pair, or null before BloodVFX 1.1.6 (#765 W10-1).</summary>
        private static Func<bool> _prewarmCreatureBlood;
        /// <summary><c>IsCreatureBloodPrewarmed()</c>, bound with <see cref="_prewarmCreatureBlood"/>.</summary>
        private static Func<bool> _isCreatureBloodPrewarmed;
        /// <summary><c>BloodFXGibApi.IsBurntDeathAvailable</c> getter (optional; null on older BloodFX).</summary>
        private static Func<bool> _isBurntDeathAvailable;
        /// <summary><c>BloodFXGibApi.RequestBurntDeath(PlayerControllerB, string)</c> (optional; null on older BloodFX).</summary>
        private static Func<PlayerControllerB, string, bool> _requestBurntDeath;

        private const string WoundPoseTypeName = "Y4NGZCompany.Experience.BloodFX.BloodFXWoundPose";
        private const float FaultLogIntervalSeconds = 30f;
        private const string PluginAssemblyName = "Y4NGZBloodFX";

        private static readonly MethodInfo PoseAdapterInvoke =
            typeof(PoseAdapter).GetMethod("Invoke", BindingFlags.Public | BindingFlags.Instance);

        private static Type _woundPoseType;
        private static MethodInfo _beginCreatureStream;
        /// <summary>The tinted <c>BeginCreatureStream</c> (one more <see cref="Color"/>), or null on a
        /// BloodFX that predates it; the plain one is then the fallback.</summary>
        private static MethodInfo _beginTintedCreatureStream;
        private static MethodInfo _pulseCreatureStream;
        private static MethodInfo _endCreatureStream;
        private static string _streamsMissing;

        /// <summary>True when the blood plugin is installed, enabled, and its bundle loaded.</summary>
        internal static bool IsAvailable
        {
            get
            {
                Resolve();
                Func<bool> isAvailable = _isAvailable;
                if (isAvailable == null || _playCreatureBleed == null)
                    return false;

                try { return isAvailable(); }
                catch (Exception exception)
                {
                    LogFault("creature-blood", "IsAvailable", exception);
                    return false;
                }
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.PlayCreatureBleed</c>.</summary>
        internal static bool PlayCreatureBleed(
            int victimInstanceId,
            Vector3 point,
            Vector3 travel,
            Color tint,
            int contacts,
            float scale)
        {
            Resolve();
            Func<int, Vector3, Vector3, Color, int, float, bool> bleed = _playCreatureBleed;
            if (bleed == null)
                return false;

            try
            {
                return bleed(victimInstanceId, point, travel, tint, contacts, scale);
            }
            catch (Exception exception)
            {
                LogFault("creature-blood", "bleed", exception);
                return false;
            }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            Type type = null;
            bool pluginLoaded = false;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    pluginLoaded |= assembly.GetName().Name == PluginAssemblyName;
                    type = assembly.GetType(TypeName, throwOnError: false);
                    if (type != null)
                        break;
                }
                catch
                {
                }
            }

            // The facade type is missing: a loaded Y4NGZBloodFX assembly is a version mismatch, no
            // such assembly is the standalone install. The scan visits every assembly when no type is found.
            if (type == null)
            {
                if (pluginLoaded)
                {
                    Plugin.Log?.LogWarning(
                        "[BetterArmory.BloodFx] " + TypeName + " was not found although the " + PluginAssemblyName +
                        " assembly is loaded; creature blood draws nothing; check that Y4NGZBloodFX and Better Armory are compatible releases.");
                }

                return;
            }

            BindBleed(type, out _isAvailable, out _playCreatureBleed);
            string lacking = _isAvailable == null ? "IsAvailable" : null;
            if (_playCreatureBleed == null)
                lacking = AppendMissing(lacking, "PlayCreatureBleed");
            if (lacking != null)
            {
                Plugin.Log?.LogWarning(
                    "[BetterArmory.BloodFx] " + TypeName + " lacks " + lacking + " or has another signature; creature blood " +
                    "draws nothing this session; check that Y4NGZBloodFX and Better Armory are compatible releases.");
            }

            ResolveWounds(type);
            ResolveStreams(type);
            ResolvePrewarm(type);
            ResolveBurntDeath(type.Assembly);
        }

        /// <summary>Optional charred player death API on <c>BloodFXGibApi</c> (graceful no-op on older BloodFX).</summary>
        private static void ResolveBurntDeath(Assembly assembly)
        {
            if (assembly == null)
                return;

            Type gibApi = assembly.GetType(GibApiTypeName, throwOnError: false);
            if (gibApi == null)
                return;

            try
            {
                PropertyInfo prop = gibApi.GetProperty("IsBurntDeathAvailable", BindingFlags.Public | BindingFlags.Static);
                MethodInfo getter = prop != null ? prop.GetGetMethod() : null;
                if (getter != null)
                    _isBurntDeathAvailable = Delegate.CreateDelegate(typeof(Func<bool>), getter, throwOnBindFailure: false) as Func<bool>;
            }
            catch (Exception exception)
            {
                _isBurntDeathAvailable = null;
                LogBindFault("IsBurntDeathAvailable", exception);
            }

            _requestBurntDeath = BindStatic<Func<PlayerControllerB, string, bool>>(
                gibApi, "RequestBurntDeath", new[] { typeof(PlayerControllerB), typeof(string) });
        }

        /// <summary>True when BloodVFX exposes charred player death charring.</summary>
        internal static bool IsBurntDeathAvailable
        {
            get
            {
                Resolve();
                Func<bool> available = _isBurntDeathAvailable;
                if (available == null || _requestBurntDeath == null)
                    return false;
                try { return available(); }
                catch (Exception exception)
                {
                    LogFault("burnt-death", "IsBurntDeathAvailable", exception);
                    return false;
                }
            }
        }

        /// <summary>Mirrors <c>BloodFXGibApi.RequestBurntDeath(victim, sourceKey)</c>; safe no-op when absent.</summary>
        internal static bool RequestBurntDeath(PlayerControllerB victim, string sourceKey)
        {
            if (victim == null)
                return false;
            Resolve();
            Func<PlayerControllerB, string, bool> call = _requestBurntDeath;
            if (call == null)
                return false;
            try
            {
                return call(victim, sourceKey);
            }
            catch (Exception exception)
            {
                LogFault("burnt-death", "RequestBurntDeath", exception);
                return false;
            }
        }

        /// <summary>
        /// The sustained-stream entry points (BloodVFX 1.1.1 and later). Optional: BloodFX 1.0.1
        /// does not have them, which is normal, so a miss costs one Debug line per session and
        /// nothing else, and is kept for <see cref="StreamsMissing"/>. Exact-signature lookups, the
        /// same assembly as <c>PlayCreatureBleed</c>.
        /// </summary>
        private static void ResolveStreams(Type type)
        {
            string missing = null;

            Type woundPose = type.Assembly.GetType(WoundPoseTypeName, throwOnError: false);
            if (woundPose == null || !typeof(Delegate).IsAssignableFrom(woundPose))
            {
                woundPose = null;
                missing = "BloodFXWoundPose";
            }

            MethodInfo begin = null;
            MethodInfo beginTinted = null;
            if (woundPose != null)
            {
                begin = type.GetMethod(
                    "BeginCreatureStream",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(int), typeof(Transform), woundPose, typeof(float), typeof(string) },
                    null);
                if (begin == null || begin.ReturnType != typeof(bool))
                {
                    begin = null;
                    missing = AppendMissing(missing, "BeginCreatureStream");
                }

                beginTinted = type.GetMethod(
                    "BeginCreatureStream",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(int), typeof(Transform), woundPose, typeof(float), typeof(string), typeof(Color) },
                    null);
                if (beginTinted != null && beginTinted.ReturnType != typeof(bool))
                    beginTinted = null;
            }

            MethodInfo pulse = type.GetMethod(
                "PulseCreatureStream",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(int), typeof(float) },
                null);
            if (pulse == null)
                missing = AppendMissing(missing, "PulseCreatureStream");

            MethodInfo end = type.GetMethod(
                "EndCreatureStream",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(int), typeof(string) },
                null);
            if (end == null)
                missing = AppendMissing(missing, "EndCreatureStream");

            if (missing != null)
            {
                _streamsMissing = missing;
                Plugin.Log?.LogDebug(
                    "[BetterArmory] BloodFX creature streams unavailable (missing: " + missing +
                    "); the chainsaw uses the contact burst only. Expected on BloodFX 1.0.1.");
                return;
            }

            _woundPoseType = woundPose;
            _beginCreatureStream = begin;
            _beginTintedCreatureStream = beginTinted;
            _pulseCreatureStream = pulse;
            _endCreatureStream = end;
        }

        private static string AppendMissing(string missing, string name)
        {
            return missing == null ? name : missing + ", " + name;
        }

        /// <summary>
        /// Binds the per-cut 1.0 entry points, <c>IsAvailable</c>'s getter and
        /// <c>PlayCreatureBleed</c>, to typed delegates by exact signature (#765 W9-D2): both run on
        /// every chainsaw cut, so a call is one delegate invoke with no <c>object[]</c> and no boxing.
        /// Never throws: a member that is absent, non-public, an instance member or another
        /// shape comes back null, and a fault while binding is logged once per member and reads
        /// null too. True when both bound.
        /// </summary>
        internal static bool BindBleed(
            Type facade,
            out Func<bool> isAvailable,
            out Func<int, Vector3, Vector3, Color, int, float, bool> bleed)
        {
            isAvailable = null;
            bleed = null;
            if (facade == null)
                return false;

            try
            {
                PropertyInfo property = facade.GetProperty("IsAvailable", BindingFlags.Public | BindingFlags.Static);
                MethodInfo getter = property != null ? property.GetGetMethod() : null;
                if (getter != null)
                    isAvailable = Delegate.CreateDelegate(typeof(Func<bool>), getter, throwOnBindFailure: false) as Func<bool>;
            }
            catch (Exception exception)
            {
                isAvailable = null;
                LogBindFault("IsAvailable", exception);
            }

            bleed = BindStatic<Func<int, Vector3, Vector3, Color, int, float, bool>>(
                facade,
                "PlayCreatureBleed",
                new[] { typeof(int), typeof(Vector3), typeof(Vector3), typeof(Color), typeof(int), typeof(float) });
            return isAvailable != null && bleed != null;
        }

        /// <summary>
        /// Binds the BloodVFX 1.1.5 wound API on <paramref name="facade"/> (#765 W9-D2): five public
        /// static members, each looked up by its exact parameter list (the facade doc's binding
        /// recipe) and then made into its typed delegate, so a wrong return type reads as missing
        /// too. Never throws: a null facade leaves every member missing, and a fault while binding
        /// one member is logged once per member and leaves that member missing.
        /// </summary>
        internal static BloodFxWoundApi BindWounds(Type facade)
        {
            Func<int, Transform, Vector3, Vector3, Color, float, string, bool> begin =
                BindStatic<Func<int, Transform, Vector3, Vector3, Color, float, string, bool>>(
                    facade,
                    "BeginCreatureWound",
                    new[]
                    {
                        typeof(int), typeof(Transform), typeof(Vector3), typeof(Vector3),
                        typeof(Color), typeof(float), typeof(string)
                    });
            Action<int, float, Vector3> pulse = BindStatic<Action<int, float, Vector3>>(
                facade, "PulseCreatureWound", new[] { typeof(int), typeof(float), typeof(Vector3) });
            Func<int, Vector3, Vector3, Color, float, bool> slash =
                BindStatic<Func<int, Vector3, Vector3, Color, float, bool>>(
                    facade,
                    "PlayCreatureSlash",
                    new[] { typeof(int), typeof(Vector3), typeof(Vector3), typeof(Color), typeof(float) });
            Action<int, string> end = BindStatic<Action<int, string>>(
                facade, "EndCreatureWound", new[] { typeof(int), typeof(string) });
            Func<int, Transform, Vector3, Vector3, Color, float, string, GameObject> mark =
                BindStatic<Func<int, Transform, Vector3, Vector3, Color, float, string, GameObject>>(
                    facade,
                    "PlaceCreatureBodyMark",
                    new[]
                    {
                        typeof(int), typeof(Transform), typeof(Vector3), typeof(Vector3),
                        typeof(Color), typeof(float), typeof(string)
                    });

            string missing = null;
            if (begin == null)
                missing = AppendMissing(missing, "BeginCreatureWound");
            if (pulse == null)
                missing = AppendMissing(missing, "PulseCreatureWound");
            if (slash == null)
                missing = AppendMissing(missing, "PlayCreatureSlash");
            if (end == null)
                missing = AppendMissing(missing, "EndCreatureWound");
            if (mark == null)
                missing = AppendMissing(missing, "PlaceCreatureBodyMark");
            return new BloodFxWoundApi(begin, pulse, slash, end, mark, missing ?? string.Empty);
        }

        /// <summary>
        /// Binds the BloodVFX 1.1.6 creature-blood prewarm pair on <paramref name="facade"/> (#765
        /// W10-1): <c>bool PrewarmCreatureBlood()</c> and <c>bool IsCreatureBloodPrewarmed()</c>,
        /// public static methods with no parameters, each looked up by that exact empty parameter
        /// list and made into a <c>Func&lt;bool&gt;</c>. Never throws: a member that is
        /// absent, non-public, an instance member, a property or another shape comes back null, and a
        /// fault while binding is logged once per member and reads null too. True when both bound.
        /// </summary>
        internal static bool BindPrewarm(Type facade, out Func<bool> prewarm, out Func<bool> isPrewarmed)
        {
            prewarm = BindStatic<Func<bool>>(facade, "PrewarmCreatureBlood", Type.EmptyTypes);
            isPrewarmed = BindStatic<Func<bool>>(facade, "IsCreatureBloodPrewarmed", Type.EmptyTypes);
            return prewarm != null && isPrewarmed != null;
        }

        /// <summary>One public static method of <paramref name="facade"/> with exactly
        /// <paramref name="parameters"/>, as a <typeparamref name="TDelegate"/> (#765 W9-D2); null
        /// when the facade is null, the method is absent or another shape, or binding faults.</summary>
        private static TDelegate BindStatic<TDelegate>(Type facade, string name, Type[] parameters)
            where TDelegate : Delegate
        {
            if (facade == null)
                return null;

            try
            {
                MethodInfo method = facade.GetMethod(
                    name, BindingFlags.Public | BindingFlags.Static, null, parameters, null);
                return method == null
                    ? null
                    : Delegate.CreateDelegate(typeof(TDelegate), method, throwOnBindFailure: false) as TDelegate;
            }
            catch (Exception exception)
            {
                LogBindFault(name, exception);
                return null;
            }
        }

        /// <summary>
        /// The wound entry points (BloodVFX 1.1.5 and later, #765 W9-D2). Optional like the streams:
        /// an older BloodFX lacks them, which is normal, so a miss costs one Debug line per session,
        /// is kept for <see cref="WoundApiMissing"/>, and the chainsaw falls back to the stream.
        /// </summary>
        private static void ResolveWounds(Type type)
        {
            BloodFxWoundApi api = BindWounds(type);
            _woundApi = api;
            if (!api.Complete)
            {
                Plugin.Log?.LogDebug(
                    "[BetterArmory] BloodFX creature wounds unavailable (missing: " + api.Missing +
                    "); the chainsaw falls back to the creature stream. Expected before BloodVFX 1.1.5.");
            }
        }

        /// <summary>
        /// The creature-blood prewarm pair (BloodVFX 1.1.6 and later, #765 W10-1). Optional and
        /// independent of the bleed, wound and stream groups: an older BloodFX lacks it, which is
        /// normal, so a miss costs one Debug line per session and the first creature cut warms
        /// BloodFX's effects itself. Kept only when both members bound.
        /// </summary>
        private static void ResolvePrewarm(Type type)
        {
            if (BindPrewarm(type, out Func<bool> prewarm, out Func<bool> isPrewarmed))
            {
                _prewarmCreatureBlood = prewarm;
                _isCreatureBloodPrewarmed = isPrewarmed;
                return;
            }

            string missing = prewarm == null ? "PrewarmCreatureBlood" : null;
            if (isPrewarmed == null)
                missing = AppendMissing(missing, "IsCreatureBloodPrewarmed");
            Plugin.Log?.LogDebug(
                "[BetterArmory] BloodFX creature-blood prewarm unavailable (missing: " + missing +
                "); the first creature cut warms BloodFX's blood. Expected before BloodVFX 1.1.6.");
        }

        /// <summary>
        /// Carries a Better Armory pose delegate into BloodFX's <c>BloodFXWoundPose</c>: the bound
        /// <see cref="Invoke"/> method has the delegate's exact shape, so no BloodFX type appears in
        /// any Better Armory signature.
        /// </summary>
        private sealed class PoseAdapter
        {
            private readonly ChainsawSprayPose _pose;

            internal PoseAdapter(ChainsawSprayPose pose)
            {
                _pose = pose;
            }

            /// <summary>Matches <c>bool BloodFXWoundPose(out Vector3, out Vector3)</c>.</summary>
            public bool Invoke(out Vector3 origin, out Vector3 direction)
            {
                if (_pose == null)
                {
                    origin = default;
                    direction = default;
                    return false;
                }

                return _pose(out origin, out direction);
            }
        }

        /// <summary>True when BloodFX exposes all three creature-stream calls and the pose delegate.</summary>
        internal static bool StreamsAvailable
        {
            get
            {
                Resolve();
                return _beginCreatureStream != null;
            }
        }

        /// <summary>The stream API names this BloodFX lacks (a version or signature mismatch), or
        /// null when it has them all or BloodFX itself was not found.</summary>
        internal static string StreamsMissing
        {
            get
            {
                Resolve();
                return _streamsMissing;
            }
        }

        /// <summary>True when this BloodFX's stream takes a colour (the tinted
        /// <c>BeginCreatureStream</c>); false means streams draw the bundle's authored red.</summary>
        internal static bool StreamTintAvailable
        {
            get
            {
                Resolve();
                return _beginCreatureStream != null && _beginTintedCreatureStream != null;
            }
        }

        /// <summary>
        /// Mirrors <c>BloodFXCreatureBlood.BeginCreatureStream</c>: the tinted overload when this
        /// BloodFX has it, otherwise the plain one, which ignores <paramref name="tint"/>.
        /// <paramref name="tint"/> follows BloodFX's alpha sentinel (<see cref="Color.clear"/> is the
        /// authored colour), as <see cref="PlayCreatureBleed"/>'s does. False when the API is
        /// missing, an argument is null, BloodFX declines, or it throws.
        /// </summary>
        internal static bool BeginCreatureStream(
            int key, Transform sourceRoot, ChainsawSprayPose pose, float scale, string label, Color tint)
        {
            Resolve();
            if (_beginCreatureStream == null || sourceRoot == null || pose == null)
                return false;

            try
            {
                Delegate woundPose = Delegate.CreateDelegate(
                    _woundPoseType, new PoseAdapter(pose), PoseAdapterInvoke);
                object result = _beginTintedCreatureStream != null
                    ? _beginTintedCreatureStream.Invoke(null, new object[] { key, sourceRoot, woundPose, scale, label, tint })
                    : _beginCreatureStream.Invoke(null, new object[] { key, sourceRoot, woundPose, scale, label });
                return result is bool opened && opened;
            }
            catch (Exception exception)
            {
                LogFault("creature-stream", "begin", exception);
                return false;
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.PulseCreatureStream</c>; a no-op when unavailable.</summary>
        internal static void PulseCreatureStream(int key, float intensity)
        {
            Resolve();
            if (_pulseCreatureStream == null || _beginCreatureStream == null)
                return;

            try
            {
                _pulseCreatureStream.Invoke(null, new object[] { key, intensity });
            }
            catch (Exception exception)
            {
                LogFault("creature-stream", "pulse", exception);
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.EndCreatureStream</c>; never throws.</summary>
        internal static void EndCreatureStream(int key, string reason)
        {
            Resolve();
            if (_endCreatureStream == null || _beginCreatureStream == null)
                return;

            try
            {
                _endCreatureStream.Invoke(null, new object[] { key, reason });
            }
            catch (Exception exception)
            {
                LogFault("creature-stream", "end", exception);
            }
        }

        /// <summary>
        /// One warning per <see cref="FaultLogIntervalSeconds"/> per area at most: a faulting BloodFX
        /// is called on every cut or pulse. Each area has its own clock, so a faulting stream does not
        /// hide a faulting wound. The stack goes to Debug.
        /// </summary>
        private static void LogFault(string area, string call, Exception exception)
        {
            if (!LogGate.Every("BetterArmory.BloodFx.fault:" + area, FaultLogIntervalSeconds))
                return;

            Exception inner = exception is TargetInvocationException && exception.InnerException != null
                ? exception.InnerException
                : exception;
            Plugin.Log?.LogWarning(
                $"[BetterArmory] {area} bridge ({call}) threw: {inner.GetType().Name}: {inner.Message}");
            Plugin.Log?.LogDebug(inner.ToString());
        }

        /// <summary>One warning per session per member when binding it throws, which the binders
        /// otherwise report only as a missing member.</summary>
        private static void LogBindFault(string member, Exception exception)
        {
            if (!LogGate.Once("BetterArmory.BloodFx.bind:" + member, LogScope.Session))
                return;

            Plugin.Log?.LogWarning(
                $"[BetterArmory.BloodFx] Binding BloodFXCreatureBlood.{member} threw {exception.GetType().Name}: " +
                $"{exception.Message}; that creature-blood call is unavailable this session; " +
                "check that Y4NGZBloodFX and Better Armory are compatible releases.");
            Plugin.Log?.LogDebug(exception.ToString());
        }

        /// <summary>The wound API when this BloodFX has all five members, else null (#765 W9-D2).</summary>
        private static BloodFxWoundApi BoundWoundApi()
        {
            Resolve();
            BloodFxWoundApi api = _woundApi;
            return api != null && api.Complete ? api : null;
        }

        /// <summary>True when BloodFX exposes all five creature-wound calls (BloodVFX 1.1.5 and
        /// later, #765 W9-D2).</summary>
        internal static bool HasWoundApi
        {
            get { return BoundWoundApi() != null; }
        }

        /// <summary>The wound API names this BloodFX lacks (a version or signature mismatch), or null
        /// when it has them all or BloodFX itself was not found, as <see cref="StreamsMissing"/>
        /// (#765 W9-D2).</summary>
        internal static string WoundApiMissing
        {
            get
            {
                Resolve();
                BloodFxWoundApi api = _woundApi;
                return api != null && !api.Complete ? api.Missing : null;
            }
        }

        /// <summary>
        /// Mirrors <c>BloodFXCreatureBlood.BeginCreatureWound</c> (#765 W9-D2): a gush parented to
        /// <paramref name="anchor"/> at <paramref name="localPoint"/>, throwing along
        /// <paramref name="localDirection"/> (both anchor-local). <paramref name="tint"/> follows
        /// BloodFX's alpha sentinel (<see cref="Color.clear"/> is the authored red). False when the
        /// wound API is missing, the anchor is null, BloodFX declines, or it throws.
        /// </summary>
        internal static bool BeginCreatureWound(
            int key, Transform anchor, Vector3 localPoint, Vector3 localDirection, Color tint, float scale, string label)
        {
            BloodFxWoundApi api = BoundWoundApi();
            if (api == null || anchor == null)
                return false;

            try
            {
                return api.Begin(key, anchor, localPoint, localDirection, tint, scale, label);
            }
            catch (Exception exception)
            {
                LogFault("creature-wound", "begin", exception);
                return false;
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.PulseCreatureWound</c> (#765 W9-D2): keep-alive
        /// and gush replay, plus a slash along the world-space <paramref name="cutDirection"/> (zero
        /// is none); a no-op when the wound API is missing.</summary>
        internal static void PulseCreatureWound(int key, float intensity, Vector3 cutDirection)
        {
            BloodFxWoundApi api = BoundWoundApi();
            if (api == null)
                return;

            try
            {
                api.Pulse(key, intensity, cutDirection);
            }
            catch (Exception exception)
            {
                LogFault("creature-wound", "pulse", exception);
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.PlayCreatureSlash</c> (#765 W9-D2): one slash at a
        /// world point and direction, <paramref name="key"/> being only its rate-limit key. False
        /// when the wound API is missing, BloodFX declines, or it throws.</summary>
        internal static bool PlayCreatureSlash(int key, Vector3 point, Vector3 direction, Color tint, float scale)
        {
            BloodFxWoundApi api = BoundWoundApi();
            if (api == null)
                return false;

            try
            {
                return api.Slash(key, point, direction, tint, scale);
            }
            catch (Exception exception)
            {
                LogFault("creature-wound", "slash", exception);
                return false;
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.EndCreatureWound</c> (#765 W9-D2); never throws.</summary>
        internal static void EndCreatureWound(int key, string reason)
        {
            BloodFxWoundApi api = BoundWoundApi();
            if (api == null)
                return;

            try
            {
                api.End(key, reason);
            }
            catch (Exception exception)
            {
                LogFault("creature-wound", "end", exception);
            }
        }

        /// <summary>
        /// Mirrors <c>BloodFXCreatureBlood.PlaceCreatureBodyMark</c> (#765 W9-D2): one body decal
        /// parented to <paramref name="anchor"/> at <paramref name="worldSurface"/>, projecting along
        /// <paramref name="worldDirection"/> (the blow's travel into the body). The projector, or
        /// null when the wound API is missing, the anchor is null, BloodFX places nothing, or it
        /// throws.
        /// </summary>
        internal static GameObject PlaceCreatureBodyMark(
            int key, Transform anchor, Vector3 worldSurface, Vector3 worldDirection, Color tint, float scale, string label)
        {
            BloodFxWoundApi api = BoundWoundApi();
            if (api == null || anchor == null)
                return null;

            try
            {
                return api.Mark(key, anchor, worldSurface, worldDirection, tint, scale, label);
            }
            catch (Exception exception)
            {
                LogFault("creature-wound", "mark", exception);
                return null;
            }
        }

        /// <summary>True when this BloodFX has the creature-blood prewarm pair (BloodVFX 1.1.6 and
        /// later, #765 W10-1).</summary>
        internal static bool HasCreatureBloodPrewarm
        {
            get
            {
                Resolve();
                return _prewarmCreatureBlood != null;
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.PrewarmCreatureBlood</c> (#765 W10-1): true when
        /// BloodFX scheduled, is running or finished its creature-blood prewarm; false when its blood
        /// is off or its assets are unavailable, before BloodVFX 1.1.6 (a no-op), or when it throws.</summary>
        internal static bool PrewarmCreatureBlood()
        {
            Resolve();
            return CallPrewarm(_prewarmCreatureBlood, "prewarm");
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.IsCreatureBloodPrewarmed</c> (#765 W10-1): true
        /// once everything BloodFX's current plan needs is warm; false before BloodVFX 1.1.6 or when
        /// it throws.</summary>
        internal static bool IsCreatureBloodPrewarmed()
        {
            Resolve();
            return CallPrewarm(_isCreatureBloodPrewarmed, "is-prewarmed");
        }

        /// <summary>One prewarm-pair call (#765 W10-1): false with nothing called when
        /// <paramref name="call"/> is unbound, false and a rate-limited warning when BloodFX throws,
        /// else BloodFX's answer.</summary>
        internal static bool CallPrewarm(Func<bool> call, string label)
        {
            if (call == null)
                return false;

            try
            {
                return call();
            }
            catch (Exception exception)
            {
                LogFault("creature-blood prewarm", label, exception);
                return false;
            }
        }
    }

    /// <summary>
    /// The BloodVFX 1.1.5 creature-wound API as typed delegates (#765 W9-D2), made once by
    /// <see cref="BloodFxBridge.BindWounds"/>. A member this BloodFX lacks, or has in another shape,
    /// is null and named in <see cref="Missing"/>; the bridge calls none of them unless
    /// <see cref="Complete"/>.
    /// </summary>
    internal sealed class BloodFxWoundApi
    {
        /// <summary><c>bool BeginCreatureWound(int, Transform, Vector3, Vector3, Color, float, string)</c>.</summary>
        internal readonly Func<int, Transform, Vector3, Vector3, Color, float, string, bool> Begin;
        /// <summary><c>void PulseCreatureWound(int, float, Vector3)</c>.</summary>
        internal readonly Action<int, float, Vector3> Pulse;
        /// <summary><c>bool PlayCreatureSlash(int, Vector3, Vector3, Color, float)</c>.</summary>
        internal readonly Func<int, Vector3, Vector3, Color, float, bool> Slash;
        /// <summary><c>void EndCreatureWound(int, string)</c>.</summary>
        internal readonly Action<int, string> End;
        /// <summary><c>GameObject PlaceCreatureBodyMark(int, Transform, Vector3, Vector3, Color, float, string)</c>.</summary>
        internal readonly Func<int, Transform, Vector3, Vector3, Color, float, string, GameObject> Mark;
        /// <summary>"" when all five bound, else the missing member names, comma separated.</summary>
        internal readonly string Missing;

        internal BloodFxWoundApi(
            Func<int, Transform, Vector3, Vector3, Color, float, string, bool> begin,
            Action<int, float, Vector3> pulse,
            Func<int, Vector3, Vector3, Color, float, bool> slash,
            Action<int, string> end,
            Func<int, Transform, Vector3, Vector3, Color, float, string, GameObject> mark,
            string missing)
        {
            Begin = begin;
            Pulse = pulse;
            Slash = slash;
            End = end;
            Mark = mark;
            Missing = missing ?? string.Empty;
        }

        /// <summary>True when all five members bound.</summary>
        internal bool Complete => Missing.Length == 0;
    }
}
