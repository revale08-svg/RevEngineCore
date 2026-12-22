using System.Threading;

namespace Rev.EngineCore.Pulsar
{
    /// <summary>
    /// Latches "every ModAPI channel / runtime hook is installed for this session" so
    /// <c>Update()</c> stops re-checking lock-guarded hook flags on every frame.
    /// Game thread writes; <see cref="Reset"/> must run on session load, session unload, and dispose.
    /// </summary>
    internal sealed class HookBootstrapGate
    {
        private int _complete;

        public bool IsComplete
        {
            get { return Volatile.Read(ref _complete) != 0; }
        }

        public void Reset()
        {
            Volatile.Write(ref _complete, 0);
        }

        public bool TryComplete(
            bool enclosureRequired,
            bool enclosureHooked,
            bool atlasRequired,
            bool atlasHooked)
        {
            if ((!enclosureRequired || enclosureHooked)
                && (!atlasRequired || atlasHooked))
            {
                Volatile.Write(ref _complete, 1);
                return true;
            }

            return false;
        }
    }
}
