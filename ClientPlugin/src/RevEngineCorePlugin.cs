using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Revale.Core.Layer2;
using Revale.Core.Pulsar;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.Plugins;
using VRage.Utils;

namespace Rev.EngineCore.Pulsar
{
    /// <summary>
    /// Standalone Pulsar client engine-optimization plugin for Space Engineers 1.
    /// Provides universal SE1 engine improvements with zero gameplay-mod dependencies:
    /// - Route 3A: Planet loader GC coalescing (eliminates load-time stutter)
    /// - Route 3B: Memory-mapped planet cubemaps (cuts planet RAM footprint)
    /// - Route 3C: Voxel storage capacity compaction + /rc voxelram / voxelcompact diagnostics
    /// - Route 5: Voxel physics prefetch + clipmap lookahead
    /// - Route 6: Multiplayer cubic Hermite client interpolation + server replication priority
    /// - Route 7A: Shared GridEnclosureService (feeds Rev Weather &amp; Rev Acoustics without redundant flood-fills)
    /// - Route 7B: Async 1024x512 planetary terrain &amp; weather-front atlas worker
    /// </summary>
    public sealed class RevEngineCorePlugin : IPlugin
    {
        public const string PluginName = "RevEngineCore";
        public const string PluginVersion = "0.7.3";
        public const string HarmonyId = "com.revale.rev.enginecore";
        public const long EnclosureBridgeChannelId = GridEnclosureCodec.ChannelId;
        public const long AtlasBridgeChannelId = Route7BAtlasCodec.ChannelId;

        private readonly object _bridgeLock = new object();
        private Harmony _harmony;
        private Route7BAtlasWorkerService _route7BAtlas;
        private bool _initialized;
        private bool _sessionEventsSubscribed;
        private bool _enclosureChannelHooked;
        private bool _route3LoadPending;
        private readonly HookBootstrapGate _hookGate = new HookBootstrapGate();
        private volatile bool _disposed;
        private int _appliedEnclosurePatchCount;
        private int _appliedRoute5PatchCount;
        private int _appliedRoute3SiteCount;
        private int _appliedRoute6FeatureCount;
        private int _appliedRoute3MmapPatchCount;
        private bool _route5ClipmapPatched;

        public bool IsEnclosureActive
        {
            get { return _appliedEnclosurePatchCount == GridEnclosurePatches.ExpectedPatchCount; }
        }

        public bool IsRoute5PhysicsActive
        {
            get { return _appliedRoute5PatchCount == Route5VoxelPrefetchPatches.ExpectedPatchCount; }
        }

        public bool IsRoute5ClipmapActive
        {
            get { return _route5ClipmapPatched; }
        }

        public bool IsRoute3Active
        {
            get { return _appliedRoute3SiteCount == Route3PlanetLoaderPatches.ExpectedSiteCount; }
        }

        public bool IsRoute7BAtlasActive
        {
            get { return _route7BAtlas != null; }
        }

        public bool IsRoute6Active
        {
            get { return _appliedRoute6FeatureCount > 0; }
        }

        public bool IsRoute3MmapActive
        {
            get { return _appliedRoute3MmapPatchCount == Route3MmapPlanetPatches.ExpectedPatchCount; }
        }

        public bool IsEnclosureBridgeHooked
        {
            get
            {
                lock (_bridgeLock)
                {
                    return _enclosureChannelHooked;
                }
            }
        }

        public void Init(object gameInstance)
        {
            if (_initialized)
            {
                return;
            }

            _disposed = false;
            _initialized = true;
            _appliedEnclosurePatchCount = 0;
            _appliedRoute5PatchCount = 0;
            _appliedRoute3SiteCount = 0;
            _appliedRoute6FeatureCount = 0;
            _appliedRoute3MmapPatchCount = 0;
            _route5ClipmapPatched = false;
            _route3LoadPending = false;

            try
            {
                _harmony = new Harmony(HarmonyId);

                int appliedEnclosure = ApplySpecs(_harmony, GridEnclosurePatches.GetPatchTargetSpecs(LogWarn));
                _appliedEnclosurePatchCount = appliedEnclosure;
                bool enclosureActive = IsEnclosureActive;
                GridEnclosurePatches.SetActive(enclosureActive);
                if (enclosureActive)
                {
                    GridEnclosurePatches.RegisterBusSampler();
                }

                int appliedRoute5 = ApplySpecs(_harmony, Route5VoxelPrefetchPatches.GetPatchTargetSpecs(LogWarn));
                _appliedRoute5PatchCount = appliedRoute5;
                bool route5Active = IsRoute5PhysicsActive;
                Route5VoxelPrefetchPatches.SetActive(route5Active);

                _route5ClipmapPatched = Route5ClipmapLookaheadPatch.TryInstall(_harmony, LogWarn);

                if (!_sessionEventsSubscribed)
                {
                    MySession.OnLoading += OnSessionLoading;
                    MySession.OnUnloading += OnSessionUnloading;
                    _sessionEventsSubscribed = true;
                }

                try
                {
                    _appliedRoute3SiteCount = Route3HarmonyTranspiler.TryInstall(_harmony, LogWarn);
                }
                catch (Exception ex)
                {
                    _appliedRoute3SiteCount = 0;
                    Route3PlanetLoaderPatches.ResetPatchState();
                    LogWarn("Route 3 Harmony install failed (isolated; other routes remain active): " + ex.Message);
                }

                var hookConfig = EngineHookConfig.Load(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "SpaceEngineers", "RevEngineCore.EngineHooks.xml"), LogWarn);

                try
                {
                    _appliedRoute3MmapPatchCount = ApplySpecs(_harmony, Route3MmapPlanetPatches.GetPatchTargetSpecs(hookConfig, LogInfo, LogWarn));
                    bool mmapActive = _appliedRoute3MmapPatchCount == Route3MmapPlanetPatches.ExpectedPatchCount;
                    Route3MmapPlanetPatches.SetActive(mmapActive);
                    if (mmapActive)
                    {
                        LogInfo("Route 3B mmap planet patches installed (" + _appliedRoute3MmapPatchCount + "/" + Route3MmapPlanetPatches.ExpectedPatchCount + ").");
                    }
                    else
                    {
                        LogWarn("Route 3B mmap patches incomplete (" + _appliedRoute3MmapPatchCount + "/" + Route3MmapPlanetPatches.ExpectedPatchCount + "); vanilla AllocHGlobal remains.");
                    }
                }
                catch (Exception ex)
                {
                    _appliedRoute3MmapPatchCount = 0;
                    Route3MmapPlanetPatches.Shutdown();
                    LogWarn("Route 3B mmap Harmony install failed (isolated; other routes remain active): " + ex.Message);
                }

                try
                {
                    Route3VoxelCompactionPatches.SetRegistered(ApplySpecs(_harmony,
                        Route3VoxelCompactionPatches.GetPatchTargetSpecs(hookConfig, LogInfo, LogWarn)) == 1);
                }
                catch (Exception ex)
                {
                    Route3VoxelCompactionPatches.SetRegistered(false);
                    LogWarn("Route 3C compaction install failed (isolated): " + ex.Message);
                }
                LogInfo(Route3VoxelCompactionPatches.Status);
                if (MyAPIUtilities.Static != null)
                {
                    MyAPIUtilities.Static.MessageEntered += OnVoxelChat;
                }

                try
                {
                    _route7BAtlas = new Route7BAtlasWorkerService(LogWarn);
                }
                catch (Exception ex)
                {
                    _route7BAtlas = null;
                    LogWarn("Route 7B Atlas worker init failed (isolated): " + ex.Message);
                }

                try
                {
                    _appliedRoute6FeatureCount = Route6HarmonyTranspiler.TryInstall(_harmony, LogWarn);
                }
                catch (Exception ex)
                {
                    _appliedRoute6FeatureCount = 0;
                    Route6TelemetryBus.ResetPatchState();
                    LogWarn("Route 6 Harmony install failed (isolated; other routes remain active): " + ex.Message);
                }

                LogInfo(
                    PluginName + " v" + PluginVersion + " initialized: "
                    + "Route7A=" + appliedEnclosure + "/" + GridEnclosurePatches.ExpectedPatchCount + " (active=" + enclosureActive + ", ch=" + EnclosureBridgeChannelId + "), "
                    + "Route5Physics=" + appliedRoute5 + "/" + Route5VoxelPrefetchPatches.ExpectedPatchCount + " (active=" + route5Active + "), "
                    + "Route5Clipmap=" + _route5ClipmapPatched + ", "
                    + "Route3=" + _appliedRoute3SiteCount + "/" + Route3PlanetLoaderPatches.ExpectedSiteCount + " (active=" + IsRoute3Active + "), "
                    + "Route3Mmap=" + _appliedRoute3MmapPatchCount + "/" + Route3MmapPlanetPatches.ExpectedPatchCount + " (active=" + IsRoute3MmapActive + "), "
                    + "Route7B=" + (IsRoute7BAtlasActive ? "ready" : "disabled") + " (ch=" + AtlasBridgeChannelId + "), "
                    + "Route6=" + _appliedRoute6FeatureCount + "/3 (srv=" + Route6TelemetryBus.IsServerPatchActive
                    + ", cubic=" + Route6TelemetryBus.IsCubicPatchActive + ", playout=" + Route6TelemetryBus.IsPlayoutPatchActive + ").");
            }
            catch (Exception ex)
            {
                Route3MmapPlanetPatches.Shutdown();
                Route3VoxelCompactionPatches.SetRegistered(false);
                if (MyAPIUtilities.Static != null)
                {
                    MyAPIUtilities.Static.MessageEntered -= OnVoxelChat;
                }
                _appliedRoute3MmapPatchCount = 0;
                GridEnclosurePatches.SetActive(false);
                GridEnclosureBus.RegisterCellSampler(null);
                Route5VoxelPrefetchPatches.SetActive(false);
                Route5ClipmapLookaheadPatch.Uninstall();
                _route5ClipmapPatched = false;
                Route3PlanetLoaderPatches.ResetPatchState();
                _appliedRoute3SiteCount = 0;
                Route6TelemetryBus.ResetPatchState();
                _appliedRoute6FeatureCount = 0;
                if (_route7BAtlas != null)
                {
                    _route7BAtlas.Dispose();
                    _route7BAtlas = null;
                }

                LogWarn(PluginName + " Init failed: " + ex);
            }
        }

        private static int ApplySpecs(Harmony harmony, List<PatchTargetSpec> specs)
        {
            int applied = 0;
            for (int i = 0; i < specs.Count; i++)
            {
                PatchTargetSpec spec = specs[i];
                if (spec.Target == null)
                {
                    continue;
                }

                try
                {
                    HarmonyMethod prefix = spec.Prefix != null ? new HarmonyMethod(spec.Prefix) : null;
                    HarmonyMethod postfix = spec.Postfix != null ? new HarmonyMethod(spec.Postfix) : null;
                    harmony.Patch(spec.Target, prefix, postfix);
                    applied++;
                }
                catch (Exception ex)
                {
                    LogWarn("Failed applying Harmony patch '" + spec.Name + "': " + ex.Message);
                }
            }

            return applied;
        }

        public void Update()
        {
            if (!_initialized || _disposed)
            {
                return;
            }

            if (MySession.Static != null && MySession.Static.Ready)
            {
                if (_route3LoadPending)
                {
                    _route3LoadPending = false;
                    Route3PlanetLoaderPatches.FlushDeferredLoadGcIfNeeded();
                    LogInfo(Route3PlanetLoaderPatches.FormatTelemetrySummary());
                    LogInfo(Route3MmapTelemetryBus.FormatSummary());
                }

                if (!_hookGate.IsComplete)
                {
                    if (IsEnclosureActive && !IsEnclosureBridgeHooked)
                    {
                        TryHookEnclosureChannel();
                    }

                    if (_route7BAtlas != null)
                    {
                        _route7BAtlas.HookChannelOnGameThread();
                    }

                    _hookGate.TryComplete(
                        IsEnclosureActive,
                        IsEnclosureBridgeHooked,
                        _route7BAtlas != null,
                        _route7BAtlas != null && _route7BAtlas.IsChannelHooked);
                }
            }

            if (_route7BAtlas != null)
            {
                _route7BAtlas.UpdateOnGameThread();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hookGate.Reset();
            if (MyAPIUtilities.Static != null)
            {
                MyAPIUtilities.Static.MessageEntered -= OnVoxelChat;
            }
            Route3VoxelCompactionPatches.SetRegistered(false);
            Route3MmapPlanetPatches.Shutdown();
            Route3HarmonyTranspiler.BeginTeardown();

            if (_sessionEventsSubscribed)
            {
                try
                {
                    MySession.OnLoading -= OnSessionLoading;
                    MySession.OnUnloading -= OnSessionUnloading;
                }
                catch
                {
                }

                _sessionEventsSubscribed = false;
            }

            try
            {
                Route6TelemetryBus.ResetPatchState();
                Route6ServerPriorityPatches.ResetSessionState();
                Route6CubicSyncPatches.ResetSessionState();
                GridEnclosurePatches.ResetSessionState();
                GridEnclosurePatches.SetActive(false);
                GridEnclosureBus.RegisterCellSampler(null);
                Route5VoxelPrefetchPatches.SetActive(false);
                Route5ClipmapLookaheadPatch.Uninstall();
                _route5ClipmapPatched = false;
                Route3PlanetLoaderPatches.ResetSessionState();
                _route3LoadPending = false;

                UnhookEnclosureChannel();
                if (_route7BAtlas != null)
                {
                    try
                    {
                        _route7BAtlas.Dispose();
                    }
                    catch (Exception ex)
                    {
                        LogWarn("Route 7B Atlas Dispose error (continuing teardown): " + ex.Message);
                    }
                    _route7BAtlas = null;
                }
            }
            finally
            {
                if (_harmony != null)
                {
                    try
                    {
                        _harmony.UnpatchAll(HarmonyId);
                    }
                    catch (Exception ex)
                    {
                        LogWarn("UnpatchAll failed during Dispose: " + ex.Message);
                    }

                    _harmony = null;
                }

                Route3PlanetLoaderPatches.ResetPatchState();
                Route6TelemetryBus.ResetPatchState();
                _appliedEnclosurePatchCount = 0;
                _appliedRoute5PatchCount = 0;
                _appliedRoute3SiteCount = 0;
                _appliedRoute6FeatureCount = 0;
                _appliedRoute3MmapPatchCount = 0;
                _initialized = false;
            }
            LogInfo(PluginName + " v" + PluginVersion + " disposed cleanly.");
        }

        private void OnSessionLoading()
        {
            if (_disposed)
            {
                return;
            }

            GridEnclosurePatches.ResetSessionState();
            Route6ServerPriorityPatches.ResetSessionState();
            Route6CubicSyncPatches.ResetSessionState();
            _route3LoadPending = true;
            _hookGate.Reset();
            Route3PlanetLoaderPatches.BeginSessionLoad();
            if (_route7BAtlas != null)
            {
                _route7BAtlas.ResetSessionState();
                _route7BAtlas.HookChannelOnGameThread();
            }

            if (IsEnclosureActive)
            {
                TryHookEnclosureChannel();
            }
        }

        private void OnSessionUnloading()
        {
            Route6ServerPriorityPatches.ResetSessionState();
            Route6CubicSyncPatches.ResetSessionState();
            GridEnclosurePatches.ResetSessionState();
            Route3PlanetLoaderPatches.ResetSessionState();
            _route3LoadPending = false;
            _hookGate.Reset();

            UnhookEnclosureChannel();
            if (_route7BAtlas != null)
            {
                try
                {
                    _route7BAtlas.ResetSessionState();
                }
                catch (Exception ex)
                {
                    LogWarn("Route 7B Atlas unload error (continuing unload): " + ex.Message);
                }
            }
        }

        private bool TryHookEnclosureChannel()
        {
            lock (_bridgeLock)
            {
                if (_disposed || !IsEnclosureActive || _enclosureChannelHooked)
                {
                    return false;
                }

                MyAPIUtilities utilities = MyAPIUtilities.Static;
                if (utilities == null)
                {
                    LogWarn("MyAPIUtilities.Static is null; ModAPI channel " + EnclosureBridgeChannelId + " enclosure bridge hook skipped.");
                    return false;
                }

                try
                {
                    utilities.RegisterMessageHandler(EnclosureBridgeChannelId, OnEnclosureBridgeMessage);
                    _enclosureChannelHooked = true;
                    LogInfo("Hooked ModAPI Route 7A enclosure bridge on channel " + EnclosureBridgeChannelId + ".");
                    return true;
                }
                catch (Exception ex)
                {
                    LogWarn("Failed hooking ModAPI enclosure bridge channel " + EnclosureBridgeChannelId + ": " + ex.Message);
                    return false;
                }
            }
        }

        private void UnhookEnclosureChannel()
        {
            lock (_bridgeLock)
            {
                bool wasHooked = _enclosureChannelHooked;
                _enclosureChannelHooked = false;

                if (!wasHooked)
                {
                    return;
                }

                MyAPIUtilities utilities = MyAPIUtilities.Static;
                if (utilities == null)
                {
                    return;
                }

                try
                {
                    utilities.UnregisterMessageHandler(EnclosureBridgeChannelId, OnEnclosureBridgeMessage);
                }
                catch (Exception ex)
                {
                    LogWarn("Error unhooking ModAPI enclosure bridge channel " + EnclosureBridgeChannelId + ": " + ex.Message);
                }
            }
        }

        private void OnEnclosureBridgeMessage(object payload)
        {
            if (_disposed || !IsEnclosureActive)
            {
                return;
            }

            GridEnclosurePatches.HandleChannelMessage(payload);
        }

        private static void OnVoxelChat(string message, ref bool sendToOthers)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;
            string input = message.Trim();
            int separator = input.IndexOfAny(new[] { ' ', '\t' });
            if (separator != 3 || !input.StartsWith("/rc", StringComparison.OrdinalIgnoreCase))
                return;
            input = input.Substring(separator + 1).TrimStart();
            separator = input.IndexOfAny(new[] { ' ', '\t' });
            string verb = separator < 0 ? input : input.Substring(0, separator);
            bool profiler = verb.Equals("voxelram", StringComparison.OrdinalIgnoreCase);
            if (!profiler && !verb.Equals("voxelcompact", StringComparison.OrdinalIgnoreCase))
                return;

            sendToOthers = false;
            string args = separator < 0 ? string.Empty : input.Substring(separator + 1);
            try
            {
                if (profiler)
                    Route3VoxelRamProfiler.Request(args, "/rc", ReplyVoxelChat, LogWarn);
                else
                    ReplyVoxelChat(Route3VoxelCompactionPatches.Command(args, "/rc"));
            }
            catch (Exception ex)
            {
                LogWarn("Voxel command failed: " + ex.Message);
            }
        }

        private static void ReplyVoxelChat(string message)
        {
            LogInfo(message);
            if (MyAPIUtilities.Static != null)
            {
                ((IMyUtilities)MyAPIUtilities.Static).ShowMessage(PluginName, message);
            }
        }

        private static void LogInfo(string message)
        {
            try
            {
                MyLog.Default?.WriteLine("[" + PluginName + "] " + message);
            }
            catch
            {
            }
        }

        private static void LogWarn(string message)
        {
            try
            {
                MyLog.Default?.WriteLine("[" + PluginName + "][WARN] " + message);
            }
            catch
            {
            }
        }
    }
}
