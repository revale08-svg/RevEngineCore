using System;
using System.Globalization;
using Revale.Core.Layer2;
using Torch.Commands;
using Torch.Commands.Permissions;
using VRage.Game.ModAPI;

namespace Rev.EngineCore.Torch
{
    /// <summary>
    /// Torch server admin commands for inspecting and toggling Rev EngineCore routes.
    /// </summary>
    public sealed class EngineCoreAdminCommands : CommandModule
    {
        private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

        [Command("rcore status", "Show Rev EngineCore Torch status and route telemetry")]
        [Permission(MyPromoteLevel.Admin)]
        public void Status()
        {
            RevEngineCoreTorchPlugin plugin = ResolvePlugin();
            if (plugin == null)
            {
                Respond("RevEngineCoreTorch is not initialized.");
                return;
            }

            string enclosureBridgeState = plugin.IsEnclosureBridgeHooked
                ? "HOOKED (ch " + RevEngineCoreTorchPlugin.EnclosureBridgeChannelId + ")"
                : "UNHOOKED (ch " + RevEngineCoreTorchPlugin.EnclosureBridgeChannelId + ")";
            string route7aState = EngineCoreTorchPatchShim.IsEnclosurePatched ? "ACTIVE" : "INACTIVE";
            string route5State = EngineCoreTorchPatchShim.IsRoute5Patched
                ? (Route5TelemetryBus.IsOptimizationEnabled ? "ACTIVE" : "OBSERVE-ONLY")
                : "INACTIVE";
            string route3State = Route3TelemetryBus.IsPatchActive
                ? (Route3TelemetryBus.IsOptimizationEnabled ? "ACTIVE" : "OBSERVE-ONLY")
                : "INACTIVE (" + Route3TelemetryBus.PatchedSiteCount.ToString(CultureInfo.InvariantCulture) + "/3)";
            string route6State = !EngineCoreTorchPatchShim.IsRoute6Patched
                ? "INACTIVE"
                : (Route6ServerPriorityPatches.IsFaulted
                    ? "FAULTED"
                    : (Route6TelemetryBus.IsServerPriorityEnabled ? "ACTIVE" : "PASSTHROUGH"));
            GridEnclosureTelemetrySnapshot encTel = GridEnclosureBus.GetTelemetrySnapshot();

            string status = "RevEngineCoreTorch v" + RevEngineCoreTorchPlugin.PluginVersion
                + " | EnclosureBridge=" + enclosureBridgeState
                + " | Route7A=" + route7aState
                + " (snaps=" + encTel.SnapshotBuilds.ToString(CultureInfo.InvariantCulture)
                + ", q=" + encTel.ChannelQueries.ToString(CultureInfo.InvariantCulture)
                + ", push=" + encTel.ChannelPushes.ToString(CultureInfo.InvariantCulture) + ")"
                + " | Route5=" + route5State
                + " | Route3=" + route3State
                + " | Route3Mmap=" + (EngineCoreTorchPatchShim.IsRoute3MmapPatched ? "ACTIVE" : "INACTIVE")
                + " | Route6=" + route6State;

            Respond(status);
        }

        [Command("rc voxelram", "Measure loaded voxel storage RAM [planets | detail <StorageName>]")]
        [Permission(MyPromoteLevel.Admin)]
        public void VoxelRam()
        {
            string args = Context?.Args == null ? string.Empty : string.Join(" ", Context.Args);
            Route3VoxelRamProfiler.Request(args, "!rc", line => Respond(line), msg => Log.Warn(msg));
        }

        [Command("rc voxelcompact", "Show or toggle voxel capacity compaction on subsequent loads [status | on | off]")]
        [Permission(MyPromoteLevel.Admin)]
        public void VoxelCompact()
        {
            string args = Context?.Args == null ? string.Empty : string.Join(" ", Context.Args);
            Respond(Route3VoxelCompactionPatches.Command(args, "!rc"));
        }

        [Command("rcore route5", "Show or toggle Route 5 voxel prefetch telemetry (status|on|off|reset)")]
        [Permission(MyPromoteLevel.Admin)]
        public void Route5()
        {
            string mode = Context != null && Context.Args != null && Context.Args.Count > 0
                ? Context.Args[0]
                : "status";

            if (string.Equals(mode, "on", StringComparison.OrdinalIgnoreCase))
            {
                Route5TelemetryBus.SetOptimizationEnabled(true);
            }
            else if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                Route5TelemetryBus.SetOptimizationEnabled(false);
            }
            else if (string.Equals(mode, "reset", StringComparison.OrdinalIgnoreCase))
            {
                Route5TelemetryBus.ResetCounters();
            }
            else if (!string.Equals(mode, "status", StringComparison.OrdinalIgnoreCase))
            {
                Respond("Usage: !rcore route5 [status|on|off|reset]");
                return;
            }

            Respond(Route5VoxelPrefetchPatches.FormatTelemetrySummary());
        }

        [Command("rcore route3", "Show or toggle Route 3A planet loader GC coalescing telemetry (status|on|off|reset)")]
        [Permission(MyPromoteLevel.Admin)]
        public void Route3()
        {
            string mode = Context != null && Context.Args != null && Context.Args.Count > 0
                ? Context.Args[0]
                : "status";

            if (string.Equals(mode, "on", StringComparison.OrdinalIgnoreCase))
            {
                Route3TelemetryBus.SetOptimizationEnabled(true);
            }
            else if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                Route3TelemetryBus.SetOptimizationEnabled(false);
            }
            else if (string.Equals(mode, "reset", StringComparison.OrdinalIgnoreCase))
            {
                Route3TelemetryBus.ResetCounters();
            }
            else if (!string.Equals(mode, "status", StringComparison.OrdinalIgnoreCase))
            {
                Respond("Usage: !rcore route3 [status|on|off|reset]");
                return;
            }

            Route3PlanetLoaderPatches.SampleHeightMapLoadingSystemMemory();
            Respond(Route3PlanetLoaderPatches.FormatTelemetrySummary());
        }

        [Command("rcore route6", "Show or toggle Route 6A server physics replication priority (off=vanilla passthrough)")]
        [Permission(MyPromoteLevel.Admin)]
        public void Route6()
        {
            string mode = Context != null && Context.Args != null && Context.Args.Count > 0
                ? Context.Args[0]
                : "status";

            if (string.Equals(mode, "on", StringComparison.OrdinalIgnoreCase))
            {
                Route6ServerPriorityPatches.ResetSessionState();
                Route6TelemetryBus.SetServerPriorityEnabled(true);
            }
            else if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                Route6TelemetryBus.SetServerPriorityEnabled(false);
            }
            else if (string.Equals(mode, "reset", StringComparison.OrdinalIgnoreCase))
            {
                Route6ServerPriorityPatches.ResetSessionState();
                Route6TelemetryBus.ResetCounters();
            }
            else if (!string.Equals(mode, "status", StringComparison.OrdinalIgnoreCase))
            {
                Respond("Usage: !rcore route6 [status|on|off|reset]");
                return;
            }

            Respond(Route6ServerPriorityPatches.FormatTelemetrySummary());
        }

        private RevEngineCoreTorchPlugin ResolvePlugin()
        {
            return RevEngineCoreTorchPlugin.Instance
                ?? (Context != null ? Context.Plugin as RevEngineCoreTorchPlugin : null);
        }

        private void Respond(string message)
        {
            if (Context == null || string.IsNullOrEmpty(message))
            {
                return;
            }

            Context.Respond(message, "RevEngineCoreTorch");
        }
    }
}
