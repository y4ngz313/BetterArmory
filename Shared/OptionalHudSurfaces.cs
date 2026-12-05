using System;
using System.Collections.Generic;
using System.Reflection;

namespace Y4NGZUpgrades.UITheme
{
    /// <summary>
    /// Name-only bridge to Y4NGZCore's <c>HudSurfaceSlot</c> (1.0.12+). A HUD theme package
    /// restyles one of this plugin's views through its slot; while a slot is not themed the view
    /// draws its own stock look. Core is reached by reflection only and never referenced: without
    /// Core every handle is inert and the bridge logs one Info line, a Core without the slot API logs
    /// one warning, a Core that does not define a handle's surface logs one warning and leaves that
    /// handle inert, and a reflected call that throws logs one warning and leaves that handle inert. Members resolve
    /// once per lifetime and the enum arguments are boxed once. No Unity type is named here, so the
    /// net8 checks compile this file. It is compiled into Y4NGZUpgrades and Better Armory; Better
    /// Armory binds only <c>AmmoRow</c>, which every Core with the slot API defines, so the
    /// undefined-surface line cannot fire for it.
    /// </summary>
    internal static class OptionalHudSurfaces
    {
        // Core HudSurface values.
        internal const int TokenStrip = 18, Minimap = 19, AmmoRow = 20, PlayerMenu = 21;

        // A Core that predates this surface does not define it; the handle logs one warning and
        // stays inert, so the view keeps its stock placement.
        internal const int PerkStatus = 26;

        // Core HudMotionCue values.
        internal const int CueShow = 0, CueHide = 1, CueIntro = 2;

        private const string CoreTypePrefix = "Y4NGZCompany.Experience.UITheme.";
        private const string CoreAssemblySuffix = ", Y4NGZCore";

        private static readonly Func<string, Type> DefaultTypeResolver =
            typeName => Type.GetType(typeName, throwOnError: false);

        private static readonly List<OptionalHudSurfaceSlot> Handles = new List<OptionalHudSurfaceSlot>();

        private static bool _resolved;
        private static CoreSlotApi _api;
        private static Action _changedHandler;

        /// <summary>Test seam: resolves an assembly-qualified type name, or returns null.</summary>
        internal static Func<string, Type> TypeResolver = DefaultTypeResolver;

        /// <summary>Log seams; the plugin host points them at its logger.</summary>
        internal static Action<string> Info;
        internal static Action<string> Warn;

        /// <summary>True when Core's slot API resolved. Resolves once per lifetime, on first use.</summary>
        internal static bool Available => ResolveApi() != null;

        // The API of this lifetime, without resolving; a handle holding a Core slot resolved it.
        internal static CoreSlotApi CurrentApi => _api;

        /// <summary>
        /// One handle per view owner, kept for the plugin's lifetime: create it once (a static field)
        /// and rebind it to each new root. Never null; inert while Core's slot API is unavailable.
        /// </summary>
        internal static OptionalHudSurfaceSlot CreateSlot(int surface)
        {
            var handle = new OptionalHudSurfaceSlot(surface);
            Handles.Add(handle);
            return handle;
        }

        /// <summary>
        /// Unbinds every handle, restoring each view's stock look, removes the Changed handler and
        /// forgets the resolution. Handles stay usable: the next bind resolves again.
        /// </summary>
        internal static void Shutdown()
        {
            for (int i = 0; i < Handles.Count; i++)
                Handles[i].Release();

            CoreSlotApi api = _api;
            if (api != null && _changedHandler != null)
            {
                try { api.Changed.RemoveEventHandler(null, _changedHandler); }
                catch (Exception ex)
                {
                    Warn?.Invoke(Tag + "HudThemePackages.Changed could not be unfollowed at shutdown (" + Describe(ex)
                        + "); Core may keep calling this plugin's handler; check the Y4NGZCore version.");
                }
            }

            _changedHandler = null;
            _api = null;
            _resolved = false;
        }

        /// <summary>Test seam: <see cref="Shutdown"/>, then forget every handle and seam.</summary>
        internal static void ResetForTests()
        {
            Shutdown();
            Handles.Clear();
            TypeResolver = DefaultTypeResolver;
            Info = null;
            Warn = null;
        }

        internal static CoreSlotApi ResolveApi()
        {
            if (_resolved)
                return _api;

            _resolved = true;
            CoreSlotApi api = CoreSlotApi.Resolve(TypeResolver ?? DefaultTypeResolver, out string missing);
            if (api == null)
            {
                if (missing != null)
                    Warn?.Invoke("Y4NGZCore has no " + missing + "; HUD themes need Core 1.0.12+, so these views keep their stock look.");
                else
                    Info?.Invoke(Tag + "Y4NGZCore not found (HudSurfaceSlot unresolved); HUD themes are off and these views keep their stock look; install Y4NGZCore 1.0.12+ to theme them.");
                return null;
            }

            Action handler = OnPackagesChanged;
            try
            {
                api.Changed.AddEventHandler(null, handler);
            }
            catch (Exception ex)
            {
                Warn?.Invoke("HudThemePackages.Changed could not be followed (" + Describe(ex) + "); these views keep their stock look.");
                return null;
            }

            _changedHandler = handler;
            _api = api;
            return api;
        }

        internal static string Describe(Exception ex)
        {
            Exception cause = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
            return cause.GetType().Name + ": " + cause.Message;
        }

        /// <summary>Log line prefix naming the plugin whose copy of this file runs.</summary>
        internal static string Tag => "[" + typeof(OptionalHudSurfaces).Assembly.GetName().Name + ".HudSurfaces] ";

        /// <summary>True when Core itself is there: UiThemeState predates the slot API, so it tells an older Core from no Core.</summary>
        internal static bool CoreIsPresent(Func<string, Type> resolve)
        {
            return resolve(CoreTypePrefix + "UiThemeState" + CoreAssemblySuffix) != null;
        }

        private static void OnPackagesChanged()
        {
            for (int i = 0; i < Handles.Count; i++)
                Handles[i].SyncIfChanged();
        }

        /// <summary>The resolved members of Core's slot API; built only when every one exists.</summary>
        internal sealed class CoreSlotApi
        {
            // Core declares ten cues; a larger value is not a Core cue and plays nothing.
            private const int CueCapacity = 16;

            private readonly Type _surfaceType;
            private readonly Type _cueType;
            private readonly ConstructorInfo _constructor;
            private readonly MethodInfo _bind;
            private readonly MethodInfo _syncIfChanged;
            private readonly MethodInfo _refresh;
            private readonly MethodInfo _unbind;
            private readonly MethodInfo _isThemed;
            private readonly MethodInfo _attachment;
            private readonly MethodInfo _play;
            private readonly object[][] _cueArguments = new object[CueCapacity][];

            internal readonly EventInfo Changed;

            private CoreSlotApi(
                Type surfaceType,
                Type cueType,
                ConstructorInfo constructor,
                MethodInfo bind,
                MethodInfo syncIfChanged,
                MethodInfo refresh,
                MethodInfo unbind,
                MethodInfo isThemed,
                MethodInfo attachment,
                MethodInfo play,
                EventInfo changed)
            {
                _surfaceType = surfaceType;
                _cueType = cueType;
                _constructor = constructor;
                _bind = bind;
                _syncIfChanged = syncIfChanged;
                _refresh = refresh;
                _unbind = unbind;
                _isThemed = isThemed;
                _attachment = attachment;
                _play = play;
                Changed = changed;
            }

            /// <summary>
            /// Null when Core or a required member is missing. <paramref name="missing"/> names the
            /// first missing piece, or stays null when Core itself is absent (silent).
            /// </summary>
            internal static CoreSlotApi Resolve(Func<string, Type> resolve, out string missing)
            {
                missing = null;
                Type slotType = resolve(CoreTypePrefix + "HudSurfaceSlot" + CoreAssemblySuffix);
                if (slotType == null)
                {
                    if (CoreIsPresent(resolve))
                        missing = "HudSurfaceSlot";
                    return null;
                }

                Type surfaceType = resolve(CoreTypePrefix + "HudSurface" + CoreAssemblySuffix);
                Type cueType = resolve(CoreTypePrefix + "HudMotionCue" + CoreAssemblySuffix);
                Type packagesType = resolve(CoreTypePrefix + "HudThemePackages" + CoreAssemblySuffix);
                Type attachmentType = resolve(CoreTypePrefix + "HudSurfaceAttachment" + CoreAssemblySuffix);
                if (surfaceType == null || !surfaceType.IsEnum) { missing = "HudSurface"; return null; }
                if (cueType == null || !cueType.IsEnum) { missing = "HudMotionCue"; return null; }
                if (packagesType == null) { missing = "HudThemePackages"; return null; }
                if (attachmentType == null) { missing = "HudSurfaceAttachment"; return null; }

                const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public;
                ConstructorInfo constructor = slotType.GetConstructor(new[] { surfaceType });
                MethodInfo bind = FindSingleParameterMethod(slotType, "Bind");
                MethodInfo syncIfChanged = slotType.GetMethod("SyncIfChanged", instance, null, Type.EmptyTypes, null);
                MethodInfo refresh = slotType.GetMethod("Refresh", instance, null, Type.EmptyTypes, null);
                MethodInfo unbind = slotType.GetMethod("Unbind", instance, null, Type.EmptyTypes, null);
                PropertyInfo isThemedProperty = slotType.GetProperty("IsThemed", instance);
                PropertyInfo attachmentProperty = slotType.GetProperty("Attachment", instance);
                MethodInfo isThemed = isThemedProperty?.PropertyType == typeof(bool) ? isThemedProperty.GetGetMethod() : null;
                MethodInfo attachment = attachmentProperty != null && attachmentType.IsAssignableFrom(attachmentProperty.PropertyType)
                    ? attachmentProperty.GetGetMethod()
                    : null;
                MethodInfo play = attachmentType.GetMethod("Play", instance, null, new[] { cueType }, null);
                EventInfo changed = packagesType.GetEvent("Changed", BindingFlags.Static | BindingFlags.Public);

                if (constructor == null) missing = "HudSurfaceSlot(HudSurface)";
                else if (bind == null) missing = "HudSurfaceSlot.Bind";
                else if (syncIfChanged == null) missing = "HudSurfaceSlot.SyncIfChanged";
                else if (refresh == null) missing = "HudSurfaceSlot.Refresh";
                else if (unbind == null) missing = "HudSurfaceSlot.Unbind";
                else if (isThemed == null) missing = "HudSurfaceSlot.IsThemed";
                else if (attachment == null) missing = "HudSurfaceSlot.Attachment";
                else if (play == null || play.ReturnType != typeof(float)) missing = "HudSurfaceAttachment.Play(HudMotionCue)";
                else if (changed == null || changed.EventHandlerType != typeof(Action)) missing = "HudThemePackages.Changed";
                if (missing != null)
                    return null;

                return new CoreSlotApi(surfaceType, cueType, constructor, bind, syncIfChanged, refresh,
                    unbind, isThemed, attachment, play, changed);
            }

            internal object NewSlot(int surface)
            {
                return _constructor.Invoke(new[] { Enum.ToObject(_surfaceType, surface) });
            }

            internal bool DefinesSurface(int surface) => Enum.IsDefined(_surfaceType, Enum.ToObject(_surfaceType, surface));

            internal void Bind(object slot, object[] rootArgument) => _bind.Invoke(slot, rootArgument);

            internal void SyncIfChanged(object slot) => _syncIfChanged.Invoke(slot, null);

            internal void Refresh(object slot) => _refresh.Invoke(slot, null);

            internal void Unbind(object slot) => _unbind.Invoke(slot, null);

            internal bool IsThemed(object slot) => (bool)_isThemed.Invoke(slot, null);

            internal float Play(object slot, int cue)
            {
                object attachment = _attachment.Invoke(slot, null);
                if (attachment == null)
                    return 0f;

                object[] argument = CueArgument(cue);
                return argument == null ? 0f : (float)_play.Invoke(attachment, argument);
            }

            private object[] CueArgument(int cue)
            {
                if (cue < 0 || cue >= CueCapacity)
                    return null;

                object[] argument = _cueArguments[cue];
                if (argument != null)
                    return argument;

                object value = Enum.ToObject(_cueType, cue);
                if (!Enum.IsDefined(_cueType, value))
                    return null;

                argument = new[] { value };
                _cueArguments[cue] = argument;
                return argument;
            }

            private static MethodInfo FindSingleParameterMethod(Type type, string name)
            {
                MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == name && methods[i].GetParameters().Length == 1)
                        return methods[i];
                }

                return null;
            }
        }
    }

    /// <summary>
    /// One view's handle on a Core <c>HudSurfaceSlot</c>. Bind the view's root (a
    /// <c>UnityEngine.Transform</c>) when it is built, Refresh after changing its content, and
    /// Unbind before destroying it. Inert while Core's slot API is unavailable, while Core does not
    /// define its surface, and after a reflected call threw, until <see cref="OptionalHudSurfaces.Shutdown"/>:
    /// every call is then a no-op, <see cref="IsThemed"/> is false and <see cref="Play"/> returns 0.
    /// </summary>
    internal sealed class OptionalHudSurfaceSlot
    {
        private readonly object[] _rootArgument = new object[1];
        private object _slot;
        private bool _failed;

        internal OptionalHudSurfaceSlot(int surface)
        {
            Surface = surface;
        }

        /// <summary>The Core <c>HudSurface</c> value this handle binds.</summary>
        internal int Surface { get; }

        /// <summary>True while a theme renderer is attached to the bound view.</summary>
        internal bool IsThemed
        {
            get
            {
                OptionalHudSurfaces.CoreSlotApi api = LiveApi();
                if (api == null)
                    return false;

                try { return api.IsThemed(_slot); }
                catch (Exception ex) { Fail("IsThemed", ex); return false; }
            }
        }

        /// <summary>Binds the view rooted at <paramref name="root"/>; null unbinds and the same root does nothing.</summary>
        internal void Bind(object root)
        {
            if (root == null)
            {
                Unbind();
                return;
            }

            if (_failed)
                return;

            OptionalHudSurfaces.CoreSlotApi api = OptionalHudSurfaces.ResolveApi();
            if (api == null)
                return;

            // A Core that lacks this surface: nothing threw, so there is no exception to describe; the handle goes inert.
            if (_slot == null && !api.DefinesSurface(Surface))
            {
                _failed = true;
                OptionalHudSurfaces.Warn?.Invoke("Y4NGZCore has no HUD surface " + Surface
                    + "; that view keeps its stock look until Y4NGZCore is updated.");
                return;
            }

            try
            {
                if (_slot == null)
                    _slot = api.NewSlot(Surface);

                _rootArgument[0] = root;
                api.Bind(_slot, _rootArgument);
            }
            catch (Exception ex)
            {
                Fail("Bind", ex);
            }
            finally
            {
                _rootArgument[0] = null;
            }
        }

        /// <summary>Tells the attachment, if any, that the view's content or structure changed.</summary>
        internal void Refresh()
        {
            OptionalHudSurfaces.CoreSlotApi api = LiveApi();
            if (api == null)
                return;

            try { api.Refresh(_slot); }
            catch (Exception ex) { Fail("Refresh", ex); }
        }

        /// <summary>Disposes the attachment, restoring the stock view, and forgets the root.</summary>
        internal void Unbind()
        {
            OptionalHudSurfaces.CoreSlotApi api = LiveApi();
            if (api == null)
                return;

            try { api.Unbind(_slot); }
            catch (Exception ex) { Fail("Unbind", ex); }
        }

        /// <summary>Follows a theme change; the bridge calls it from Core's Changed event.</summary>
        internal void SyncIfChanged()
        {
            OptionalHudSurfaces.CoreSlotApi api = LiveApi();
            if (api == null)
                return;

            try { api.SyncIfChanged(_slot); }
            catch (Exception ex) { Fail("SyncIfChanged", ex); }
        }

        /// <summary>
        /// Plays the attachment's motion for <paramref name="cue"/> and returns its length in seconds;
        /// 0 means the view runs its own motion (inert, no attachment, or the call failed).
        /// </summary>
        internal float Play(int cue)
        {
            OptionalHudSurfaces.CoreSlotApi api = LiveApi();
            if (api == null)
                return 0f;

            try { return api.Play(_slot, cue); }
            catch (Exception ex) { Fail("Play", ex); return 0f; }
        }

        // Shutdown: unbind and start the next lifetime clean.
        internal void Release()
        {
            object slot = _slot;
            OptionalHudSurfaces.CoreSlotApi api = OptionalHudSurfaces.CurrentApi;
            _slot = null;
            _failed = false;
            if (slot == null || api == null)
                return;

            try { api.Unbind(slot); }
            catch (Exception ex)
            {
                OptionalHudSurfaces.Warn?.Invoke(OptionalHudSurfaces.Tag + "HUD theme slot for surface " + Surface
                    + " failed in Unbind at shutdown (" + OptionalHudSurfaces.Describe(ex)
                    + "); that view's theme attachment is dropped without release; check the Y4NGZCore version.");
            }
        }

        private OptionalHudSurfaces.CoreSlotApi LiveApi()
        {
            return _slot == null || _failed ? null : OptionalHudSurfaces.CurrentApi;
        }

        // One warning, then this handle is inert: the attachment is released so the view is stock.
        private void Fail(string operation, Exception ex)
        {
            object slot = _slot;
            _failed = true;
            _slot = null;
            OptionalHudSurfaces.Warn?.Invoke("HUD theme slot for surface " + Surface + " failed in " + operation
                + " (" + OptionalHudSurfaces.Describe(ex) + "); that view keeps its stock look.");

            OptionalHudSurfaces.CoreSlotApi api = OptionalHudSurfaces.CurrentApi;
            if (slot == null || api == null)
                return;

            try { api.Unbind(slot); }
            catch { /* the warning above already names this handle; the failed release is the same cause */ }
        }
    }
}
