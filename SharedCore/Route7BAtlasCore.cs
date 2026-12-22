using System;
using System.Threading;

namespace Rev.EngineCore
{
    public static class Route7BAtlasCodec
    {
        public const long ChannelId = 49218L;
        public const long MagicQuery = 0x52413742L;
        public const long MagicBookmarks = 0x52413743L;
        public const string TextureName = "RevaleAtlasSurvey";
        public const int QueryLength = 8;
        public const int MaxBookmarks = 32;
        public const int Width = 1024;
        public const int Height = 512;
        public const int PixelCount = Width * Height;
        public const int RgbaByteCount = PixelCount * 4;
        public const long WidthHeightPacked = ((long)Width << 16) | Height;
        public const long HasPlayerPosBit = 1L << 8;
        public const long ForceRefreshBit = 1L << 9;
        public const long FlagHandled = 1L << 0;
        public const long FlagReady = 1L << 1;
        public const long FlagWeatherComposited = 1L << 2;
        public const long FlagWaterSeaLevel = 1L << 3;
        public const long FlagComputing = 1L << 4;
        public const byte OceanO2 = 0;
        public const byte DesertMars = 1;
        public const byte IceFrozen = 2;
        public const byte ExoticAtmo = 3;
        public const byte AirlessMoon = 4;

        internal const double Tau = 2.0 * Math.PI;
        private const long ReplyFlags = FlagHandled | FlagReady | FlagWeatherComposited | FlagWaterSeaLevel | FlagComputing;
        private static readonly char[] Forbidden = { '(', ')', '<', '>', '|', '\\', '/', '\0', '\t', ' ', '.', ',' };

        public static bool IsValidGeneratedTextureName(string name) =>
            !string.IsNullOrEmpty(name) && name.IndexOfAny(Forbidden) < 0;

        public static ushort QuantizeUnit01(double value) => (ushort)Math.Round(Clamp01(value) * ushort.MaxValue);
        public static float DequantizeUnit01(ushort value) => value / (float)ushort.MaxValue;

        public static ushort QuantizeAngleRad(double radians)
        {
            if (!IsFinite(radians)) return 0;
            radians %= Tau;
            if (radians < 0) radians += Tau;
            return QuantizeUnit01(radians / Tau);
        }

        public static double DequantizeAngleRad(ushort value) => value == ushort.MaxValue ? 0 : value * (Tau / ushort.MaxValue);

        public static long PackMeta(byte biome, bool hasPlayerPos, bool forceRefresh, float u, float v, double headingRad)
        {
            long meta = biome | (forceRefresh ? ForceRefreshBit : 0L);
            if (!hasPlayerPos) return meta;
            return meta | HasPlayerPosBit | ((long)QuantizeUnit01(u) << 16) |
                ((long)QuantizeUnit01(v) << 32) | ((long)QuantizeAngleRad(headingRad) << 48);
        }

        public static void UnpackMeta(long meta, out byte biome, out bool hasPlayerPos, out bool forceRefresh,
            out float u, out float v, out double headingRad)
        {
            biome = (byte)(meta & 0xFFL);
            hasPlayerPos = (meta & HasPlayerPosBit) != 0;
            forceRefresh = (meta & ForceRefreshBit) != 0;
            u = DequantizeUnit01((ushort)((meta >> 16) & 0xFFFFL));
            v = DequantizeUnit01((ushort)((meta >> 32) & 0xFFFFL));
            headingRad = DequantizeAngleRad((ushort)((meta >> 48) & 0xFFFFL));
        }

        public static void EncodeQuery(long[] words, long bodyEntityId, uint surveyTileMask, long metaPacked)
        {
            RequireWords(words);
            words[0] = MagicQuery;
            words[1] = bodyEntityId;
            words[2] = surveyTileMask;
            words[3] = metaPacked;
            Array.Clear(words, 4, 4);
        }

        public static bool TryDecodeQuery(object payload, out long bodyEntityId, out uint surveyTileMask, out long metaPacked)
        {
            bodyEntityId = metaPacked = 0;
            surveyTileMask = 0;
            var words = payload as long[];
            if (!IsQuery(words)) return false;
            bodyEntityId = words[1];
            surveyTileMask = unchecked((uint)words[2]);
            metaPacked = words[3];
            return true;
        }

        public static void WriteReply(long[] words, long flags, long revision, int progressMilli)
        {
            RequireWords(words);
            words[4] = flags;
            words[5] = revision;
            words[6] = Math.Max(0, Math.Min(1000, progressMilli));
            words[7] = WidthHeightPacked;
        }

        public static bool TryDecodeReply(object payload, out long flags, out long revision,
            out int progressMilli, out int width, out int height)
        {
            flags = revision = 0;
            progressMilli = width = height = 0;
            var words = payload as long[];
            if (!IsQuery(words) || (words[4] & FlagHandled) == 0 || (words[4] & ~ReplyFlags) != 0 ||
                words[5] < 0 || words[6] < 0 || words[6] > 1000 || words[7] != WidthHeightPacked)
                return false;
            flags = words[4];
            revision = words[5];
            progressMilli = (int)words[6];
            width = (int)(words[7] >> 16);
            height = (int)(words[7] & 0xFFFFL);
            return true;
        }

        public static bool TryDecodeBookmarks(object payload, out long bodyEntityId, out float[] uvPairs, out int count)
        {
            bodyEntityId = 0;
            uvPairs = null;
            count = 0;
            var words = payload as object[];
            if (words == null || words.Length != 3 || !(words[0] is long magic) || magic != MagicBookmarks ||
                !(words[1] is long body) || body == 0 || !(words[2] is float[] uv) ||
                uv.Length > MaxBookmarks * 2 || (uv.Length & 1) != 0) return false;
            for (int i = 0; i < uv.Length; i++)
                if (!IsUnit(uv[i])) return false;
            bodyEntityId = body;
            uvPairs = uv;
            count = uv.Length / 2;
            return true;
        }

        internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        internal static bool IsUnit(double value) => value >= 0 && value <= 1;
        internal static double Clamp01(double value) => value > 0 ? Math.Min(value, 1) : 0;

        private static bool IsQuery(long[] words) =>
            words != null && words.Length == QueryLength && words[0] == MagicQuery && words[1] != 0;

        private static void RequireWords(long[] words)
        {
            if (words == null || words.Length != QueryLength)
                throw new ArgumentException("Route 7B requires exactly eight words.", nameof(words));
        }
    }

    public struct WeatherFrontRecord
    {
        public double CenterX, CenterY, CenterZ, RadiusMeters;
        public float Intensity, TintR, TintG, TintB;
        public int Archetype, FormationKind;
    }

    public static class WeatherFrontsBus
    {
        public const string AppDomainKey = "Rev.Weather.Fronts.v1";
        public const string LegacyAppDomainKey = "Revale.DiscoverseBus.WeatherFronts.v1";
        public const int MaxFronts = 8;

        public static bool TryReadSnapshot(out long planetId, out long revision, WeatherFrontRecord[] dest, out int count)
        {
            planetId = revision = 0;
            count = 0;
            // The publisher swaps a fully built packet, never mutating the arrays after publication.
            var packet = (AppDomain.CurrentDomain.GetData(AppDomainKey) as object[])
                ?? (AppDomain.CurrentDomain.GetData(LegacyAppDomainKey) as object[]);
            if (dest == null || packet == null || packet.Length != 4) return false;
            var header = packet[0] as long[];
            var geo = packet[1] as double[];
            var vis = packet[2] as float[];
            var kind = packet[3] as int[];
            if (header == null || header.Length != 3 || header[0] == 0 || header[1] < 0 ||
                header[2] < 0 || header[2] > DateTime.MaxValue.Ticks || geo == null || vis == null || kind == null ||
                geo.Length > MaxFronts * 4 || (geo.Length & 3) != 0 || vis.Length != geo.Length ||
                kind.Length != geo.Length / 2 || dest.Length < geo.Length / 4) return false;

            // Validate the entire snapshot before changing caller-owned storage.
            for (int i = 0; i < geo.Length; i += 4)
            {
                if (!Route7BAtlasCodec.IsFinite(geo[i]) || !Route7BAtlasCodec.IsFinite(geo[i + 1]) ||
                    !Route7BAtlasCodec.IsFinite(geo[i + 2]) || !Route7BAtlasCodec.IsFinite(geo[i + 3]) || geo[i + 3] <= 0 ||
                    !Route7BAtlasCodec.IsUnit(vis[i]) || !Route7BAtlasCodec.IsUnit(vis[i + 1]) ||
                    !Route7BAtlasCodec.IsUnit(vis[i + 2]) || !Route7BAtlasCodec.IsUnit(vis[i + 3]) ||
                    (uint)kind[i / 2] > 12u || (uint)kind[i / 2 + 1] > 7u) return false;
            }
            for (int i = 0; i < geo.Length; i += 4)
            {
                dest[i / 4] = new WeatherFrontRecord
                {
                    CenterX = geo[i], CenterY = geo[i + 1], CenterZ = geo[i + 2], RadiusMeters = geo[i + 3],
                    Intensity = vis[i], TintR = vis[i + 1], TintG = vis[i + 2], TintB = vis[i + 3],
                    Archetype = kind[i / 2], FormationKind = kind[i / 2 + 1]
                };
            }
            planetId = header[0];
            revision = header[1];
            count = geo.Length / 4;
            return true;
        }

        public static void ResetForTests()
        {
            lock (string.Intern(AppDomainKey)) AppDomain.CurrentDomain.SetData(AppDomainKey, null);
        }
    }

    public readonly struct WeatherFrontProjected
    {
        public readonly float U, V, AngularRadiusRad, Intensity, TintR, TintG, TintB;

        public WeatherFrontProjected(float u, float v, float angularRadiusRad, float intensity, float tintR, float tintG, float tintB)
        {
            U = u;
            V = v;
            AngularRadiusRad = angularRadiusRad;
            Intensity = intensity;
            TintR = tintR;
            TintG = tintG;
            TintB = tintB;
        }
    }

    public static class Route7BAtlasRasterizer
    {
        private const int Width = Route7BAtlasCodec.Width;
        private const int Height = Route7BAtlasCodec.Height;
        private const int FogWidth = 32;
        private const int FogHeight = 16;
        private const double Tau = Route7BAtlasCodec.Tau;
        private static readonly float[] CosLongitude = new float[Width];
        private static readonly float[] SinLongitude = new float[Width];
        private static readonly float[] CosLatitude = new float[Height];
        private static readonly float[] SinLatitude = new float[Height];
        private static readonly float[] LongitudeGrid = new float[Width];
        private static readonly float[] LatitudeGrid = new float[Height];

        // Palette stops from low to high, in display-space RGB. Ocean has a separate submerged ramp.
        private static readonly int[] Bathymetry = { 0x07132f, 0x10365d, 0x186783, 0x49aab0 };
        private static readonly int[][] Land =
        {
            new[] { 0x79a36a, 0x4c804e, 0x8a895a, 0xa99480, 0xf0f3ec },
            new[] { 0x502b29, 0x885039, 0xbd764b, 0xdb9d65, 0xf4d3a2 },
            new[] { 0x244569, 0x45769a, 0x72a9c4, 0xaccfdb, 0xf7fcff },
            new[] { 0x322045, 0x543363, 0x825584, 0xae7c9b, 0xf0caaa },
            new[] { 0x2c2e35, 0x545461, 0x7c7a7f, 0xa8a29a, 0xdcd5ca }
        };

        public sealed class Workspace
        {
            internal readonly float[] FogHorizontal = new float[FogWidth * FogHeight];
            internal readonly float[] Fog = new float[FogWidth * FogHeight];
        }

        static Route7BAtlasRasterizer()
        {
            for (int x = 0; x < Width; x++)
            {
                double u = (x + 0.5) / Width;
                double lon = (u - 0.5) * Tau;
                CosLongitude[x] = (float)Math.Cos(lon);
                SinLongitude[x] = (float)Math.Sin(lon);
                LongitudeGrid[x] = Grid(u, 24, Width);
            }
            for (int y = 0; y < Height; y++)
            {
                double v = (y + 0.5) / Height;
                double lat = (0.5 - v) * Math.PI;
                CosLatitude[y] = (float)Math.Cos(lat);
                SinLatitude[y] = (float)Math.Sin(lat);
                LatitudeGrid[y] = Grid(v, 12, Height);
            }
        }

        public static void EquirectUvToUnitDirection(double u, double v, out double x, out double y, out double z)
        {
            double lon = (u - 0.5) * Tau;
            double lat = (0.5 - v) * Math.PI;
            double cosLat = Math.Cos(lat);
            x = cosLat * Math.Cos(lon);
            y = Math.Sin(lat);
            z = cosLat * Math.Sin(lon);
        }

        public static bool DirectionToEquirectUv(double x, double y, double z, out float u, out float v)
        {
            u = v = 0;
            double scale = Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));
            if (scale <= 0 || !Route7BAtlasCodec.IsFinite(scale)) return false;
            x /= scale;
            y /= scale;
            z /= scale;
            u = (float)(0.5 + Math.Atan2(z, x) / Tau);
            if (u >= 1f) u = 0;
            v = (float)(0.5 - Math.Atan2(y, Math.Sqrt(x * x + z * z)) / Math.PI);
            return true;
        }

        public static void PixelUnitDirection(int x, int y, out float dx, out float dy, out float dz)
        {
            dx = CosLatitude[y] * CosLongitude[x];
            dy = SinLatitude[y];
            dz = CosLatitude[y] * SinLongitude[x];
        }

        public static void Render1024x512(float[] heights, float minObs, float maxObs, float seaNorm, byte biome,
            uint surveyTileMask, WeatherFrontProjected[] fronts, int frontCount, float[] bookmarkUvPairs, int bookmarkCount,
            bool hasPlayer, float playerU, float playerV, double playerHeadingRad, byte[] dst,
            Workspace workspace = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (heights == null || heights.Length != Route7BAtlasCodec.PixelCount)
                throw new ArgumentException("Expected one height per atlas pixel.", nameof(heights));
            if (dst == null || dst.Length != Route7BAtlasCodec.RgbaByteCount)
                throw new ArgumentException("Expected tightly packed atlas RGBA8.", nameof(dst));

            cancellationToken.ThrowIfCancellationRequested();
            minObs = Unit(minObs);
            maxObs = Math.Max(minObs, Unit(maxObs));
            seaNorm = Unit(seaNorm);
            int[] palette = Land[biome <= Route7BAtlasCodec.AirlessMoon ? biome : Route7BAtlasCodec.AirlessMoon];
            float elevationScale = 1f / Math.Max(0.001f, maxObs - minObs);
            float depthScale = 1f / Math.Max(0.001f, seaNorm - minObs);
            float landScale = 1f / Math.Max(0.001f, maxObs - seaNorm);
            float[] fog = null;
            if (surveyTileMask != 0 && surveyTileMask != uint.MaxValue)
            {
                if (workspace == null) workspace = new Workspace();
                BuildFog(surveyTileMask, workspace);
                fog = workspace.Fog;
            }

            for (int y = 0; y < Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int row = y * Width;
                int north = Math.Max(0, y - 1) * Width;
                int south = Math.Min(Height - 1, y + 1) * Width;
                float eastScale = 11f / Math.Max(0.06f, CosLatitude[y]);
                for (int x = 0; x < Width; x++)
                {
                    int i = row + x;
                    float h = Unit(heights[i]);
                    float dx = (Unit(heights[row + ((x + 1) & (Width - 1))]) -
                        Unit(heights[row + ((x - 1) & (Width - 1))])) * eastScale;
                    float dy = (Unit(heights[south + x]) - Unit(heights[north + x])) * 11f;
                    float shade = 0.78f + 0.33f * (float)((0.61f * dx + 0.55f * dy + 0.57f) / Math.Sqrt(1 + dx * dx + dy * dy));
                    bool ocean = biome == Route7BAtlasCodec.OceanO2;
                    bool submerged = ocean && h < seaNorm;
                    if (submerged) shade = 0.7f + 0.3f * shade;
                    float level = submerged ? (h - minObs) * depthScale : ocean ? (h - seaNorm) * landScale : (h - minObs) * elevationScale;
                    float contour = Unit((h - minObs) * elevationScale) * 24f;
                    if (contour > 0.1f && contour < 23.9f && contour - (int)contour < 0.065f) shade *= 0.92f;
                    float visibility = fog != null ? SampleFog(fog, x, y) : surveyTileMask == 0 ? 0f : 1f;
                    shade *= 0.31f + 0.69f * visibility;
                    Ramp(submerged ? Bathymetry : palette, level, out float r, out float g, out float b);
                    float grid = Math.Max(LongitudeGrid[x], LatitudeGrid[y]);
                    int p = i * 4;
                    dst[p] = Byte(r * shade, 90, grid);
                    dst[p + 1] = Byte(g * shade, 178, grid);
                    dst[p + 2] = Byte(b * shade, 198, grid);
                    dst[p + 3] = 255;
                }
            }

            int n = fronts == null ? 0 : Math.Min(fronts.Length, Math.Min(WeatherFrontsBus.MaxFronts, frontCount));
            for (int i = 0; i < n; i++) DrawFront(fronts[i], dst, cancellationToken);

            n = bookmarkUvPairs == null ? 0 : Math.Min(bookmarkUvPairs.Length / 2, Math.Min(Route7BAtlasCodec.MaxBookmarks, bookmarkCount));
            for (int i = 0; i < n; i++)
            {
                float u = bookmarkUvPairs[i * 2], v = bookmarkUvPairs[i * 2 + 1];
                if (IsUv(u, v)) DrawBookmark(PixelX(u), PixelY(v), dst);
            }
            if (hasPlayer && IsUv(playerU, playerV) && Route7BAtlasCodec.IsFinite(playerHeadingRad))
                DrawPlayer(PixelX(playerU), PixelY(playerV), playerHeadingRad, dst);
        }

        private static bool IsUv(float u, float v) => Route7BAtlasCodec.IsUnit(u) && Route7BAtlasCodec.IsUnit(v);
        private static float Unit(float v) => v > 0 ? Math.Min(v, 1f) : 0f;
        private static int PixelX(float u) => (int)(u * Width) & (Width - 1);
        private static int PixelY(float v) => Math.Min(Height - 1, (int)(v * Height));
        private static byte Byte(float a, float b, float t) => (byte)Math.Max(0, Math.Min(255, a + (b - a) * t + 0.5f));

        private static float Grid(double uv, int divisions, int pixels)
        {
            double line = uv * divisions;
            double distance = Math.Abs(line - Math.Round(line)) * pixels / divisions;
            return Unit((float)(1.35 - distance)) * (Math.Abs(uv - 0.5) * pixels < 1.35 ? 0.19f : 0.095f);
        }

        private static void Ramp(int[] palette, float level, out float r, out float g, out float b)
        {
            float t = Unit(level) * (palette.Length - 1);
            int i = Math.Min((int)t, palette.Length - 2);
            t -= i;
            int a = palette[i], z = palette[i + 1];
            r = (a >> 16) + ((z >> 16) - (a >> 16)) * t;
            g = ((a >> 8) & 255) + (((z >> 8) & 255) - ((a >> 8) & 255)) * t;
            b = (a & 255) + ((z & 255) - (a & 255)) * t;
        }

        // Visual rows run north to south; AtlasLedger bits run south to north.
        private static int Surveyed(uint mask, int x, int y) => (int)((mask >> (((3 - (y >> 2)) * 8) + ((x & 31) >> 2))) & 1u);

        private static void BuildFog(uint mask, Workspace ws)
        {
            // Separable three-tap binomial Gaussian approximation; wrap longitude, clamp latitude.
            for (int y = 0; y < FogHeight; y++)
                for (int x = 0; x < FogWidth; x++)
                    ws.FogHorizontal[y * FogWidth + x] =
                        (Surveyed(mask, x - 1, y) + 2 * Surveyed(mask, x, y) + Surveyed(mask, x + 1, y)) * 0.25f;
            for (int y = 0; y < FogHeight; y++)
                for (int x = 0; x < FogWidth; x++)
                    ws.Fog[y * FogWidth + x] = (ws.FogHorizontal[Math.Max(0, y - 1) * FogWidth + x] +
                        2 * ws.FogHorizontal[y * FogWidth + x] + ws.FogHorizontal[Math.Min(FogHeight - 1, y + 1) * FogWidth + x]) * 0.25f;
        }

        private static float SampleFog(float[] fog, int x, int y)
        {
            const int pixelsPerCell = Width / FogWidth;
            int sx = x - pixelsPerCell / 2, sy = y - pixelsPerCell / 2;
            int ix = sx >> 5, iy = sy >> 5;
            float tx = ((sx & (pixelsPerCell - 1)) + 0.5f) / pixelsPerCell;
            float ty = ((sy & (pixelsPerCell - 1)) + 0.5f) / pixelsPerCell;
            int a = Math.Max(0, iy) * FogWidth, b = Math.Min(FogHeight - 1, iy + 1) * FogWidth;
            int west = ix & (FogWidth - 1), east = (ix + 1) & (FogWidth - 1);
            float top = fog[a + west] + (fog[a + east] - fog[a + west]) * tx;
            float bottom = fog[b + west] + (fog[b + east] - fog[b + west]) * tx;
            return top + (bottom - top) * ty;
        }

        private static void DrawFront(WeatherFrontProjected f, byte[] dst, CancellationToken ct)
        {
            if (!IsUv(f.U, f.V) || !Route7BAtlasCodec.IsFinite(f.AngularRadiusRad) || f.AngularRadiusRad <= 0 ||
                !Route7BAtlasCodec.IsUnit(f.Intensity) || f.Intensity == 0 || !IsUv(f.TintR, f.TintG) ||
                !Route7BAtlasCodec.IsUnit(f.TintB)) return;
            double radius = Math.Min(Math.PI, f.AngularRadiusRad);
            EquirectUvToUnitDirection(f.U, f.V, out double cx, out double cy, out double cz);
            double lon = (f.U - 0.5) * Tau;
            double cosLon = Math.Cos(lon), sinLon = Math.Sin(lon);
            double span = 1 - Math.Cos(radius);
            if (span <= 0) return;
            double innerRing = (1 - Math.Cos(radius * 0.54)) / span;
            double outerRing = (1 - Math.Cos(radius * 0.80)) / span;
            int y0 = Math.Max(0, (int)((f.V - radius / Math.PI) * Height));
            int y1 = Math.Min(Height - 1, (int)((f.V + radius / Math.PI) * Height));
            int centerX = PixelX(f.U);
            for (int y = y0; y <= y1; y++)
            {
                ct.ThrowIfCancellationRequested();
                double rowDot = cy * SinLatitude[y];
                double rowSweep = Math.Sqrt(cx * cx + cz * cz) * CosLatitude[y];
                double threshold = 1 - span;
                if (rowDot + rowSweep <= threshold) continue;
                double halfAngle = rowDot - rowSweep >= threshold ? Math.PI :
                    Math.Acos(Math.Max(-1.0, Math.Min(1.0, (threshold - rowDot) / rowSweep)));
                int halfPixels = Math.Min(Width / 2, (int)Math.Ceiling(halfAngle * Width / Tau) + 1);
                for (int k = -halfPixels, end = Math.Min(halfPixels, Width - halfPixels - 1); k <= end; k++)
                {
                    int x = (centerX + k) & (Width - 1);
                    double dot = rowDot + rowSweep * (cosLon * CosLongitude[x] + sinLon * SinLongitude[x]);
                    if (dot <= threshold) continue;
                    double q = Math.Max(0, (1 - dot) / span);
                    double falloff = 1 - q;
                    float tint = (float)(falloff * falloff * (1 + 2 * q)) * f.Intensity * 0.56f;
                    float ring = (float)Math.Max(0, 1 - Math.Min(Math.Abs(q - innerRing), Math.Abs(q - outerRing)) / 0.055) * f.Intensity * 0.30f;
                    int p = (y * Width + x) * 4;
                    dst[p] = Byte(Byte(dst[p], f.TintR * 255, tint), 220, ring);
                    dst[p + 1] = Byte(Byte(dst[p + 1], f.TintG * 255, tint), 234, ring);
                    dst[p + 2] = Byte(Byte(dst[p + 2], f.TintB * 255, tint), 248, ring);
                }
            }
        }

        private static void DrawBookmark(int cx, int cy, byte[] dst)
        {
            for (int y = Math.Max(0, cy - 6); y <= Math.Min(Height - 1, cy + 6); y++)
            {
                int half = 6 - Math.Abs(y - cy);
                for (int x = -half; x <= half; x++)
                    Plot(dst, cx + x, y, Math.Abs(x) == half ? 0x683313 : 0xffc241);
            }
        }

        private static void DrawPlayer(int cx, int cy, double angle, byte[] dst)
        {
            // Layer 1 transmits atan2(screenY, screenX), so zero points east.
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            for (int y = Math.Max(0, cy - 10); y <= Math.Min(Height - 1, cy + 10); y++)
                for (int x = -10; x <= 10; x++)
                {
                    int dy = y - cy;
                    double forward = x * cos + dy * sin;
                    double side = Math.Abs(dy * cos - x * sin);
                    double t = Route7BAtlasCodec.Clamp01(((7 - forward) * 11 + side * 5) / 146.0);
                    double a = forward - (7 - 11 * t), b = side - 5 * t;
                    double d2 = a * a + b * b;
                    if (d2 <= 5.76) Plot(dst, cx + x, y, d2 <= 1.96 ? 0x82f3ff : 0x153b4a);
                }
        }

        private static void Plot(byte[] dst, int x, int y, int rgb)
        {
            int p = (y * Width + (x & (Width - 1))) * 4;
            dst[p] = (byte)(rgb >> 16);
            dst[p + 1] = (byte)((rgb >> 8) & 255);
            dst[p + 2] = (byte)(rgb & 255);
        }
    }
}
