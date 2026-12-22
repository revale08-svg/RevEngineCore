using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Revale.Core.Layer2;
using Rev.EngineCore;

namespace Revale.Core.Pulsar
{
    /// <summary>
    /// Installs Route 6 client patches: 6A server priority (MyReplicationServer.ScheduleStateGroupSync interval),
    /// 6B cubic Hermite sync (MySnapshotHistory.Get call in MyAnimatedSnapshotSync.Update) and 6B adaptive playout
    /// (TimeShift loads in Update + OnServerStateSync postfix). Every feature installs in isolation and only
    /// reports success when its IL pattern matched exactly as expected; otherwise the IL is left untouched.
    /// </summary>
    public static class Route6HarmonyTranspiler
    {
        // MyAnimatedSnapshotSync.Update: `clientTimestamp - TimeShift` (L58) and the debug-draw
        // `clientTimestamp - TimeShift` (L95) are the only TimeShift loads in the method.
        private const int ExpectedTimeShiftLoads = 2;

        private static Action<string> _logWarn;
        private static bool _serverMatched;
        private static bool _cubicMatched;
        private static bool _playoutMatched;

        public static int TryInstall(Harmony harmony, Action<string> logWarn)
        {
            _logWarn = logWarn;
            _serverMatched = false;
            _cubicMatched = false;
            _playoutMatched = false;
            Route6ServerPriorityPatches.ReportServerPatched(false);
            Route6TelemetryBus.SetCubicPatchActive(false);
            Route6TelemetryBus.SetPlayoutPatchActive(false);
            Route6CubicSyncPatches.SetLogger(logWarn);
            Route6CubicSyncPatches.ResetSessionState();

            if (harmony == null)
            {
                Route6ServerPriorityPatches.Warn(logWarn, "Route 6 Harmony instance unavailable.");
                return 0;
            }

            int installed = 0;
            if (InstallServerPriority(harmony))
                installed++;
            if (InstallCubicSync(harmony))
                installed++;
            if (InstallAdaptivePlayout(harmony))
                installed++;
            return installed;
        }

        private static bool InstallServerPriority(Harmony harmony)
        {
            try
            {
                MethodInfo target = Route6ServerPriorityPatches.ScheduleStateGroupSyncTarget;
                MethodInfo transpiler = GetTranspiler(nameof(TranspileServerPriority));
                if (!Route6ServerPriorityPatches.ProbeTargets(out string serverMissing))
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6A unpatched: " + serverMissing);
                    return false;
                }

                if (target == null || transpiler == null || Route6ServerPriorityPatches.RandomNextIntIntTarget == null
                    || Route6ServerPriorityPatches.NextAdjustedIntervalReplacement == null)
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6A unpatched: exact method lookup failed.");
                    return false;
                }

                harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                Route6ServerPriorityPatches.ReportServerPatched(_serverMatched);
                return _serverMatched;
            }
            catch (Exception ex)
            {
                _serverMatched = false;
                Route6ServerPriorityPatches.ReportServerPatched(false);
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6A unpatched: " + ex.Message);
                return false;
            }
        }

        private static bool InstallCubicSync(Harmony harmony)
        {
            try
            {
                if (!Route6CubicSyncPatches.ProbeCubicTargets(out string cubicMissing))
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B cubic sync unpatched: " + cubicMissing);
                    return false;
                }

                MethodInfo target = Route6CubicSyncPatches.AnimatedUpdateTarget;
                MethodInfo transpiler = GetTranspiler(nameof(TranspileCubicSync));
                if (target == null || transpiler == null || Route6CubicSyncPatches.HistoryGetTarget == null
                    || Route6CubicSyncPatches.SampleHistoryReplacement == null)
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B cubic sync unpatched: exact method lookup failed.");
                    return false;
                }

                harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                Route6TelemetryBus.SetCubicPatchActive(_cubicMatched);
                return _cubicMatched;
            }
            catch (Exception ex)
            {
                _cubicMatched = false;
                Route6TelemetryBus.SetCubicPatchActive(false);
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B cubic sync unpatched: " + ex.Message);
                return false;
            }
        }

        private static bool InstallAdaptivePlayout(Harmony harmony)
        {
            MethodInfo target = Route6CubicSyncPatches.AnimatedUpdateTarget;
            MethodInfo transpiler = GetTranspiler(nameof(TranspileAdaptivePlayout));
            bool updatePatched = false;
            try
            {
                if (!Route6CubicSyncPatches.ProbePlayoutTargets(out string playoutMissing))
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B adaptive playout unpatched: " + playoutMissing);
                    return false;
                }

                MethodInfo syncTarget = Route6CubicSyncPatches.OnServerStateSyncTarget;
                MethodInfo prefix = Route6CubicSyncPatches.OnServerStateSyncPrefixMethod;
                MethodInfo postfix = Route6CubicSyncPatches.OnServerStateSyncPostfixMethod;
                if (target == null || transpiler == null || syncTarget == null || prefix == null || postfix == null
                    || Route6CubicSyncPatches.TimeShiftField == null
                    || Route6CubicSyncPatches.EffectiveTimeShiftReplacement == null)
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B adaptive playout unpatched: exact member lookup failed.");
                    return false;
                }

                harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                updatePatched = true;
                if (!_playoutMatched)
                {
                    try { harmony.Unpatch(target, transpiler); } catch { }
                    return false;
                }

                harmony.Patch(syncTarget, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
                Route6TelemetryBus.SetPlayoutPatchActive(true);
                return true;
            }
            catch (Exception ex)
            {
                if (updatePatched && target != null && transpiler != null)
                {
                    try { harmony.Unpatch(target, transpiler); } catch { }
                }
                _playoutMatched = false;
                Route6TelemetryBus.SetPlayoutPatchActive(false);
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B adaptive playout unpatched: " + ex.Message);
                return false;
            }
        }

        private static MethodInfo GetTranspiler(string name)
            => typeof(Route6HarmonyTranspiler).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

        private static IEnumerable<CodeInstruction> TranspileServerPriority(IEnumerable<CodeInstruction> instructions)
        {
            try
            {
                var body = new List<CodeInstruction>(instructions);
                _serverMatched = ReplaceUniqueCall(body, Route6ServerPriorityPatches.RandomNextIntIntTarget,
                    Route6ServerPriorityPatches.NextAdjustedIntervalReplacement,
                    new[] { OpCodes.Ldarg_1, OpCodes.Ldarg_2 });
                if (!_serverMatched)
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6A unpatched: expected exactly one Random.Next(int,int) call.");
                return _serverMatched ? body : instructions;
            }
            catch (Exception ex)
            {
                _serverMatched = false;
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6A unpatched: " + ex.Message);
                return instructions;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileCubicSync(IEnumerable<CodeInstruction> instructions)
        {
            try
            {
                var body = new List<CodeInstruction>(instructions);
                _cubicMatched = ReplaceUniqueCall(body, Route6CubicSyncPatches.HistoryGetTarget,
                    Route6CubicSyncPatches.SampleHistoryReplacement, new[] { OpCodes.Ldarg_0 });
                if (!_cubicMatched)
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B cubic sync unpatched: expected exactly one MySnapshotHistory.Get call.");
                return _cubicMatched ? body : instructions;
            }
            catch (Exception ex)
            {
                _cubicMatched = false;
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B cubic sync unpatched: " + ex.Message);
                return instructions;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileAdaptivePlayout(IEnumerable<CodeInstruction> instructions)
        {
            try
            {
                var body = new List<CodeInstruction>(instructions);
                FieldInfo field = Route6CubicSyncPatches.TimeShiftField;
                MethodInfo replacement = Route6CubicSyncPatches.EffectiveTimeShiftReplacement;
                int matches = 0;
                if (field != null && replacement != null)
                {
                    for (int i = 0; i < body.Count; i++)
                    {
                        if (body[i].opcode == OpCodes.Ldsfld && field.Equals(body[i].operand as FieldInfo))
                            matches++;
                    }
                }

                _playoutMatched = matches == ExpectedTimeShiftLoads;
                if (!_playoutMatched)
                {
                    Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B adaptive playout unpatched: expected "
                        + ExpectedTimeShiftLoads + " TimeShift loads, found " + matches + ".");
                    return instructions;
                }

                var output = new List<CodeInstruction>(body.Count + ExpectedTimeShiftLoads);
                for (int i = 0; i < body.Count; i++)
                {
                    if (body[i].opcode == OpCodes.Ldsfld && field.Equals(body[i].operand as FieldInfo))
                    {
                        // Move labels and exception blocks to the leading ldarg.1 (clientTimestamp).
                        var loadTs = new CodeInstruction(OpCodes.Ldarg_1);
                        loadTs.labels.AddRange(body[i].labels);
                        loadTs.blocks.AddRange(body[i].blocks);
                        output.Add(loadTs);
                        output.Add(new CodeInstruction(OpCodes.Call, replacement));
                    }
                    else
                    {
                        output.Add(body[i]);
                    }
                }

                return output;
            }
            catch (Exception ex)
            {
                _playoutMatched = false;
                Route6ServerPriorityPatches.Warn(_logWarn, "Route 6B adaptive playout unpatched: " + ex.Message);
                return instructions;
            }
        }

        /// <summary>
        /// Replaces the single call/callvirt to <paramref name="callee"/> with a call to
        /// <paramref name="replacement"/>, inserting <paramref name="prefix"/> loads immediately before it.
        /// Labels and exception blocks of the original call move to the first emitted instruction.
        /// Leaves <paramref name="body"/> untouched unless exactly one call matches.
        /// </summary>
        private static bool ReplaceUniqueCall(List<CodeInstruction> body, MethodInfo callee, MethodInfo replacement,
            OpCode[] prefix)
        {
            if (callee == null || replacement == null)
                return false;

            int matchCount = 0;
            int matchIndex = -1;
            for (int i = 0; i < body.Count; i++)
            {
                CodeInstruction instruction = body[i];
                if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
                    && callee.Equals(instruction.operand as MethodInfo))
                {
                    matchCount++;
                    matchIndex = i;
                }
            }

            if (matchCount != 1)
                return false;

            CodeInstruction call = body[matchIndex];
            var inserted = new List<CodeInstruction>(prefix.Length);
            for (int i = 0; i < prefix.Length; i++)
                inserted.Add(new CodeInstruction(prefix[i]));

            if (inserted.Count > 0)
            {
                inserted[0].labels.AddRange(call.labels);
                inserted[0].blocks.AddRange(call.blocks);
                call.labels.Clear();
                call.blocks.Clear();
            }

            call.opcode = OpCodes.Call;
            call.operand = replacement;
            body.InsertRange(matchIndex, inserted);
            return true;
        }
    }
}
