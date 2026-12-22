using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Rev.EngineCore;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Voxels;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace Revale.Core.Pulsar
{
    /// <summary>One atlas per client. Public lifecycle and channel methods run on the game thread.</summary>
    public sealed class Route7BAtlasWorkerService : IDisposable
    {
        private const int Width = Route7BAtlasCodec.Width;
        private const int Height = Route7BAtlasCodec.Height;
        private const int Free = 0, WorkerWriting = 1, ReadyForUpload = 2, GpuInFlight = 3;
        private const int CacheCapacity = 4;
        private const string TextureName = Route7BAtlasCodec.TextureName;
        private const long PlayerFields = unchecked((long)0xFFFFFFFFFFFF0000UL);
        // From high to low: 7 heading bits, 9 latitude bits, 10 longitude bits.
        private const long QuantizedPlayerFields = unchecked((long)0xFE00FF80FFC00000UL);
        private static readonly long OverlayCooldownTicks = Stopwatch.Frequency * 150 / 1000;
        private const float Diagonal = 0.57735026919f;
        private static readonly Vector3[] WaterProbeDirections =
        {
            new Vector3(1, 0, 0), new Vector3(-1, 0, 0),
            new Vector3(0, 1, 0), new Vector3(0, -1, 0),
            new Vector3(0, 0, 1), new Vector3(0, 0, -1),
            new Vector3(Diagonal, Diagonal, Diagonal), new Vector3(Diagonal, Diagonal, -Diagonal),
            new Vector3(Diagonal, -Diagonal, Diagonal), new Vector3(Diagonal, -Diagonal, -Diagonal),
            new Vector3(-Diagonal, Diagonal, Diagonal), new Vector3(-Diagonal, Diagonal, -Diagonal),
            new Vector3(-Diagonal, -Diagonal, Diagonal), new Vector3(-Diagonal, -Diagonal, -Diagonal)
        };

        private readonly Action<string> _logWarning;
        private readonly Action<object> _channelHandler;
        private BufferSlot _buf0 = new BufferSlot();
        private BufferSlot _buf1 = new BufferSlot();
        private readonly double[] _waterScratch = new double[4];
        private readonly float[] _bookmarks = new float[Route7BAtlasCodec.MaxBookmarks * 2];
        private readonly float[] _jobBookmarks = new float[Route7BAtlasCodec.MaxBookmarks * 2];
        private readonly WeatherFrontRecord[] _weather = new WeatherFrontRecord[WeatherFrontsBus.MaxFronts];
        private readonly WeatherFrontRecord[] _jobWeather = new WeatherFrontRecord[WeatherFrontsBus.MaxFronts];
        private readonly WeatherFrontProjected[] _projected = new WeatherFrontProjected[WeatherFrontsBus.MaxFronts];
        private readonly Route7BAtlasRasterizer.Workspace _rasterWorkspace = new Route7BAtlasRasterizer.Workspace();

        private bool _hooked, _disposed, _textureCreated, _ready;
        private TerrainKey _selected;
        private long _selection, _revision, _readyFlags;
        private long _failedBackoffUntilTicks, _nextOverlayQueueTicks;
        private float _seaNorm;
        private bool _water, _forceHeld, _forcePending;
        private long _bookmarkBody, _bookmarkRevision;
        private int _bookmarkCount, _progressMilli;
        private RenderKey _readyKey;
        private TerrainEntry[] _terrainCache;
        private Job _job;
        private Task _task;
        private long _terrainBuilds, _terrainCacheHits, _textureUploads;

        public Route7BAtlasWorkerService(Action<string> logWarning = null)
        {
            _logWarning = logWarning;
            _channelHandler = HandleChannelMessage;
        }

        public long TerrainBuildCount => Interlocked.Read(ref _terrainBuilds);
        public long TerrainCacheHitCount => Interlocked.Read(ref _terrainCacheHits);
        public long TextureUploadCount => Interlocked.Read(ref _textureUploads);
        public bool IsChannelHooked => _hooked;

        public void HookChannelOnGameThread()
        {
            if (_disposed || _hooked || MyAPIUtilities.Static == null) return;
            MyAPIUtilities.Static.RegisterMessageHandler(Route7BAtlasCodec.ChannelId, _channelHandler);
            _hooked = true;
        }

        public void HandleChannelMessage(object payload)
        {
            if (_disposed) return;
            try
            {
                if (Route7BAtlasCodec.TryDecodeQuery(payload, out long body, out uint mask, out long packed))
                {
                    HandleQuery((long[])payload, body, mask, packed);
                }
                else if (Route7BAtlasCodec.TryDecodeBookmarks(payload, out long bookmarkBody, out float[] uv, out int count))
                {
                    StoreBookmarks(bookmarkBody, uv, count);
                }
            }
            catch (Exception ex)
            {
                Warn("atlas query", ex);
            }
        }

        private void HandleQuery(long[] words, long body, uint mask, long packed)
        {
            if (!MyEntities.TryGetEntityById(body, out MyPlanet planet) || planet == null ||
                !planet.InScene || planet.Closed || planet.MarkedForClose || planet.PositionComp == null)
            {
                ClearSelection();
                return; // No FlagHandled: Layer 1 keeps its CPU atlas.
            }

            MyPlanetShapeProvider shape = planet.Provider?.Shape;
            IMyStorage storage = planet.Storage;
            if (shape == null || shape.Closed || storage == null || storage.MarkedForClose || storage.Closed)
            {
                ClearSelection();
                return;
            }

            TerrainKey terrain = new TerrainKey
            {
                Body = body, StorageName = planet.StorageName, AverageRadius = planet.AverageRadius,
                MinimumRadius = planet.MinimumRadius, MaximumRadius = planet.MaximumRadius,
                Center = planet.PositionComp.GetPosition()
            };
            if (string.IsNullOrEmpty(terrain.StorageName) || !Finite(terrain.MinimumRadius) ||
                !Finite(terrain.AverageRadius) || !Finite(terrain.MaximumRadius) ||
                !Finite(terrain.Center.X) || !Finite(terrain.Center.Y) || !Finite(terrain.Center.Z) ||
                terrain.MinimumRadius <= 0 || terrain.AverageRadius < terrain.MinimumRadius ||
                terrain.MaximumRadius < terrain.AverageRadius)
            {
                ClearSelection();
                return;
            }

            bool changed = !_selected.Matches(in terrain);
            if (changed)
            {
                ClearSelection();
                _selected = terrain;
            }
            bool force = (packed & Route7BAtlasCodec.ForceRefreshBit) != 0;
            bool forceEdge = force && !_forceHeld;
            _forceHeld = force;
            if (forceEdge)
            {
                _forcePending = true;
                _failedBackoffUntilTicks = 0;
            }
            if (changed || forceEdge)
                ReadSeaLevel(in terrain, shape, storage);

            bool weather = WeatherFrontsBus.TryReadSnapshot(out long weatherBody, out long weatherRevision,
                _weather, out int weatherCount) && weatherBody == body && weatherCount > 0;
            var key = new RenderKey
            {
                SurveyMask = mask,
                Meta = (packed & Route7BAtlasCodec.HasPlayerPosBit) == 0 ? packed & 0xFFL :
                    packed & (0xFFL | Route7BAtlasCodec.HasPlayerPosBit | QuantizedPlayerFields),
                BookmarkRevision = _bookmarkBody == body ? _bookmarkRevision : 0,
                WeatherRevision = weather ? weatherRevision : -1
            };
            bool needsJob = !_ready || _forcePending || !_readyKey.Matches(in key);
            if (needsJob && _task == null)
            {
                long now = Stopwatch.GetTimestamp();
                bool movementOnly = _ready && !_forcePending && _readyKey.MatchesExceptMovement(in key);
                if (now >= _failedBackoffUntilTicks && (!movementOnly || now >= _nextOverlayQueueTicks))
                    TryQueue(in key, in terrain, shape, storage, weather ? weatherCount : 0);
            }

            bool computing = needsJob || _task != null;
            long flags = Route7BAtlasCodec.FlagHandled | (computing ? Route7BAtlasCodec.FlagComputing : 0);
            if (_ready) flags |= Route7BAtlasCodec.FlagReady | _readyFlags;
            int progress = _task != null && _job.Selection == _selection ? Volatile.Read(ref _progressMilli) :
                (_ready && !_forcePending ? 1000 : 0);
            Route7BAtlasCodec.WriteReply(words, flags, _revision, progress);
        }

        private void StoreBookmarks(long body, float[] uv, int count)
        {
            int n = count * 2;
            if (_bookmarkBody == body && _bookmarkCount == count)
            {
                int i = 0;
                while (i < n && uv[i] == _bookmarks[i]) i++;
                if (i == n) return;
            }
            Array.Copy(uv, _bookmarks, n);
            _bookmarkBody = body;
            _bookmarkCount = count;
            _bookmarkRevision++;
        }

        private void ReadSeaLevel(in TerrainKey terrain, MyPlanetShapeProvider shape, IMyStorage storage)
        {
            _water = false;
            float range = terrain.MaximumRadius - terrain.MinimumRadius;
            _seaNorm = range > 0 ? Unit((terrain.AverageRadius - terrain.MinimumRadius) / range) : 0.5f;
            float avg = terrain.AverageRadius;
            foreach (Vector3 direction in WaterProbeDirections)
            {
                Vector3 surface;
                using (StoragePin pin = storage.Pin())
                {
                    if (!pin.Valid || shape.Closed) return;
                    if (!shape.ProjectToSurface(new Vector3(direction.X * avg, direction.Y * avg, direction.Z * avg), out surface))
                        continue;
                }
                Vector3D point = terrain.Center + new Vector3D(surface.X, surface.Y, surface.Z);
                _waterScratch[1] = double.NaN;
                if (!TrySampleExternalWater(point.X, point.Y, point.Z, _waterScratch)) continue;
                // Optional water plugin publishes absolute surface radius in [1], even when depth is zero.
                double radius = _waterScratch[1];
                if (!Finite(radius) || radius < terrain.MinimumRadius || radius > terrain.MaximumRadius) continue;
                _water = true;
                if (range > 0) _seaNorm = Unit((float)((radius - terrain.MinimumRadius) / range));
                return;
            }
        }

        private static bool TrySampleExternalWater(double x, double y, double z, double[] outSample)
        {
            var direct = AppDomain.CurrentDomain.GetData("Rev.WaterSampler.v1") as Func<double, double, double, double[], bool>;
            if (direct != null)
            {
                try { return direct(x, y, z, outSample); } catch { return false; }
            }
            return false;
        }

        private void TryQueue(in RenderKey key, in TerrainKey terrain, MyPlanetShapeProvider shape, IMyStorage storage,
            int weatherCount)
        {
            BufferSlot slot = _buf0.TryClaim() ? _buf0 : _buf1.TryClaim() ? _buf1 : null;
            if (slot == null) return;
            try
            {
                int bookmarkCount = _bookmarkBody == terrain.Body ? _bookmarkCount : 0;
                Array.Copy(_bookmarks, _jobBookmarks, bookmarkCount * 2);
                Array.Copy(_weather, _jobWeather, weatherCount);
                if (_terrainCache == null) _terrainCache = new TerrainEntry[CacheCapacity];
                var job = new Job
                {
                    Slot = slot, Selection = _selection, Key = key, Terrain = terrain, Shape = shape, Storage = storage,
                    WeatherCount = weatherCount, BookmarkCount = bookmarkCount, Water = _water,
                    SeaNorm = _seaNorm, RefreshTerrain = _forcePending, Cache = _terrainCache,
                    CacheIndex = FindTerrain(_terrainCache, in terrain), Cancellation = new CancellationTokenSource()
                };
                bool warm = !job.RefreshTerrain && job.CacheIndex >= 0;
                Interlocked.Exchange(ref _progressMilli, warm ? 1000 : 0);
                _job = job;
                _task = Task.Run(() => Run(job));
                _forcePending = false;
                _nextOverlayQueueTicks = Stopwatch.GetTimestamp() + OverlayCooldownTicks;
            }
            catch
            {
                _job?.Cancellation.Dispose();
                _job = null;
                slot.Release(WorkerWriting);
                BackOff();
                throw;
            }
        }

        private void Run(Job job)
        {
            CancellationToken ct = job.Cancellation.Token;
            BufferSlot slot = job.Slot;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!TryGetTerrain(job, ct, out TerrainEntry terrain)) return;
                int frontCount = ProjectFronts(job);
                Route7BAtlasCodec.UnpackMeta(job.Key.Meta, out byte biome, out bool hasPlayer, out _,
                    out float playerU, out float playerV, out double heading);
                if (slot.Pixels == null) slot.Pixels = new byte[Route7BAtlasCodec.RgbaByteCount];
                Route7BAtlasRasterizer.Render1024x512(terrain.Heights, terrain.MinObserved, terrain.MaxObserved,
                    job.SeaNorm, biome, job.Key.SurveyMask, _projected, frontCount, _jobBookmarks, job.BookmarkCount,
                    hasPlayer, playerU, playerV, heading, slot.Pixels, _rasterWorkspace, ct);
                ct.ThrowIfCancellationRequested();
                job.Flags = (job.Water ? Route7BAtlasCodec.FlagWaterSeaLevel : 0) |
                    (frontCount != 0 ? Route7BAtlasCodec.FlagWeatherComposited : 0);
                Volatile.Write(ref slot.State, ReadyForUpload);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            finally
            {
                slot.Release(WorkerWriting);
            }
        }

        private bool TryGetTerrain(Job job, CancellationToken ct, out TerrainEntry entry)
        {
            TerrainEntry[] cache = job.Cache;
            int index = job.CacheIndex;
            if (index >= 0 && !job.RefreshTerrain)
            {
                entry = cache[index];
                Promote(cache, index, in entry);
                Interlocked.Increment(ref _terrainCacheHits);
                return true;
            }
            if (index < 0) index = cache.Length - 1;
            // Reserve the old array but invalidate its key before overwriting any samples.
            float[] heights = cache[index].Heights ?? new float[Route7BAtlasCodec.PixelCount];
            cache[index].Key = default(TerrainKey);
            cache[index].Heights = heights;
            entry = default(TerrainEntry);
            using (StoragePin pin = job.Storage.Pin())
            {
                if (!pin.Valid || job.Shape.Closed) return false;
                if (!Sample(job, heights, ct, out float low, out float high)) return false;
                entry = new TerrainEntry { Key = job.Terrain, Heights = heights, MinObserved = low, MaxObserved = high };
            }
            Promote(cache, index, in entry);
            Interlocked.Increment(ref _terrainBuilds);
            return true;
        }

        private static int FindTerrain(TerrainEntry[] cache, in TerrainKey terrain)
        {
            for (int i = 0; i < cache.Length; i++)
                if (cache[i].Heights != null && cache[i].Key.Matches(in terrain)) return i;
            return -1;
        }

        private static void Promote(TerrainEntry[] cache, int index, in TerrainEntry entry)
        {
            for (int i = index; i > 0; i--) cache[i] = cache[i - 1];
            cache[0] = entry;
        }

        private bool Sample(Job job, float[] heights, CancellationToken ct, out float low, out float high)
        {
            low = 1f;
            high = 0f;
            float min = job.Terrain.MinimumRadius, avg = job.Terrain.AverageRadius;
            float range = job.Terrain.MaximumRadius - min;
            float inverseRange = range > 0f ? 1f / range : 0f;
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    if ((x & 63) == 0 && (ct.IsCancellationRequested || job.Storage.MarkedForClose)) return false;
                    Route7BAtlasRasterizer.PixelUnitDirection(x, y, out float dx, out float dy, out float dz);
                    if (!job.Shape.ProjectToSurface(new Vector3(dx * avg, dy * avg, dz * avg), out Vector3 surface))
                        return false;
                    float radius = surface.Length();
                    if (!Finite(radius)) return false;
                    float height = range > 0 ? Unit((radius - min) * inverseRange) : 0.5f;
                    heights[y * Width + x] = height;
                    low = Math.Min(low, height);
                    high = Math.Max(high, height);
                }
                if (((y + 1) & 15) == 0) Interlocked.Exchange(ref _progressMilli, (y + 1) * 1000 / Height);
            }
            return true;
        }

        private int ProjectFronts(Job job)
        {
            int n = 0;
            for (int i = 0; i < job.WeatherCount; i++)
            {
                WeatherFrontRecord f = _jobWeather[i];
                if (f.Intensity == 0) continue;
                Vector3D atlas = new Vector3D(f.CenterX, f.CenterY, f.CenterZ) - job.Terrain.Center;
                double distance = atlas.Length();
                if (!Finite(distance) || distance <= 0 ||
                    !Route7BAtlasRasterizer.DirectionToEquirectUv(atlas.X, atlas.Y, atlas.Z, out float u, out float v)) continue;
                double ratio = f.RadiusMeters / distance;
                float radius = (float)(ratio >= 1 ? Math.PI : Math.Asin(ratio));
                if (radius <= 0) continue;
                _projected[n++] = new WeatherFrontProjected(u, v, radius, f.Intensity, f.TintR, f.TintG, f.TintB);
            }
            return n;
        }

        public void UpdateOnGameThread()
        {
            if (_disposed || _task == null || !_task.IsCompleted) return;
            Task task = _task;
            Job job = _job;
            _task = null;
            _job = null;
            bool current = job.Selection == _selection && !job.Cancellation.IsCancellationRequested;
            job.Cancellation.Dispose();
            bool uploaded = false;
            try
            {
                if (task.IsFaulted)
                {
                    Warn("atlas worker", task.Exception.GetBaseException());
                    return;
                }
                if (!current || job.Storage.MarkedForClose ||
                    Volatile.Read(ref job.Slot.State) != ReadyForUpload) return;

                if (!_textureCreated)
                {
                    MyRenderProxy.CreateGeneratedTexture(TextureName, Width, Height, MyGeneratedTextureType.RGBA, 1, null, true, false);
                    _textureCreated = true;
                }
                if (Interlocked.CompareExchange(ref job.Slot.State, GpuInFlight, ReadyForUpload) != ReadyForUpload) return;
                try
                {
                    MyRenderProxy.UpdateGeneratedTexture(TextureName, job.Slot.Pixels, job.Slot.OnConsumed);
                }
                catch
                {
                    job.Slot.Release(GpuInFlight);
                    throw;
                }
                uploaded = true;
                _readyKey = job.Key;
                _readyFlags = job.Flags;
                _ready = true;
                _revision++;
                Interlocked.Increment(ref _textureUploads);
            }
            catch (Exception ex)
            {
                Warn("atlas upload", ex);
            }
            finally
            {
                job.Slot.Release(ReadyForUpload);
                if (current && !uploaded && !_forcePending)
                {
                    BackOff();
                    _forcePending = job.RefreshTerrain;
                }
            }
        }

        public void ResetSessionState()
        {
            if (_hooked)
            {
                MyAPIUtilities.Static?.UnregisterMessageHandler(Route7BAtlasCodec.ChannelId, _channelHandler);
                _hooked = false;
            }
            ClearSelection();
            bool slowJoin = false;
            if (_task != null)
            {
                try
                {
                    slowJoin = !_task.Wait(2000);
                    // A timeout does not make it safe to unload the unmanaged heightmaps.
                    if (slowJoin) _task.Wait();
                }
                catch (AggregateException)
                {
                    // A faulted or canceled task has exited and released its storage pin.
                }
                _job.Cancellation.Dispose();
                _task = null;
                _job = null;
            }
            _bookmarkBody = _bookmarkRevision = 0;
            _bookmarkCount = 0;
            _terrainCache = null;
            try
            {
                if (_textureCreated) MyRenderProxy.DestroyGeneratedTexture(TextureName);
            }
            finally
            {
                _textureCreated = false;
                // In-flight callbacks still own the old slots and may never fire after teardown.
                _buf0 = new BufferSlot();
                _buf1 = new BufferSlot();
            }
            if (slowJoin) _logWarning?.Invoke("Route 7B atlas worker took over 2 seconds to exit.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResetSessionState();
        }

        private void ClearSelection()
        {
            _failedBackoffUntilTicks = _nextOverlayQueueTicks = 0;
            if (_selected.Body == 0) return;
            _selected = default(TerrainKey);
            _selection++;
            _ready = _forceHeld = _forcePending = false;
            _job?.Cancellation.Cancel();
        }

        private void BackOff() => _failedBackoffUntilTicks = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;

        private void Warn(string context, Exception error) => _logWarning?.Invoke("Route 7B " + context + ": " + error.Message);
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static float Unit(float v) => v > 0 ? Math.Min(1f, v) : 0f;

        private sealed class BufferSlot
        {
            public int State;
            public byte[] Pixels;
            public readonly Action<byte[]> OnConsumed;

            public BufferSlot() { OnConsumed = Consume; }

            public bool TryClaim() => Interlocked.CompareExchange(ref State, WorkerWriting, Free) == Free;
            public void Release(int from) => Interlocked.CompareExchange(ref State, Free, from);

            private void Consume(byte[] data)
            {
                if (ReferenceEquals(data, Pixels)) Release(GpuInFlight);
            }
        }

        private struct RenderKey
        {
            public uint SurveyMask;
            public long Meta, BookmarkRevision, WeatherRevision;

            public bool Matches(in RenderKey other) => Meta == other.Meta && MatchesExceptMovement(in other);

            public bool MatchesExceptMovement(in RenderKey other) =>
                ((Meta ^ other.Meta) & ~PlayerFields) == 0 && SurveyMask == other.SurveyMask &&
                BookmarkRevision == other.BookmarkRevision && WeatherRevision == other.WeatherRevision;
        }

        private struct TerrainKey
        {
            public long Body;
            public string StorageName;
            public float MinimumRadius, AverageRadius, MaximumRadius;
            public Vector3D Center;

            public bool Matches(in TerrainKey other) => Body == other.Body && AverageRadius == other.AverageRadius &&
                MinimumRadius == other.MinimumRadius && MaximumRadius == other.MaximumRadius && StorageName == other.StorageName &&
                Center.X == other.Center.X && Center.Y == other.Center.Y && Center.Z == other.Center.Z;
        }

        private struct TerrainEntry
        {
            public TerrainKey Key;
            public float[] Heights;
            public float MinObserved, MaxObserved;
        }

        private sealed class Job
        {
            public BufferSlot Slot;
            public long Selection, Flags;
            public RenderKey Key;
            public TerrainKey Terrain;
            public MyPlanetShapeProvider Shape;
            public IMyStorage Storage;
            public int CacheIndex;
            public int WeatherCount, BookmarkCount;
            public float SeaNorm;
            public bool Water, RefreshTerrain;
            public TerrainEntry[] Cache;
            public CancellationTokenSource Cancellation;
        }
    }
}
