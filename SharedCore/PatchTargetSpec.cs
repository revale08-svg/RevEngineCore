using System.Reflection;

namespace Revale.Core.Layer2
{
    /// <summary>
    /// Framework-neutral descriptor for one SE 1.211 patch target consumed by BOTH
    /// Pulsar Harmony 2.4.2 and Torch PatchManager [PatchShim].
    /// </summary>
    public struct PatchTargetSpec
    {
        public readonly string Name;
        public readonly MethodBase Target;
        public readonly MethodInfo Prefix;
        public readonly MethodInfo Postfix;

        public PatchTargetSpec(string name, MethodBase target, MethodInfo prefix, MethodInfo postfix)
        {
            Name = name;
            Target = target;
            Prefix = prefix;
            Postfix = postfix;
        }
    }
}
