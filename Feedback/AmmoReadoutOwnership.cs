using System;
using System.Reflection;

namespace BetterArmory
{
    /// <summary>
    /// Y4NGZUI's <c>OwnsAmmoReadout</c>, bound once by name and read every frame. Only a public static
    /// <c>bool()</c> binds: a missing type or member, or any other shape (an older Y4NGZUI included),
    /// binds nothing and reads false. A read that throws answers false, and the first throw after each
    /// bind goes to the log callback. It uses System only, so the checks run it against stand-in types.
    /// </summary>
    internal sealed class AmmoReadoutOwnership
    {
        private readonly Action<string> _logFailure;
        private Func<bool> _owns;
        private bool _logged;

        internal AmmoReadoutOwnership(Action<string> logFailure) => _logFailure = logFailure;

        /// <summary>Bind <paramref name="provider"/>'s <paramref name="member"/>, replacing any earlier binding.</summary>
        internal void Bind(Type provider, string member)
        {
            MethodInfo method = provider?.GetMethod(member, BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
            _owns = method == null
                ? null
                : (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), method, throwOnBindFailure: false);
            _logged = false;
        }

        internal bool Read()
        {
            Func<bool> owns = _owns;
            if (owns == null)
                return false;

            try
            {
                return owns();
            }
            catch (Exception ex)
            {
                if (!_logged)
                {
                    _logged = true;
                    _logFailure?.Invoke(ex.GetBaseException().Message);
                }

                return false;
            }
        }

        internal void Clear()
        {
            _owns = null;
            _logged = false;
        }
    }
}
