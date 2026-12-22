using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Revale.Core.Layer2;
using Rev.EngineCore;
using Torch.Managers.PatchManager;
using Torch.Managers.PatchManager.MSIL;

namespace Revale.Core.Torch
{
    public static class Route3TorchTranspiler
    {
        private static Action<string> _logWarn;

        /// <summary>Returns registrations; patched-site telemetry is set by transpilers when Torch commits them.</summary>
        public static int Register(PatchContext ctx, Action<string> logWarn)
        {
            _logWarn = logWarn;
            Route3PlanetLoaderPatches.ResetPatchState();
            if (ctx == null)
            {
                Route3PlanetLoaderPatches.Warn(logWarn, "Route 3 Torch patch context unavailable.");
                return 0;
            }

            int registered = RegisterSite(ctx, PlanetLoaderSite.GetMaps, nameof(TranspileGetMaps));
            registered += RegisterSite(ctx, PlanetLoaderSite.GetHeightmap, nameof(TranspileGetHeightmap));
            registered += RegisterSite(ctx, PlanetLoaderSite.GetDetailMap, nameof(TranspileGetDetailMap));
            return registered;
        }

        private static int RegisterSite(PatchContext ctx, PlanetLoaderSite site, string transpilerName)
        {
            try
            {
                MethodInfo target = Route3PlanetLoaderPatches.GetTarget(site);
                MethodInfo transpiler = typeof(Route3TorchTranspiler).GetMethod(transpilerName, BindingFlags.NonPublic | BindingFlags.Static);
                if (target == null || transpiler == null || Route3PlanetLoaderPatches.CollectGcMethod == null
                    || Route3PlanetLoaderPatches.GetReplacement(site) == null)
                {
                    Route3PlanetLoaderPatches.Warn(_logWarn, "Route 3 " + site + " unpatched: exact method lookup failed.");
                    return 0;
                }

                return ctx.GetPattern(target).Transpilers.Add(transpiler) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Route3PlanetLoaderPatches.Warn(_logWarn, "Route 3 " + site + " unregistered: " + ex.Message);
                return 0;
            }
        }

        private static IEnumerable<MsilInstruction> TranspileGetMaps(IEnumerable<MsilInstruction> instructions)
            => Transpile(instructions, PlanetLoaderSite.GetMaps);

        private static IEnumerable<MsilInstruction> TranspileGetHeightmap(IEnumerable<MsilInstruction> instructions)
            => Transpile(instructions, PlanetLoaderSite.GetHeightmap);

        private static IEnumerable<MsilInstruction> TranspileGetDetailMap(IEnumerable<MsilInstruction> instructions)
            => Transpile(instructions, PlanetLoaderSite.GetDetailMap);

        private static IEnumerable<MsilInstruction> Transpile(IEnumerable<MsilInstruction> instructions, PlanetLoaderSite site)
        {
            try
            {
                var body = new List<MsilInstruction>(instructions);
                var target = Route3PlanetLoaderPatches.CollectGcMethod;
                var replacement = Route3PlanetLoaderPatches.GetReplacement(site);
                int matchCount = 0;
                int matchIndex = -1;
                if (target != null && replacement != null)
                {
                    for (int i = 0; i < body.Count; i++)
                    {
                        var instruction = body[i];
                        if (instruction.OpCode == OpCodes.Callvirt
                            && instruction.Operand is MsilOperandInline<MethodBase> operand && target.Equals(operand.Value))
                        {
                            matchCount++;
                            matchIndex = i;
                        }
                    }
                }

                bool matched = matchCount == 1;
                if (matched)
                {
                    // CopyWith retains branch labels and the ordered try/catch operations.
                    body[matchIndex] = body[matchIndex].CopyWith(OpCodes.Call).InlineValue<MethodBase>(replacement);
                }
                Route3PlanetLoaderPatches.ReportPatchedSite(site, matched);
                if (!matched)
                    Route3PlanetLoaderPatches.Warn(_logWarn, "Route 3 " + site + " unpatched: expected exactly one CollectGC callvirt.");
                return body;
            }
            catch (Exception ex)
            {
                Route3PlanetLoaderPatches.ReportPatchedSite(site, false);
                Route3PlanetLoaderPatches.Warn(_logWarn, "Route 3 " + site + " unpatched: " + ex.Message);
                return instructions;
            }
        }
    }
}
