using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using Rev.EngineCore;
using Sandbox.Definitions;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Library;
using VRageMath;

namespace Revale.Core.Layer2
{
    /// <summary>
    /// Route 3B OS-level file-backed planet cubemaps + PUL-60 Close-order UAF fix.
    /// Shared headless Pulsar/Torch: ZERO HarmonyLib, ZERO Torch, ZERO DX11.
    /// </summary>
    public static class Route3MmapPlanetPatches
    {
        public const int ExpectedPatchCount = 5;

        private const BindingFlags StaticPublic = BindingFlags.Static | BindingFlags.Public;
        private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
        private const BindingFlags DeclaredNonPublic = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly string[] FaceNames = { "front", "back", "left", "right", "up", "down" };
        private static readonly ConcurrentDictionary<object, Route3MmapViewLease> Leases =
            new ConcurrentDictionary<object, Route3MmapViewLease>();

        private static readonly FieldInfo HeightRealRes = typeof(MyHeightmapFace).GetField("m_realResolution", InstanceNonPublic);
        private static readonly FieldInfo HeightPixelSize = typeof(MyHeightmapFace).GetField("m_pixelSizeFour", InstanceNonPublic);
        private static readonly FieldInfo HeightBounds = typeof(MyHeightmapFace).GetField("m_bounds", InstanceNonPublic);
        private static readonly FieldInfo HeightBuffer = typeof(MyHeightmapFace).GetField("m_dataBuffer", InstanceNonPublic);
        private static readonly FieldInfo HeightPersistent = typeof(MyHeightmapFace).GetField("<IsPersistent>k__BackingField", InstanceNonPublic);
        private static readonly Type HeightBoxType = typeof(MyHeightmapFace).GetNestedType("Box2I", BindingFlags.NonPublic);
        private static readonly FieldInfo CubemapBuffer = typeof(MyCubemapData<byte>).GetField("m_dataBuffer", InstanceNonPublic);
        private static readonly FieldInfo CubemapRealRes = typeof(MyCubemapData<byte>).GetField("m_realResolution", InstanceNonPublic);
        private static readonly Type HeightWrapped = typeof(MyHeightCubemap).BaseType;
        private static readonly Type ByteWrapped = typeof(MyCubemap).BaseType;
        private static readonly FieldInfo HeightFaces = HeightWrapped == null ? null : HeightWrapped.GetField("m_faces", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo HeightResField = HeightWrapped == null ? null : HeightWrapped.GetField("m_resolution", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo HeightNameField = HeightWrapped == null ? null : HeightWrapped.GetField("<Name>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ByteFaces = ByteWrapped == null ? null : ByteWrapped.GetField("m_faces", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ByteResField = ByteWrapped == null ? null : ByteWrapped.GetField("m_resolution", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ProviderPath = typeof(MyPlanetStorageProvider).GetField("m_path", InstanceNonPublic);
        private static readonly FieldInfo ProviderClosed = typeof(MyPlanetStorageProvider).GetField("<Closed>k__BackingField", InstanceNonPublic);
        private static readonly FieldInfo TextureProviderMod = typeof(MyPlanetTextureMapProvider).GetField("m_mod", InstanceNonPublic);
        private static readonly MethodInfo GetPlanetMapsMethod = typeof(MyPlanetTextureMapProvider).GetMethod("GetPlanetMaps", DeclaredNonPublic, null,
            new[] { typeof(string), typeof(MyModContext), typeof(MyPlanetMapTypeSet), typeof(MyCubemap[]).MakeByRefType() }, null);

        private static volatile Action<string> s_logWarn;
        private static int s_warnLogged;
        private static int s_active;

        [ThreadStatic]
        private static int s_skipHeightPostfix;

        public static bool IsPatched
        {
            get { return Route3MmapTelemetryBus.IsPatchActive; }
        }

        public static void SetActive(bool active)
        {
            s_active = active ? 1 : 0;
            Route3MmapTelemetryBus.SetPatchActive(active, active ? ExpectedPatchCount : Route3MmapTelemetryBus.PatchedCount);
        }

        public static void Shutdown()
        {
            // Disable new warm loads/bakes cleanly WITHOUT ForceDisposing live leases:
            // live MyHeightmapFace/MyCubemapData instances or native VrPlanetShape may still reference mapped pointers
            // until their own Dispose() runs or the process exits.
            s_active = 0;
            Route3MmapTelemetryBus.SetPatchActive(false, 0);
        }

        private static bool ValidateRequiredFields(Action<string> logWarn)
        {
            string missing = null;
            if (HeightRealRes == null) missing = "MyHeightmapFace.m_realResolution";
            else if (HeightPixelSize == null) missing = "MyHeightmapFace.m_pixelSizeFour";
            else if (HeightBounds == null) missing = "MyHeightmapFace.m_bounds";
            else if (HeightBuffer == null) missing = "MyHeightmapFace.m_dataBuffer";
            else if (HeightPersistent == null) missing = "MyHeightmapFace.<IsPersistent>k__BackingField";
            else if (HeightBoxType == null) missing = "MyHeightmapFace+Box2I";
            else if (CubemapBuffer == null) missing = "MyCubemapData<byte>.m_dataBuffer";
            else if (CubemapRealRes == null) missing = "MyCubemapData<byte>.m_realResolution";
            else if (HeightFaces == null) missing = "MyWrappedCubemap<MyHeightmapFace>.m_faces";
            else if (HeightResField == null) missing = "MyWrappedCubemap<MyHeightmapFace>.m_resolution";
            else if (HeightNameField == null) missing = "MyWrappedCubemap<MyHeightmapFace>.<Name>k__BackingField";
            else if (ByteFaces == null) missing = "MyWrappedCubemap<MyCubemapData<byte>>.m_faces";
            else if (ByteResField == null) missing = "MyWrappedCubemap<MyCubemapData<byte>>.m_resolution";
            else if (ProviderPath == null) missing = "MyPlanetStorageProvider.m_path";
            else if (ProviderClosed == null) missing = "MyPlanetStorageProvider.<Closed>k__BackingField";
            else if (TextureProviderMod == null) missing = "MyPlanetTextureMapProvider.m_mod";
            else if (GetPlanetMapsMethod == null) missing = "MyPlanetTextureMapProvider.GetPlanetMaps";

            if (missing != null)
            {
                if (logWarn != null)
                {
                    logWarn("Route 3B mmap disabled (fail-closed): missing SE 1.211 reflection field " + missing);
                }

                return false;
            }

            return true;
        }

        internal static List<PatchTargetSpec> GetPatchTargetSpecs(EngineHookConfig config, Action<string> logInfo, Action<string> logWarn)
        {
            s_logWarn = logWarn;
            List<PatchTargetSpec> specs = new List<PatchTargetSpec>(ExpectedPatchCount);
            if (!ValidateRequiredFields(logWarn))
            {
                return specs;
            }

            Type patchType = typeof(Route3MmapPlanetPatches);

            AddTargetSpec(
                specs,
                "MyPlanetStorageProvider.Close",
                EngineHookIlGuard.Resolve(typeof(MyPlanetStorageProvider), "Close", typeof(void),
                    Type.EmptyTypes, "MyPlanetStorageProvider.Close", config, logInfo, logWarn),
                patchType.GetMethod(nameof(ClosePrefix), StaticPublic),
                null,
                logWarn);

            AddTargetSpec(
                specs,
                "MyPlanetTextureMapProvider.GetHeightMap",
                EngineHookIlGuard.Resolve(typeof(MyPlanetTextureMapProvider), "GetHeightMap", typeof(MyHeightCubemap),
                    new[] { typeof(string), typeof(MyModContext) }, "MyPlanetTextureMapProvider.GetHeightMap", config, logInfo, logWarn),
                patchType.GetMethod(nameof(GetHeightMapPrefix), StaticPublic),
                patchType.GetMethod(nameof(GetHeightMapPostfix), StaticPublic),
                logWarn);

            // Target GetMaps(MyPlanetMapTypeSet) instead of private GetPlanetMaps(...):
            // SE 1.211's GetPlanetMaps contains a C# exception filter (`catch (Exception) when (!(ex is OOM))`)
            // that Harmony 2.4.2's ILGenerator cannot re-emit ("Incorrect code generation for exception block").
            // GetMaps is 6 lines of filter-free IL and cleanly composes with Route 3A / Performance transpilers.
            AddTargetSpec(
                specs,
                "MyPlanetTextureMapProvider.GetMaps",
                EngineHookIlGuard.Resolve(typeof(MyPlanetTextureMapProvider), "GetMaps", typeof(MyCubemap[]),
                    new[] { typeof(MyPlanetMapTypeSet) }, "MyPlanetTextureMapProvider.GetMaps", config, logInfo, logWarn),
                patchType.GetMethod(nameof(GetMapsPrefix), StaticPublic),
                null,
                logWarn);

            AddTargetSpec(
                specs,
                "MyHeightmapFace.Dispose",
                EngineHookIlGuard.Resolve(typeof(MyHeightmapFace), "Dispose", typeof(void),
                    Type.EmptyTypes, "MyHeightmapFace.Dispose", config, logInfo, logWarn),
                null,
                patchType.GetMethod(nameof(HeightmapFaceDisposePostfix), StaticPublic),
                logWarn);

            AddTargetSpec(
                specs,
                "MyCubemapData<byte>.Dispose",
                EngineHookIlGuard.Resolve(typeof(MyCubemapData<byte>), "Dispose", typeof(void),
                    Type.EmptyTypes, "MyCubemapData<byte>.Dispose", config, logInfo, logWarn),
                patchType.GetMethod(nameof(CubemapDataDisposePrefix), StaticPublic),
                null,
                logWarn);

            // Dispose and replacement hooks are interdependent: register all five or none.
            if (specs.Count != ExpectedPatchCount)
                specs.Clear();
            return specs;
        }

        public static bool ClosePrefix(MyPlanetStorageProvider __instance)
        {
            if (__instance == null)
            {
                return true;
            }

            try
            {
                if (__instance.Closed)
                {
                    return false;
                }

                Exception firstError = null;
                MyPlanetShapeProvider shape = __instance.Shape;
                if (shape != null)
                {
                    try
                    {
                        shape.Close();
                    }
                    catch (Exception ex)
                    {
                        firstError = ex;
                    }
                }

                MyPlanetMaterialProvider material = __instance.Material;
                if (material != null)
                {
                    try
                    {
                        material.Close();
                    }
                    catch (Exception ex)
                    {
                        if (firstError == null) firstError = ex;
                    }

                    try
                    {
                        MyHeightMapLoadingSystem maps = MySession.Static == null ? null : MySession.Static.GetComponent<MyHeightMapLoadingSystem>();
                        if (maps != null)
                        {
                            MyPlanetGeneratorDefinition generator = __instance.Generator;
                            if (generator != null && generator.MaterialBlending.Texture != null)
                            {
                                maps.ReleaseTilesetMap(generator.MaterialBlending.Texture);
                            }

                            string path = ProviderPath == null ? null : ProviderPath.GetValue(__instance) as string;
                            if (path != null)
                            {
                                maps.ReleaseHeightMap(path);
                                maps.ReleasePlanetMap(path);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (firstError == null) firstError = ex;
                    }
                }

                if (ProviderClosed != null)
                {
                    ProviderClosed.SetValue(__instance, true);
                }

                if (firstError != null)
                {
                    Fallback(firstError);
                }
                else
                {
                    Route3MmapTelemetryBus.RecordCloseOrderFix();
                }

                return false;
            }
            catch (Exception ex)
            {
                Fallback(ex);
                return true;
            }
        }

        public static bool GetHeightMapPrefix(MyPlanetTextureMapProvider __instance, string folderName, MyModContext context, ref MyHeightCubemap __result)
        {
            s_skipHeightPostfix = 0;
            if (s_active == 0 || !Route3MmapCache.IsEnabled)
            {
                return true;
            }

            try
            {
                MyHeightCubemap mapped;
                if (!TryLoadHeightWarm(folderName, context, out mapped) || mapped == null)
                {
                    return true;
                }

                __result = mapped;
                s_skipHeightPostfix = 1;
                Route3MmapTelemetryBus.RecordHeightHit();
                return false;
            }
            catch (Exception ex)
            {
                Fallback(ex);
                return true;
            }
        }

        public static void GetHeightMapPostfix(MyPlanetTextureMapProvider __instance, string folderName, MyModContext context, ref MyHeightCubemap __result)
        {
            int skip = s_skipHeightPostfix;
            s_skipHeightPostfix = 0;
            if (skip != 0 || s_active == 0 || !Route3MmapCache.IsEnabled || __result == null)
            {
                return;
            }

            try
            {
                TryBakeAndSwapHeight(__result, folderName, context);
            }
            catch (Exception ex)
            {
                Fallback(ex);
            }
        }

        public static bool GetMapsPrefix(MyPlanetTextureMapProvider __instance, MyPlanetMapTypeSet types, ref MyCubemap[] __result)
        {
            if (s_active == 0 || !Route3MmapCache.IsEnabled || __instance == null)
            {
                return true;
            }

            try
            {
                string folder = __instance.TexturePath;
                if (string.IsNullOrEmpty(folder))
                {
                    return true;
                }

                MyHeightMapLoadingSystem cache = MySession.Static == null ? null : MySession.Static.GetComponent<MyHeightMapLoadingSystem>();
                if (cache == null)
                {
                    return true;
                }

                MyCubemap[] existing;
                if (cache.TryGet(folder, out existing))
                {
                    __result = existing;
                    return false;
                }

                MyModContext context = TextureProviderMod == null ? null : TextureProviderMod.GetValue(__instance) as MyModContext;
                MyCubemap[] mapped;
                if (TryLoadMapsWarm(folder, context, types, out mapped) && mapped != null)
                {
                    cache.Cache(folder, ref mapped);
                    __result = mapped;
                    Route3MmapTelemetryBus.RecordMapHit();
                    return false;
                }

                // Cold miss: invoke Keen's private GetPlanetMaps directly, bake + swap to MapViewOfFile
                // while `loaded` is strictly thread-private (zero concurrent MapCache readers), then publish atomically.
                object[] args = new object[] { folder, context, types, null };
                try
                {
                    GetPlanetMapsMethod.Invoke(__instance, args);
                }
                catch (TargetInvocationException tie)
                {
                    if (tie.InnerException is OutOfMemoryException)
                    {
                        throw tie.InnerException;
                    }

                    Fallback(tie.InnerException ?? tie);
                    return true;
                }

                MyCubemap[] loaded = args[3] as MyCubemap[];
                if (loaded == null)
                {
                    return true;
                }

                try
                {
                    TryBakeAndSwapMaps(loaded, folder, context, types);
                }
                catch (Exception ex)
                {
                    Fallback(ex);
                }

                cache.Cache(folder, ref loaded);
                if (Route3TelemetryBus.IsPatchActive && MyVRage.Platform != null && MyVRage.Platform.System != null)
                {
                    Route3PlanetLoaderPatches.InterceptGetMapsCollectGC(MyVRage.Platform.System, GC.MaxGeneration, GCCollectionMode.Default);
                }

                __result = loaded;
                return false;
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Fallback(ex);
                return true;
            }
        }

        public static void HeightmapFaceDisposePostfix(MyHeightmapFace __instance)
        {
            try
            {
                if (__instance == null || IsForbiddenHeightFace(__instance))
                {
                    return;
                }

                ReleaseLease(__instance);
            }
            catch (Exception ex)
            {
                Fallback(ex);
            }
        }

        // unsafe: sets __instance.Data (byte*) to null so the OS-mapped pointer is not freed as managed heap memory on Dispose.
        public static unsafe bool CubemapDataDisposePrefix(MyCubemapData<byte> __instance)
        {
            if (__instance == null)
            {
                return true;
            }

            try
            {
                object buffer = CubemapBuffer == null ? null : CubemapBuffer.GetValue(__instance);
                if (buffer != null)
                {
                    return true;
                }

                __instance.Data = null;
                ReleaseLease(__instance);
                return false;
            }
            catch (Exception ex)
            {
                Fallback(ex);
                return true;
            }
        }

        // unsafe: reads ushort* face pointers from the memory-mapped heightmap view (via TryPin) and passes them to CreateHeightFace.
        private static unsafe bool TryLoadHeightWarm(string folderName, MyModContext context, out MyHeightCubemap cubemap)
        {
            cubemap = null;
            string path = HeightCachePath(folderName, context);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            // Stream-parse ONLY the 128-byte header + pruning tree; never File.ReadAllBytes (which would read 48 MB into heap).
            Route3RphmHeader header;
            Route3MmapHeightFaceMeta[] pruning;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!Route3MmapCodec.TryParseRphmHeader(fs, true, out header, out pruning))
                {
                    return false;
                }
            }

            Route3MmapViewLease lease;
            if (!Route3MmapViewLease.TryOpenRead(path, Route3MmapFormat.FaceCount, out lease))
            {
                return false;
            }

            if (lease.Length != header.ExpectedFileLength)
            {
                lease.ForceDispose();
                return false;
            }

            byte* basePtr;
            if (!TryPin(lease, out basePtr))
            {
                lease.ForceDispose();
                return false;
            }

            MyHeightmapFace[] faces = new MyHeightmapFace[Route3MmapFormat.FaceCount];
            try
            {
                for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
                {
                    ushort* data = (ushort*)(basePtr + header.FaceOffsets[i]);
                    faces[i] = CreateHeightFace(header.Resolution, data, pruning[i]);
                    Leases[faces[i]] = lease;
                }

                cubemap = CreateHeightCubemap(BuildCubemapName(context, folderName), faces, header.Resolution);
                if (cubemap == null)
                {
                    throw new InvalidOperationException("uninitialized MyHeightCubemap");
                }

                return true;
            }
            catch (Exception)
            {
                for (int i = 0; i < faces.Length; i++)
                {
                    Route3MmapViewLease ignored;
                    if (faces[i] != null)
                    {
                        Leases.TryRemove(faces[i], out ignored);
                    }
                }

                lease.ForceDispose();
                cubemap = null;
                return false;
            }
        }

        // unsafe: writes ushort* face pointers from the memory-mapped view into live MyHeightmapFace.Data fields.
        private static unsafe void TryBakeAndSwapHeight(MyHeightCubemap cubemap, string folderName, MyModContext context)
        {
            if (cubemap == null || cubemap.Faces == null || cubemap.Faces.Length != Route3MmapFormat.FaceCount)
            {
                return;
            }

            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                if (IsForbiddenHeightFace(cubemap.Faces[i]) || cubemap.Faces[i].Data == null)
                {
                    return;
                }
            }

            int resolution = cubemap.Resolution;
            int stride = cubemap.Faces[0].RowStride;
            if (stride != Route3MmapFormat.PaddedStride(resolution))
            {
                return;
            }

            int cells = stride * stride;
            ushort[][] faces = new ushort[Route3MmapFormat.FaceCount][];
            Route3MmapHeightFaceMeta[] pruning = new Route3MmapHeightFaceMeta[Route3MmapFormat.FaceCount];
            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                faces[i] = CopyU16(cubemap.Faces[i].Data, cells);
                pruning[i] = CapturePruning(cubemap.Faces[i]);
            }

            string path = HeightCachePath(folderName, context);
            if (string.IsNullOrEmpty(path)
                || !Route3MmapCache.TryAtomicWriteStream(path, fs => Route3MmapCodec.WriteRphm(fs, resolution, 0u, faces, pruning)))
            {
                return;
            }

            Route3RphmHeader header;
            Route3MmapHeightFaceMeta[] parsed;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!Route3MmapCodec.TryParseRphmHeader(fs, true, out header, out parsed))
                {
                    return;
                }
            }

            Route3MmapViewLease lease;
            if (!Route3MmapViewLease.TryOpenRead(path, Route3MmapFormat.FaceCount, out lease))
            {
                return;
            }

            if (lease.Length != header.ExpectedFileLength)
            {
                lease.ForceDispose();
                return;
            }

            byte* basePtr;
            if (!TryPin(lease, out basePtr))
            {
                lease.ForceDispose();
                return;
            }

            long freed = 0;
            int attached = 0;
            try
            {
                for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
                {
                    MyHeightmapFace face = cubemap.Faces[i];
                    freed += SwapHeightPointer(face, (ushort*)(basePtr + header.FaceOffsets[i]), lease);
                    attached++;
                }
            }
            catch (Exception)
            {
                ReleaseRemainingLeaseRefs(lease, Route3MmapFormat.FaceCount, attached);
                throw;
            }

            Route3MmapTelemetryBus.RecordHeightBake();
            Route3MmapTelemetryBus.RecordFreedHeap(freed);
        }

        // unsafe: reads byte* face pointers from the memory-mapped material-map view (via TryPin) and passes them to CreateByteFace.
        private static unsafe bool TryLoadMapsWarm(string folder, MyModContext context, MyPlanetMapTypeSet mapsToUse, out MyCubemap[] maps)
        {
            maps = null;
            uint requestedMask = (uint)mapsToUse;
            if (requestedMask == 0)
            {
                return false;
            }

            string path = MapsCachePath(folder, context, requestedMask);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            // Stream-parse ONLY the 128-byte header; never File.ReadAllBytes (which would read 72 MB into heap).
            Route3RpmmHeader header;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!Route3MmapCodec.TryParseRpmmHeader(fs, true, out header))
                {
                    return false;
                }
            }

            // Present channels in the file must be a non-empty subset of the requested mask.
            uint presentMask = header.ChannelMask;
            if (presentMask == 0 || (presentMask & ~requestedMask) != 0)
            {
                return false;
            }

            int faceRefs = Route3MmapCodec.CountChannels(presentMask) * Route3MmapFormat.FaceCount;
            if (faceRefs <= 0)
            {
                return false;
            }

            Route3MmapViewLease lease;
            if (!Route3MmapViewLease.TryOpenRead(path, faceRefs, out lease))
            {
                return false;
            }

            if (lease.Length != header.ExpectedFileLength)
            {
                lease.ForceDispose();
                return false;
            }

            byte* basePtr;
            if (!TryPin(lease, out basePtr))
            {
                lease.ForceDispose();
                return false;
            }

            List<MyCubemapData<byte>> attached = new List<MyCubemapData<byte>>(faceRefs);
            try
            {
                maps = new MyCubemap[4];
                for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount; ch++)
                {
                    if ((presentMask & (1u << ch)) == 0)
                    {
                        continue;
                    }

                    MyCubemapData<byte>[] faces = new MyCubemapData<byte>[Route3MmapFormat.FaceCount];
                    for (int face = 0; face < Route3MmapFormat.FaceCount; face++)
                    {
                        long offset = header.FaceOffsets[ch * Route3MmapFormat.FaceCount + face];
                        faces[face] = CreateByteFace(header.Resolution, basePtr + offset);
                        Leases[faces[face]] = lease;
                        attached.Add(faces[face]);
                    }

                    maps[ch] = CreateByteCubemap(faces, header.Resolution);
                }

                return true;
            }
            catch (Exception)
            {
                for (int i = 0; i < attached.Count; i++)
                {
                    Route3MmapViewLease ignored;
                    Leases.TryRemove(attached[i], out ignored);
                }

                lease.ForceDispose();
                maps = null;
                return false;
            }
        }

        // unsafe: accesses byte* face Data fields (MyCubemapData<byte>.Data) for baking, and writes byte* pointers from the mapped view.
        private static unsafe void TryBakeAndSwapMaps(MyCubemap[] maps, string folder, MyModContext context, MyPlanetMapTypeSet mapsToUse)
        {
            uint requestedMask = (uint)mapsToUse;
            if (requestedMask == 0)
            {
                return;
            }

            uint presentMask = 0;
            int resolution = 0;
            for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount && ch < maps.Length; ch++)
            {
                if (maps[ch] == null || maps[ch].Faces == null)
                {
                    continue;
                }

                presentMask |= 1u << ch;
                resolution = maps[ch].Resolution;
            }

            if (presentMask == 0 || resolution <= 0)
            {
                return;
            }

            int stride = Route3MmapFormat.PaddedStride(resolution);
            int cells = stride * stride;
            int present = Route3MmapCodec.CountChannels(presentMask);
            byte[][] packed = new byte[present * Route3MmapFormat.FaceCount][];
            int packedIndex = 0;
            for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount; ch++)
            {
                if ((presentMask & (1u << ch)) == 0)
                {
                    continue;
                }

                MyCubemap cubemap = maps[ch];
                if (cubemap.Faces.Length != Route3MmapFormat.FaceCount)
                {
                    return;
                }

                for (int face = 0; face < Route3MmapFormat.FaceCount; face++)
                {
                    MyCubemapData<byte> data = cubemap.Faces[face];
                    if (data == null || data.Data == null)
                    {
                        return;
                    }

                    packed[packedIndex++] = CopyU8(data.Data, cells);
                }
            }

            // Cache key MUST use requestedMask (matching GetPlanetMapsPrefix lookup), while header stores presentMask.
            string path = MapsCachePath(folder, context, requestedMask);
            if (string.IsNullOrEmpty(path)
                || !Route3MmapCache.TryAtomicWriteStream(path, fs => Route3MmapCodec.WriteRpmm(fs, resolution, 0u, presentMask, packed)))
            {
                return;
            }

            Route3RpmmHeader header;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!Route3MmapCodec.TryParseRpmmHeader(fs, true, out header) || header.ChannelMask != presentMask)
                {
                    return;
                }
            }

            int faceRefs = present * Route3MmapFormat.FaceCount;
            Route3MmapViewLease lease;
            if (!Route3MmapViewLease.TryOpenRead(path, faceRefs, out lease))
            {
                return;
            }

            if (lease.Length != header.ExpectedFileLength)
            {
                lease.ForceDispose();
                return;
            }

            byte* basePtr;
            if (!TryPin(lease, out basePtr))
            {
                lease.ForceDispose();
                return;
            }

            long freed = 0;
            int attached = 0;
            try
            {
                for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount; ch++)
                {
                    if ((presentMask & (1u << ch)) == 0 || maps[ch] == null)
                    {
                        continue;
                    }

                    for (int face = 0; face < Route3MmapFormat.FaceCount; face++)
                    {
                        long offset = header.FaceOffsets[ch * Route3MmapFormat.FaceCount + face];
                        freed += SwapBytePointer(maps[ch].Faces[face], basePtr + offset, lease);
                        attached++;
                    }
                }
            }
            catch (Exception)
            {
                ReleaseRemainingLeaseRefs(lease, faceRefs, attached);
                throw;
            }

            Route3MmapTelemetryBus.RecordMapBake();
            Route3MmapTelemetryBus.RecordFreedHeap(freed);
        }

        // unsafe: takes a ushort* pointer from a MapViewOfFile lease and stores it directly in MyHeightmapFace.Data (no managed copy).
        private static unsafe MyHeightmapFace CreateHeightFace(int resolution, ushort* data, Route3MmapHeightFaceMeta pruning)
        {
            MyHeightmapFace face = (MyHeightmapFace)FormatterServices.GetUninitializedObject(typeof(MyHeightmapFace));
            if (HeightRealRes != null)
            {
                HeightRealRes.SetValue(face, resolution + 2);
            }

            face.Resolution = resolution;
            face.ResolutionMinusOne = resolution - 1;
            if (HeightPixelSize != null)
            {
                HeightPixelSize.SetValue(face, 4f / (float)resolution);
            }

            if (HeightBounds != null && HeightBoxType != null)
            {
                object box = Activator.CreateInstance(HeightBoxType, Vector2I.Zero, new Vector2I(resolution - 1, resolution - 1));
                HeightBounds.SetValue(face, box);
            }

            if (HeightBuffer != null)
            {
                HeightBuffer.SetValue(face, null);
            }

            face.Data = data;
            if (HeightPersistent != null)
            {
                HeightPersistent.SetValue(face, false);
            }

            ApplyPruning(face, pruning);
            return face;
        }

        // unsafe: takes a byte* pointer from a MapViewOfFile lease and stores it directly in MyCubemapData<byte>.Data (no managed copy).
        private static unsafe MyCubemapData<byte> CreateByteFace(int resolution, byte* data)
        {
            MyCubemapData<byte> face = (MyCubemapData<byte>)FormatterServices.GetUninitializedObject(typeof(MyCubemapData<byte>));
            if (CubemapRealRes != null)
            {
                CubemapRealRes.SetValue(face, resolution + 2);
            }

            face.Resolution = resolution;
            face.ResolutionMinusOne = resolution - 1;
            if (CubemapBuffer != null)
            {
                CubemapBuffer.SetValue(face, null);
            }

            face.Data = data;
            return face;
        }

        private static MyHeightCubemap CreateHeightCubemap(string name, MyHeightmapFace[] faces, int resolution)
        {
            MyHeightCubemap cubemap = (MyHeightCubemap)FormatterServices.GetUninitializedObject(typeof(MyHeightCubemap));
            if (HeightFaces != null)
            {
                HeightFaces.SetValue(cubemap, faces);
            }

            if (HeightResField != null)
            {
                HeightResField.SetValue(cubemap, resolution);
            }

            if (HeightNameField != null)
            {
                HeightNameField.SetValue(cubemap, name);
            }

            return cubemap;
        }

        private static MyCubemap CreateByteCubemap(MyCubemapData<byte>[] faces, int resolution)
        {
            MyCubemap cubemap = (MyCubemap)FormatterServices.GetUninitializedObject(typeof(MyCubemap));
            if (ByteFaces != null)
            {
                ByteFaces.SetValue(cubemap, faces);
            }

            if (ByteResField != null)
            {
                ByteResField.SetValue(cubemap, resolution);
            }

            return cubemap;
        }

        private static void ApplyPruning(MyHeightmapFace face, Route3MmapHeightFaceMeta pruning)
        {
            if (pruning == null || !pruning.HasPruningTree || pruning.Levels == null)
            {
                // Preserve vanilla PruningTree == null for non-8*4^k resolutions (e.g. 1024^2 / 4096^2) so QueryHeight returns Intersects!
                face.Root = default(MyHeightmapFace.HeightmapNode);
                face.PruningTree = null;
                return;
            }

            MyHeightmapFace.HeightmapNode root = default(MyHeightmapFace.HeightmapNode);
            root.Min = pruning.RootMin;
            root.Max = pruning.RootMax;
            face.Root = root;
            if (pruning.Levels.Length == 0)
            {
                face.PruningTree = Array.Empty<MyHeightmapFace.HeightmapLevel>();
                return;
            }

            MyHeightmapFace.HeightmapLevel[] levels = new MyHeightmapFace.HeightmapLevel[pruning.Levels.Length];
            for (int i = 0; i < pruning.Levels.Length; i++)
            {
                Route3MmapHeightLevel src = pruning.Levels[i] ?? new Route3MmapHeightLevel();
                MyHeightmapFace.HeightmapLevel level = default(MyHeightmapFace.HeightmapLevel);
                level.Res = src.Res;
                int nodeCount = src.Nodes == null ? 0 : src.Nodes.Length;
                MyHeightmapFace.HeightmapNode[] nodes = new MyHeightmapFace.HeightmapNode[nodeCount];
                for (int n = 0; n < nodeCount; n++)
                {
                    nodes[n].Min = src.Nodes[n].Min;
                    nodes[n].Max = src.Nodes[n].Max;
                }

                level.Nodes = nodes;
                levels[i] = level;
            }

            face.PruningTree = levels;
        }

        private static Route3MmapHeightFaceMeta CapturePruning(MyHeightmapFace face)
        {
            Route3MmapHeightFaceMeta meta = new Route3MmapHeightFaceMeta();
            meta.RootMin = face.Root.Min;
            meta.RootMax = face.Root.Max;
            MyHeightmapFace.HeightmapLevel[] tree = face.PruningTree;
            if (tree == null)
            {
                meta.HasPruningTree = false;
                meta.Levels = null;
                return meta;
            }

            meta.HasPruningTree = true;
            meta.Levels = new Route3MmapHeightLevel[tree.Length];
            for (int i = 0; i < tree.Length; i++)
            {
                Route3MmapHeightLevel level = new Route3MmapHeightLevel();
                level.Res = tree[i].Res;
                MyHeightmapFace.HeightmapNode[] nodes = tree[i].Nodes;
                int count = nodes == null ? 0 : nodes.Length;
                level.Nodes = new Route3MmapHeightNode[count];
                for (int n = 0; n < count; n++)
                {
                    level.Nodes[n].Min = nodes[n].Min;
                    level.Nodes[n].Max = nodes[n].Max;
                }

                meta.Levels[i] = level;
            }

            return meta;
        }

        // unsafe: writes a ushort* mapped pointer into MyHeightmapFace.Data, releasing the prior NativeArray if present.
        private static unsafe long SwapHeightPointer(MyHeightmapFace face, ushort* mapped, Route3MmapViewLease lease)
        {
            long freed = 0;
            object buffer = HeightBuffer == null ? null : HeightBuffer.GetValue(face);
            NativeArray native = buffer as NativeArray;
            if (native != null)
            {
                freed = native.Size;
            }

            face.Data = mapped;
            if (HeightBuffer != null)
            {
                HeightBuffer.SetValue(face, null);
            }

            if (native != null)
            {
                native.Dispose();
            }

            Leases[face] = lease;
            return freed;
        }

        // unsafe: writes a byte* mapped pointer into MyCubemapData<byte>.Data, releasing the prior NativeArray if present.
        private static unsafe long SwapBytePointer(MyCubemapData<byte> face, byte* mapped, Route3MmapViewLease lease)
        {
            long freed = 0;
            object buffer = CubemapBuffer == null ? null : CubemapBuffer.GetValue(face);
            NativeArray native = buffer as NativeArray;
            if (native != null)
            {
                freed = native.Size;
            }

            face.Data = mapped;
            if (CubemapBuffer != null)
            {
                CubemapBuffer.SetValue(face, null);
            }

            if (native != null)
            {
                native.Dispose();
            }

            Leases[face] = lease;
            return freed;
        }

        // unsafe: uses fixed + Buffer.MemoryCopy to copy from an unmanaged ushort* view into a managed array without an intermediate allocation.
        private static unsafe ushort[] CopyU16(ushort* src, int cells)
        {
            ushort[] dest = new ushort[cells];
            long bytes = (long)cells * 2L;
            fixed (ushort* d = dest)
            {
                Buffer.MemoryCopy(src, d, bytes, bytes);
            }

            return dest;
        }

        // unsafe: uses fixed + Buffer.MemoryCopy to copy from an unmanaged byte* view into a managed array without an intermediate allocation.
        private static unsafe byte[] CopyU8(byte* src, int cells)
        {
            byte[] dest = new byte[cells];
            long bytes = cells;
            fixed (byte* d = dest)
            {
                Buffer.MemoryCopy(src, d, bytes, bytes);
            }

            return dest;
        }

        // unsafe: acquires and returns the raw byte* base pointer from the SafeMemoryMappedViewHandle for direct face-offset arithmetic.
        private static unsafe bool TryPin(Route3MmapViewLease lease, out byte* ptr)
        {
            ptr = null;
            if (lease == null || lease.SafeViewHandle == null || lease.SafeViewHandle.IsInvalid || lease.SafeViewHandle.IsClosed)
            {
                return false;
            }

            byte* p = null;
            lease.SafeViewHandle.AcquirePointer(ref p);
            if (p == null)
            {
                return false;
            }

            lease.MarkPointerAcquired();
            ptr = p;
            return true;
        }

        private static void ReleaseRemainingLeaseRefs(Route3MmapViewLease lease, int totalRefs, int attached)
        {
            if (lease == null)
            {
                return;
            }

            if (attached <= 0)
            {
                lease.ForceDispose();
                return;
            }

            int remaining = totalRefs - attached;
            for (int i = 0; i < remaining; i++)
            {
                lease.Release();
            }
        }

        private static void ReleaseLease(object face)
        {
            Route3MmapViewLease lease;
            if (face == null || !Leases.TryRemove(face, out lease) || lease == null)
            {
                return;
            }

            lease.Release();
        }

        private static bool IsForbiddenHeightFace(MyHeightmapFace face)
        {
            if (face == null)
            {
                return true;
            }

            if (object.ReferenceEquals(face, MyHeightmapFace.Default))
            {
                return true;
            }

            return face.IsPersistent;
        }

        private static string HeightCachePath(string folderName, MyModContext context)
        {
            string fingerprint = BuildFingerprint(context, folderName, 0, string.Empty);
            string key = Route3MmapCodec.ComputeCacheKey("rphm", ModIdentity(context), folderName ?? string.Empty, 0, fingerprint);
            return Route3MmapCache.CachePath("rphm", key);
        }

        private static string MapsCachePath(string folder, MyModContext context, uint mask)
        {
            string fingerprint = BuildFingerprint(context, folder, (int)mask, "_mat");
            string key = Route3MmapCodec.ComputeCacheKey("rpmm", ModIdentity(context), folder ?? string.Empty, (int)mask, fingerprint);
            return Route3MmapCache.CachePath("rpmm", key);
        }

        private static string BuildFingerprint(MyModContext context, string folderName, int mapTypeMask, string suffix)
        {
            string modId = ModIdentity(context);
            string modPath = context == null ? null : context.ModPath;
            string[] stamps = new string[Route3MmapFormat.FaceCount];
            string packedArchive = ResolvePackedModArchive(context);
            if (!string.IsNullOrEmpty(packedArchive))
            {
                string archive = Route3MmapCodec.StampFile(packedArchive);
                for (int i = 0; i < stamps.Length; i++)
                {
                    stamps[i] = archive + "|" + FaceNames[i] + suffix;
                }
            }
            else
            {
                for (int i = 0; i < stamps.Length; i++)
                {
                    stamps[i] = Route3MmapCodec.StampFile(ResolveFaceFile(context, folderName, FaceNames[i] + suffix));
                }
            }

            return Route3MmapCodec.CombineFingerprint(modId, modPath, folderName, mapTypeMask, stamps);
        }

        private static string ResolvePackedModArchive(MyModContext context)
        {
            if (context == null || context.IsBaseGame || string.IsNullOrEmpty(context.ModPath))
            {
                return null;
            }

            if (IsPackedArchive(context.ModPath))
            {
                return context.ModPath;
            }

            try
            {
                if (Directory.Exists(context.ModPath))
                {
                    // Workshop directory holding a single packed .sbm or _legacy.bin archive (when Data/PlanetDataFiles is not unpacked).
                    string legacy = Path.Combine(context.ModPath, "_legacy.bin");
                    if (File.Exists(legacy))
                    {
                        return legacy;
                    }

                    string[] sbms = Directory.GetFiles(context.ModPath, "*.sbm", SearchOption.TopDirectoryOnly);
                    if (sbms != null && sbms.Length > 0)
                    {
                        Array.Sort(sbms, StringComparer.OrdinalIgnoreCase);
                        return sbms[0];
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private static string ResolveFaceFile(MyModContext context, string folderName, string faceName)
        {
            string[] roots = new string[3];
            if (context != null && !context.IsBaseGame)
            {
                roots[0] = CombinePlanetRoot(context.ModPath, folderName, faceName, true);
                roots[1] = CombinePlanetRoot(context.ModPathData, folderName, faceName, false);
            }

            try
            {
                roots[2] = CombinePlanetRoot(MyFileSystem.ContentPath, folderName, faceName, true);
            }
            catch (Exception)
            {
            }

            for (int i = 0; i < roots.Length; i++)
            {
                if (string.IsNullOrEmpty(roots[i]))
                {
                    continue;
                }

                if (File.Exists(roots[i] + ".png"))
                {
                    return roots[i] + ".png";
                }

                if (File.Exists(roots[i] + ".dds"))
                {
                    return roots[i] + ".dds";
                }
            }

            return roots[0] ?? roots[1] ?? roots[2];
        }

        private static string CombinePlanetRoot(string root, string folderName, string faceName, bool includeDataFolder)
        {
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            if (includeDataFolder)
            {
                return Path.Combine(root, "Data", "PlanetDataFiles", folderName ?? string.Empty, faceName ?? string.Empty);
            }

            return Path.Combine(root, "PlanetDataFiles", folderName ?? string.Empty, faceName ?? string.Empty);
        }

        private static bool IsPackedArchive(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            if (path.EndsWith(".sbm", StringComparison.OrdinalIgnoreCase) || path.EndsWith("_legacy.bin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                return File.Exists(path) && !Directory.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string ModIdentity(MyModContext context)
        {
            if (context == null || string.IsNullOrEmpty(context.ModId))
            {
                return "BaseGame";
            }

            return context.ModId;
        }

        private static string BuildCubemapName(MyModContext context, string folderName)
        {
            string service = context == null ? null : context.ModServiceName;
            return service + ":" + ModIdentity(context) + ":" + folderName;
        }

        private static void Fallback(Exception ex)
        {
            Route3MmapTelemetryBus.RecordFallback();
            if (Interlocked.Exchange(ref s_warnLogged, 1) != 0)
            {
                return;
            }

            try
            {
                Action<string> warn = s_logWarn;
                if (warn != null)
                {
                    warn("Route 3B mmap fallback to vanilla AllocHGlobal: " + (ex == null ? "unknown" : ex.Message));
                }
            }
            catch (Exception)
            {
            }
        }

        private static void AddTargetSpec(List<PatchTargetSpec> specs, string name, MethodBase target, MethodInfo prefix, MethodInfo postfix, Action<string> logWarn)
        {
            if (target == null)
                return; // EngineHookIlGuard already logged the rejection.

            if (prefix == null && postfix == null)
            {
                if (logWarn != null)
                {
                    logWarn("Patch callback missing for target: " + name);
                }

                return;
            }

            specs.Add(new PatchTargetSpec(name, target, prefix, postfix));
        }
    }
}
