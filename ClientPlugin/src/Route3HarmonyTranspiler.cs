using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Revale.Core.Layer2;
using Rev.EngineCore;

namespace Revale.Core.Pulsar
{
    public static class Route3HarmonyTranspiler
    {
        private static volatile bool _tearingDown;

        [ThreadStatic]
        private static InstallResult _installResult;

        private sealed class InstallResult
        {
            public readonly PlanetLoaderSite Site;
            public int? MatchCount;
            public string Error;

            public InstallResult(PlanetLoaderSite site) => Site = site;
        }

        public static void BeginTeardown() => _tearingDown = true;

        public static int TryInstall(Harmony harmony, Action<string> logWarn)
        {
            _tearingDown = false;
            Route3PlanetLoaderPatches.ResetPatchState();
            if (harmony == null)
            {
                Route3PlanetLoaderPatches.Warn(logWarn, "Route 3 Harmony instance unavailable.");
                return 0;
            }

            Install(harmony, PlanetLoaderSite.GetMaps, nameof(TranspileGetMaps), logWarn);
            Install(harmony, PlanetLoaderSite.GetHeightmap, nameof(TranspileGetHeightmap), logWarn);
            Install(harmony, PlanetLoaderSite.GetDetailMap, nameof(TranspileGetDetailMap), logWarn);
            return Route3TelemetryBus.PatchedSiteCount;
        }

        private static void Install(Harmony harmony, PlanetLoaderSite site, string transpilerName, Action<string> logWarn)
        {
            try
            {
                MethodInfo target = Route3PlanetLoaderPatches.GetTarget(site);
                MethodInfo transpiler = typeof(Route3HarmonyTranspiler).GetMethod(transpilerName, BindingFlags.NonPublic | BindingFlags.Static);
                if (target == null || transpiler == null || Route3PlanetLoaderPatches.CollectGcMethod == null
                    || Route3PlanetLoaderPatches.GetReplacement(site) == null)
                {
                    Route3PlanetLoaderPatches.Warn(logWarn, "Route 3 " + site + " unpatched: exact method lookup failed.");
                    return;
                }

                var result = new InstallResult(site);
                var previousResult = _installResult;
                // Harmony builds the wrapper synchronously inside Patch.
                _installResult = result;
                try
                {
                    harmony.Patch(target, transpiler: new HarmonyMethod(transpiler) { priority = Priority.Last });
                }
                finally
                {
                    _installResult = previousResult;
                }

                if (result.Error != null || !result.MatchCount.HasValue)
                {
                    UnpatchQuietly(harmony, target, transpiler);
                    Route3PlanetLoaderPatches.Warn(logWarn, $"Route 3 {site} unpatched: {result.Error ?? "transpiler did not run"}.");
                }
                else if (result.MatchCount.Value != 1)
                {
                    int matchCount = result.MatchCount.Value;
                    string owners = matchCount == 0 ? GetOtherTranspilerOwners(target, harmony.Id) : "";
                    string reason = owners.Length == 0 ? "expected exactly one" : $"already transpiled by {owners}";
                    UnpatchQuietly(harmony, target, transpiler);
                    Route3PlanetLoaderPatches.Warn(logWarn, $"Route 3 {site} inactive ({matchCount} CollectGC matches; {reason}) -- safely yielding");
                }
            }
            catch (Exception ex)
            {
                Route3PlanetLoaderPatches.ReportPatchedSite(site, false);
                Route3PlanetLoaderPatches.Warn(logWarn, "Route 3 " + site + " unpatched: " + ex.Message);
            }
        }

        private static void UnpatchQuietly(Harmony harmony, MethodInfo target, MethodInfo transpiler)
        {
            if (harmony == null || target == null || transpiler == null)
                return;
            try
            {
                harmony.Unpatch(target, transpiler);
            }
            catch
            {
            }
        }

        private static string GetOtherTranspilerOwners(MethodInfo target, string ownId)
        {
            var patchInfo = Harmony.GetPatchInfo(target);
            return patchInfo == null ? "" : string.Join(", ", patchInfo.Transpilers
                .Select(patch => patch.owner)
                .Where(owner => !string.IsNullOrEmpty(owner) && owner != ownId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(owner => owner, StringComparer.Ordinal));
        }

        private static IEnumerable<CodeInstruction> TranspileGetMaps(IEnumerable<CodeInstruction> instructions)
            => Transpile(instructions, PlanetLoaderSite.GetMaps);

        private static IEnumerable<CodeInstruction> TranspileGetHeightmap(IEnumerable<CodeInstruction> instructions)
            => Transpile(instructions, PlanetLoaderSite.GetHeightmap);

        private static IEnumerable<CodeInstruction> TranspileGetDetailMap(IEnumerable<CodeInstruction> instructions)
            => Transpile(instructions, PlanetLoaderSite.GetDetailMap);

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, PlanetLoaderSite site)
        {
            if (_tearingDown)
                return instructions;

            var install = _installResult;
            if (install?.Site != site)
                install = null;

            try
            {
                var result = TranspileCollectGcCall(instructions, Route3PlanetLoaderPatches.GetReplacement(site), out int matchCount);
                Route3PlanetLoaderPatches.ReportPatchedSite(site, matchCount == 1);
                if (install != null)
                {
                    install.MatchCount = matchCount;
                    install.Error = null;
                }
                return result;
            }
            catch (Exception ex)
            {
                Route3PlanetLoaderPatches.ReportPatchedSite(site, false);
                if (install != null)
                    install.Error = ex.Message;
                return instructions;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileCollectGcCall(IEnumerable<CodeInstruction> instructions,
            MethodInfo replacement, out int matchCount)
        {
            var body = new List<CodeInstruction>(instructions);
            var target = Route3PlanetLoaderPatches.CollectGcMethod;
            matchCount = 0;
            int matchIndex = -1;
            if (target != null && replacement != null)
            {
                for (int i = 0; i < body.Count; i++)
                {
                    var instruction = body[i];
                    if (instruction.opcode == OpCodes.Callvirt && target.Equals(instruction.operand as MethodInfo))
                    {
                        matchCount++;
                        matchIndex = i;
                    }
                }
            }

            if (matchCount == 1)
            {
                // The copy constructor preserves labels and exception boundaries.
                body[matchIndex] = new CodeInstruction(body[matchIndex]) { opcode = OpCodes.Call, operand = replacement };
            }
            return body;
        }
    }
}
