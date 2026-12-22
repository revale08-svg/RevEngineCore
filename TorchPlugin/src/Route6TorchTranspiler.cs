using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Revale.Core.Layer2;
using Torch.Managers.PatchManager;
using Torch.Managers.PatchManager.MSIL;

namespace Revale.Core.Torch
{
    public static class Route6TorchTranspiler
    {
        private static Action<string> _logWarn;

        /// <summary>Returns registrations; patch telemetry is set when Torch runs the transpiler.</summary>
        public static int Register(PatchContext ctx, Action<string> logWarn)
        {
            _logWarn = logWarn;
            Route6ServerPriorityPatches.ResetPatchState();
            if (ctx == null)
            {
                Route6ServerPriorityPatches.Warn(logWarn, "Route 6 server priority unregistered: no patch context.");
                return 0;
            }

            try
            {
                if (!Route6ServerPriorityPatches.ProbeTargets(out string missing))
                {
                    Route6ServerPriorityPatches.Warn(logWarn, "Route 6 server priority unregistered: " + missing);
                    return 0;
                }

                var transpiler = typeof(Route6TorchTranspiler).GetMethod(nameof(TranspileScheduleStateGroupSync),
                    BindingFlags.NonPublic | BindingFlags.Static);
                return ctx.GetPattern(Route6ServerPriorityPatches.ScheduleStateGroupSyncTarget).Transpilers.Add(transpiler) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Route6ServerPriorityPatches.Warn(logWarn, "Route 6 server priority unregistered: " + ex.Message);
                return 0;
            }
        }

        private static IEnumerable<MsilInstruction> TranspileScheduleStateGroupSync(IEnumerable<MsilInstruction> instructions)
        {
            List<MsilInstruction> original = null;
            try
            {
                original = new List<MsilInstruction>(instructions);
                var target = Route6ServerPriorityPatches.RandomNextIntIntTarget;
                int matchCount = 0;
                int matchIndex = -1;
                for (int i = 0; i < original.Count; i++)
                {
                    var instruction = original[i];
                    if ((instruction.OpCode == OpCodes.Callvirt || instruction.OpCode == OpCodes.Call)
                        && instruction.Operand is MsilOperandInline<MethodBase> operand && target.Equals(operand.Value))
                    {
                        matchIndex = i;
                        matchCount++;
                    }
                }

                if (matchCount != 1)
                {
                    Route6ServerPriorityPatches.ReportServerPatched(false);
                    Route6ServerPriorityPatches.Warn(_logWarn,
                        "Route 6 server priority unpatched: expected one MyRandom.Next(int, int) call; found " + matchCount + ".");
                    return original;
                }

                // CopyWith copies the method operand too and rejects the operand-less ldarg.1.
                // Copy only the labels and exception markers onto the first replacement instruction.
                var loadClient = new MsilInstruction(OpCodes.Ldarg_1);
                loadClient.Labels.UnionWith(original[matchIndex].Labels);
                loadClient.TryCatchOperations.AddRange(original[matchIndex].TryCatchOperations);
                var body = new List<MsilInstruction>(original.Count + 2);
                for (int i = 0; i < original.Count; i++)
                {
                    if (i == matchIndex)
                    {
                        body.Add(loadClient);
                        body.Add(new MsilInstruction(OpCodes.Ldarg_2));
                        body.Add(new MsilInstruction(OpCodes.Call).InlineValue<MethodBase>(
                            Route6ServerPriorityPatches.NextAdjustedIntervalReplacement));
                    }
                    else
                    {
                        body.Add(original[i]);
                    }
                }
                Route6ServerPriorityPatches.ReportServerPatched(true);
                return body;
            }
            catch (Exception ex)
            {
                Route6ServerPriorityPatches.ReportServerPatched(false);
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6 server priority unpatched: " + ex.Message);
                return original ?? instructions;
            }
        }
    }
}
