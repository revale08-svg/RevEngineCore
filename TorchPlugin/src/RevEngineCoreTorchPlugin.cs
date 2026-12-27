using System;
using NLog;
using Revale.Core.Layer2;
using Sandbox.ModAPI;
using Torch;
using Torch.API;
using Torch.API.Managers;
using Torch.API.Session;

namespace Rev.EngineCore.Torch
{
    /// <summary>
    /// Headless Torch dedicated-server engine optimization plugin for Space Engineers 1.
    /// Applies universal SE1 engine optimizations via Torch's built-in PatchManager with
    /// zero client rendering, GUI, 0Harmony, or gameplay-mod dependencies.
    /// </summary>
    public sealed class RevEngineCoreTorchPlugin : TorchPluginBase
    {
        public const string PluginVersion = "0.7.4";
        public const long EnclosureBridgeChannelId = GridEnclosureCodec.ChannelId;

        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        public static RevEngineCoreTorchPlugin Instance { get; private set; }

        private readonly object _bridgeLock = new object();
        private ITorchSessionManager _sessionManager;
        private bool _enclosureBridgeHooked;
        private volatile bool _disposed;

        public bool IsEnclosureBridgeHooked
        {
            get
            {
                lock (_bridgeLock)
                {
                    return _enclosureBridgeHooked;
                }
            }
        }

        public override void Init(ITorchBase torch)
        {
            base.Init(torch);
            Instance = this;
            _disposed = false;

            GridEnclosurePatches.SetActive(EngineCoreTorchPatchShim.IsEnclosurePatched);
            if (EngineCoreTorchPatchShim.IsEnclosurePatched)
            {
                GridEnclosurePatches.RegisterBusSampler();
            }

            Route5VoxelPrefetchPatches.SetActive(EngineCoreTorchPatchShim.IsRoute5Patched);

            _sessionManager = torch != null && torch.Managers != null
                ? torch.Managers.GetManager<ITorchSessionManager>()
                : null;
            if (_sessionManager != null)
            {
                _sessionManager.SessionStateChanged += OnSessionStateChanged;
                if (_sessionManager.CurrentSession != null)
                {
                    TorchSessionState currentState = _sessionManager.CurrentSession.State;
                    if (currentState == TorchSessionState.Loading)
                    {
                        Route3PlanetLoaderPatches.BeginSessionLoad();
                    }
                    else if (currentState == TorchSessionState.Loaded)
                    {
                        Route3PlanetLoaderPatches.SampleHeightMapLoadingSystemMemory();
                    }

                    if (currentState == TorchSessionState.Loading || currentState == TorchSessionState.Loaded)
                    {
                        HookEnclosureBridge();
                    }
                }
            }
            else
            {
                Log.Warn("RevEngineCoreTorch: ITorchSessionManager unavailable during Init; ModAPI enclosure bridge channel {0} not attached.", EnclosureBridgeChannelId);
            }

            Log.Info(
                "RevEngineCoreTorch v{0} initialized (headless server). EnclosureBridgeHooked={1}, Route7A={2}, Route5={3}, Route3={4} ({5}/3), Route3Mmap={6} ({7}/{8}), Route6={9}",
                PluginVersion,
                IsEnclosureBridgeHooked,
                EngineCoreTorchPatchShim.IsEnclosurePatched,
                EngineCoreTorchPatchShim.IsRoute5Patched,
                EngineCoreTorchPatchShim.IsRoute3Patched,
                Route3TelemetryBus.PatchedSiteCount,
                EngineCoreTorchPatchShim.IsRoute3MmapPatched,
                EngineCoreTorchPatchShim.AppliedRoute3MmapPatchCount,
                Route3MmapPlanetPatches.ExpectedPatchCount,
                EngineCoreTorchPatchShim.IsRoute6Patched);
        }

        private void OnSessionStateChanged(ITorchSession session, TorchSessionState newState)
        {
            if (_disposed)
            {
                return;
            }

            switch (newState)
            {
                case TorchSessionState.Loading:
                    GridEnclosurePatches.ResetSessionState();
                    Route3PlanetLoaderPatches.BeginSessionLoad();
                    Route6ServerPriorityPatches.ResetSessionState();
                    HookEnclosureBridge();
                    break;
                case TorchSessionState.Loaded:
                    Route3PlanetLoaderPatches.FlushDeferredLoadGcIfNeeded();
                    Log.Info(Route3MmapTelemetryBus.FormatSummary());
                    HookEnclosureBridge();
                    break;
                case TorchSessionState.Unloading:
                    Rev.EngineCore.Route3MmapCache.PruneOnSessionUnload(msg => Log.Info("RevEngineCoreTorch: " + msg));
                    UnhookEnclosureBridge();
                    GridEnclosurePatches.ResetSessionState();
                    Route3PlanetLoaderPatches.ResetSessionState();
                    Route6ServerPriorityPatches.ResetSessionState();
                    break;
            }
        }

        private void HookEnclosureBridge()
        {
            if (!EngineCoreTorchPatchShim.IsEnclosurePatched)
            {
                return;
            }

            lock (_bridgeLock)
            {
                if (_disposed || _enclosureBridgeHooked || !EngineCoreTorchPatchShim.IsEnclosurePatched)
                {
                    return;
                }

                MyAPIUtilities utilities = MyAPIUtilities.Static;
                if (utilities == null)
                {
                    Log.Warn("RevEngineCoreTorch: MyAPIUtilities.Static is null during session load; channel {0} enclosure bridge skipped.", EnclosureBridgeChannelId);
                    return;
                }

                try
                {
                    utilities.RegisterMessageHandler(EnclosureBridgeChannelId, OnEnclosureBridgeMessage);
                    _enclosureBridgeHooked = true;
                    Log.Info("RevEngineCoreTorch: hooked ModAPI Route 7A enclosure bridge on channel {0}.", EnclosureBridgeChannelId);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "RevEngineCoreTorch: failed hooking ModAPI enclosure bridge channel {0}.", EnclosureBridgeChannelId);
                }
            }
        }

        private void UnhookEnclosureBridge()
        {
            lock (_bridgeLock)
            {
                if (!_enclosureBridgeHooked)
                {
                    return;
                }

                _enclosureBridgeHooked = false;

                MyAPIUtilities utilities = MyAPIUtilities.Static;
                if (utilities == null)
                {
                    return;
                }

                try
                {
                    utilities.UnregisterMessageHandler(EnclosureBridgeChannelId, OnEnclosureBridgeMessage);
                    Log.Info("RevEngineCoreTorch: unhooked ModAPI Route 7A enclosure bridge on channel {0}.", EnclosureBridgeChannelId);
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, "RevEngineCoreTorch: error unhooking ModAPI enclosure bridge channel {0}.", EnclosureBridgeChannelId);
                }
            }
        }

        private void OnEnclosureBridgeMessage(object payload)
        {
            if (_disposed || !EngineCoreTorchPatchShim.IsEnclosurePatched)
            {
                return;
            }

            GridEnclosurePatches.HandleChannelMessage(payload);
        }

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_sessionManager != null)
            {
                try
                {
                    _sessionManager.SessionStateChanged -= OnSessionStateChanged;
                }
                catch
                {
                }

                _sessionManager = null;
            }

            UnhookEnclosureBridge();
            GridEnclosurePatches.ResetSessionState();
            GridEnclosurePatches.SetActive(false);
            GridEnclosureBus.RegisterCellSampler(null);
            Route5VoxelPrefetchPatches.SetActive(false);
            Route3MmapPlanetPatches.Shutdown();
            Route3VoxelCompactionPatches.SetRegistered(false);
            Route3PlanetLoaderPatches.ResetSessionState();
            Route6ServerPriorityPatches.ResetSessionState();
            if (ReferenceEquals(Instance, this))
            {
                Instance = null;
            }

            Log.Info("RevEngineCoreTorch v{0} disposed cleanly.", PluginVersion);
            base.Dispose();
        }
    }
}
