using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Xml;

namespace Revale.Core.Layer2
{
    internal sealed class EngineHookConfig
    {
        internal bool StrictIlHashPin { get; private set; }
        internal bool EnableRoute3VoxelCompaction { get; private set; } = true;
        internal bool EnableRoute3AGc { get; private set; } = true;
        internal bool EnableRoute3BMmap { get; private set; } = true;
        internal bool EnablePhysicsPrefetch { get; private set; } = true;
        internal bool EnableClipmapPatch { get; private set; } = true;
        internal bool EnableMpInterpolation { get; private set; } = true;
        internal bool EnableVoxelCompaction { get; private set; } = true;
        internal int PlanetCacheMaxMB { get; private set; } = 1024;
        internal int PlanetCacheMaxAgeDays { get; private set; } = 30;
        private readonly Dictionary<string, string> _pins = new Dictionary<string, string>(StringComparer.Ordinal);

        internal string GetPin(string hook)
        {
            return _pins.TryGetValue(hook, out string pin) ? pin : null;
        }

        internal static EngineHookConfig Load(string path, Action<string> warn)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    var doc = new XmlDocument { XmlResolver = null };
                    using (var reader = XmlReader.Create(stream))
                        doc.Load(reader);
                    var root = doc.DocumentElement;
                    if (root == null || root.Name != "EngineHooks")
                        throw new FormatException("Expected <EngineHooks>.");
                    var config = new EngineHookConfig
                    {
                        StrictIlHashPin = ReadFlag(root, nameof(StrictIlHashPin), false, warn),
                        EnableRoute3VoxelCompaction = ReadFlag(root, nameof(EnableRoute3VoxelCompaction), true, warn),
                        EnableRoute3AGc = ReadFlag(root, "EnableRoute3AGc", true, warn),
                        EnableRoute3BMmap = ReadFlag(root, "EnableRoute3BMmap", true, warn),
                        EnablePhysicsPrefetch = ReadFlag(root, "EnablePhysicsPrefetch", true, warn),
                        EnableClipmapPatch = ReadFlag(root, "EnableClipmapPatch", true, warn),
                        EnableMpInterpolation = ReadFlag(root, "EnableMpInterpolation", true, warn),
                        EnableVoxelCompaction = ReadFlag(root, "EnableVoxelCompaction", true, warn),
                        PlanetCacheMaxMB = ReadInt(root, "PlanetCacheMaxMB", 1024, warn),
                        PlanetCacheMaxAgeDays = ReadInt(root, "PlanetCacheMaxAgeDays", 30, warn)
                    };
                    foreach (XmlElement pin in root.SelectNodes("Pin"))
                        config._pins.Add(pin.GetAttribute("Hook"), pin.GetAttribute("Sha256"));
                    return config;
                }
            }
            catch (FileNotFoundException) { return new EngineHookConfig(); }
            catch (DirectoryNotFoundException) { return new EngineHookConfig(); }
            catch (Exception ex)
            {
                warn("Engine hook config unreadable; Route 3B/3C hooks will fail closed: " + ex.Message);
                return new EngineHookConfig 
                { 
                    StrictIlHashPin = true, 
                    EnableRoute3VoxelCompaction = false,
                    EnableRoute3AGc = true,
                    EnableRoute3BMmap = true,
                    EnablePhysicsPrefetch = true,
                    EnableClipmapPatch = true,
                    EnableMpInterpolation = true,
                    EnableVoxelCompaction = true,
                    PlanetCacheMaxMB = 1024,
                    PlanetCacheMaxAgeDays = 30 
                };
            }
        }

        private static bool ReadFlag(XmlElement root, string name, bool defaultValue, Action<string> warn)
        {
            if (!root.HasAttribute(name)) 
                return defaultValue;
            string attr = root.GetAttribute(name);
            if (string.Equals(attr, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "on", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "enabled", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(attr, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "no", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "disabled", StringComparison.OrdinalIgnoreCase))
                return false;
            warn("Invalid boolean value '" + attr + "' for attribute '" + name + "'; using default " + defaultValue + ".");
            return defaultValue;
        }
        private static int ReadInt(XmlElement root, string name, int defaultValue, Action<string> warn)
        {
            if (!root.HasAttribute(name))
                return defaultValue;
            string attr = root.GetAttribute(name);
            if (int.TryParse(attr, out int value) && value > 0)
                return value;
            warn("Invalid integer value '" + attr + "' for attribute '" + name + "'; using default " + defaultValue + ".");
            return defaultValue;
        }
    }
    internal static class EngineHookIlGuard
    {
        internal static MethodInfo Resolve(Type type, string name, Type returnType, Type[] parameterTypes,
            string hook, EngineHookConfig config, Action<string> info, Action<string> warn)
        {
            MethodInfo method = null;
            string hash = null;
            bool signatureMatches = false;
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                method = type.GetMethod(name, flags, null, parameterTypes, null);
                signatureMatches = MatchesSignature(method, type, name, returnType, parameterTypes);
                hash = HashIl(method?.GetMethodBody()?.GetILAsByteArray());
            }
            catch (Exception ex)
            {
                // In observe mode a valid signature still permits a hook when IL is unavailable.
                if (!signatureMatches || config.StrictIlHashPin)
                {
                    warn("[EngineHook] " + hook + " sha256=unavailable blocked (" + ex.Message + ")");
                    return null;
                }
            }

            string reason = RejectionReason(signatureMatches, hash, config.StrictIlHashPin, config.GetPin(hook));
            string line = "[EngineHook] " + hook + " sha256=" + (hash ?? "unavailable");
            if (reason != null)
            {
                warn(line + " blocked (" + reason + ")");
                return null;
            }
            info(line + (config.StrictIlHashPin ? " pinned" : " observe"));
            return method;
        }

        internal static bool MatchesSignature(MethodInfo method, Type type, string name, Type returnType, Type[] types)
        {
            if (method == null || method.DeclaringType != type || method.Name != name ||
                method.IsStatic || method.IsGenericMethod || method.ReturnType != returnType)
                return false;
            var parameters = method.GetParameters();
            if (parameters.Length != types.Length)
                return false;
            // These targets only accept ref parameters, not out.
            for (int i = 0; i < types.Length; i++)
                if (parameters[i].ParameterType != types[i] || (types[i].IsByRef && parameters[i].IsOut))
                    return false;
            return true;
        }

        internal static string HashIl(byte[] il)
        {
            if (il == null || il.Length == 0)
                return null;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(il)).Replace("-", "");
        }

        internal static string RejectionReason(bool signatureMatches, string hash, bool strict, string pin)
        {
            if (!signatureMatches)
                return "signature mismatch";
            if (!strict)
                return null;
            if (string.IsNullOrEmpty(pin))
                return "missing baseline";
            if (hash == null)
                return "IL unavailable";
            return string.Equals(hash, pin, StringComparison.OrdinalIgnoreCase) ? null : "IL hash mismatch";
        }
    }
}
