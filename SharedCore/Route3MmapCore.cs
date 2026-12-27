using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Rev.EngineCore
{
    /// <summary>
    /// Route 3B binary cache format (RPHM/RPMM v1), atomic writer, SHA-256 cache keys,
    /// and a ref-counted read-only <see cref="MemoryMappedFile"/> lease. Zero Keen DLLs.
    /// </summary>
    public static class Route3MmapFormat
    {
        public const uint RphmMagic = 0x4D485052;
        public const uint RpmmMagic = 0x4D4D5052;
        public const uint FormatVersion = 1;
        public const int FaceCount = 6;
        public const int MaxChannelCount = 3;
        public const int HeaderBytes = 128;
        public const int Alignment = 64;
        public const int MaxResolution = 8192;
        public const int MaxPruningBytes = 128 * 1024 * 1024;
        public const int ChannelMaterial = 1;
        public const int ChannelBiome = 2;
        public const int ChannelOre = 4;

        public static int PaddedStride(int resolution)
        {
            return resolution + 2;
        }

        public static long Align64(long value)
        {
            return (value + (Alignment - 1)) & ~((long)Alignment - 1);
        }

        public static long FaceBytesU16(int stride)
        {
            return (long)stride * stride * 2L;
        }

        public static long FaceBytesU8(int stride)
        {
            return (long)stride * stride;
        }

        public static bool IsValidResolution(int resolution)
        {
            return resolution >= 1 && resolution <= MaxResolution;
        }
    }

    public struct Route3RphmHeader
    {
        public uint Magic;
        public uint Version;
        public int Resolution;
        public int PaddedStride;
        public uint Flags;
        public uint ChannelMask;
        public int FaceCount;
        public long[] FaceOffsets;
        public long PruningOffset;
        public int PruningLength;
        public uint Crc32;
        public long ExpectedFileLength;
    }

    public struct Route3RpmmHeader
    {
        public uint Magic;
        public uint Version;
        public int Resolution;
        public int PaddedStride;
        public uint Flags;
        public uint ChannelMask;
        public int FaceCount;
        public long[] FaceOffsets;
        public uint Crc32;
        public long ExpectedFileLength;
    }

    public struct Route3MmapHeightNode
    {
        public float Min;
        public float Max;
    }

    public sealed class Route3MmapHeightLevel
    {
        public uint Res;
        public Route3MmapHeightNode[] Nodes;
    }

    public sealed class Route3MmapHeightFaceMeta
    {
        public bool HasPruningTree;
        public float RootMin;
        public float RootMax;
        public Route3MmapHeightLevel[] Levels;
    }

    public static class Route3MmapCodec
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static string ComputeCacheKey(string kind, string modIdentity, string folderName, int mapTypeMask, string sourceFingerprint)
        {
            string payload = (kind ?? string.Empty) + "\n"
                + (modIdentity ?? string.Empty) + "\n"
                + (folderName ?? string.Empty) + "\n"
                + mapTypeMask.ToString(CultureInfo.InvariantCulture) + "\n"
                + (sourceFingerprint ?? string.Empty);
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                char[] hex = new char[32];
                for (int i = 0; i < 16; i++)
                {
                    hex[i * 2] = Nibble(hash[i] >> 4);
                    hex[i * 2 + 1] = Nibble(hash[i] & 0xF);
                }

                return new string(hex);
            }
        }

        public static string StampFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return path + "|missing";
            }

            FileInfo info = new FileInfo(path);
            return string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}", path, info.Length, info.LastWriteTimeUtc.Ticks);
        }

        public static string CombineFingerprint(string modIdentity, string modPath, string folderName, int mapTypeMask, string[] faceStamps)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append(modIdentity ?? "BaseGame").Append('\n');
            sb.Append(modPath ?? string.Empty).Append('\n');
            sb.Append(folderName ?? string.Empty).Append('\n');
            sb.Append(mapTypeMask.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (faceStamps != null)
            {
                for (int i = 0; i < faceStamps.Length; i++)
                {
                    sb.Append(faceStamps[i] ?? string.Empty).Append('\n');
                }
            }

            return sb.ToString();
        }

        public static byte[] BuildRphmFile(int resolution, uint flags, ushort[][] paddedFaces, Route3MmapHeightFaceMeta[] pruning)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                WriteRphm(ms, resolution, flags, paddedFaces, pruning);
                return ms.ToArray();
            }
        }

        public static byte[] BuildRpmmFile(int resolution, uint flags, uint channelMask, byte[][] paddedFaces)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                WriteRpmm(ms, resolution, flags, channelMask, paddedFaces);
                return ms.ToArray();
            }
        }

        public static void WriteRphm(Stream stream, int resolution, uint flags, ushort[][] paddedFaces, Route3MmapHeightFaceMeta[] pruning)
        {
            if (stream == null)
            {
                throw new ArgumentNullException("stream");
            }

            if (!Route3MmapFormat.IsValidResolution(resolution))
            {
                throw new ArgumentOutOfRangeException("resolution");
            }

            if (paddedFaces == null || paddedFaces.Length != Route3MmapFormat.FaceCount)
            {
                throw new ArgumentException("RPHM requires 6 padded faces.", "paddedFaces");
            }

            if (pruning == null || pruning.Length != Route3MmapFormat.FaceCount)
            {
                throw new ArgumentException("RPHM requires 6 pruning-face records.", "pruning");
            }

            int stride = Route3MmapFormat.PaddedStride(resolution);
            int cells = stride * stride;
            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                if (paddedFaces[i] == null || paddedFaces[i].Length != cells)
                {
                    throw new ArgumentException("Face " + i + " must contain stride*stride ushorts.");
                }
            }

            byte[] pruningBytes = SerializePruning(pruning);
            if (pruningBytes.Length > Route3MmapFormat.MaxPruningBytes)
            {
                throw new InvalidOperationException("RPHM pruning tree exceeds MaxPruningBytes (" + pruningBytes.Length + " > " + Route3MmapFormat.MaxPruningBytes + ").");
            }

            long pruningOffset = Route3MmapFormat.HeaderBytes;
            long afterPruning = Route3MmapFormat.Align64(pruningOffset + pruningBytes.Length);
            long[] faceOffsets = new long[Route3MmapFormat.FaceCount];
            long cursor = afterPruning;
            long faceBytes = Route3MmapFormat.FaceBytesU16(stride);
            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                cursor = Route3MmapFormat.Align64(cursor);
                faceOffsets[i] = cursor;
                cursor += faceBytes;
            }

            long expected = cursor;
            byte[] header = new byte[Route3MmapFormat.HeaderBytes];
            WriteFixedHeader(header, Route3MmapFormat.RphmMagic, resolution, stride, flags, 0u, faceOffsets, pruningOffset, pruningBytes.Length, 0u, expected);

            uint crc = Crc32.Seed;
            crc = Crc32.Update(crc, header, 0, 92);
            crc = Crc32.Update(crc, pruningBytes, 0, pruningBytes.Length);
            crc = Crc32.Finalize(crc);
            WriteU32(header, 92, crc);

            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(header, 0, header.Length);
            stream.Write(pruningBytes, 0, pruningBytes.Length);
            PadTo(stream, afterPruning);
            byte[] faceScratch = new byte[faceBytes];
            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                PadTo(stream, faceOffsets[i]);
                Buffer.BlockCopy(paddedFaces[i], 0, faceScratch, 0, faceScratch.Length);
                stream.Write(faceScratch, 0, faceScratch.Length);
            }

            if (stream.Length != expected)
            {
                throw new InvalidOperationException("RPHM length mismatch.");
            }
        }

        public static void WriteRpmm(Stream stream, int resolution, uint flags, uint channelMask, byte[][] paddedFaces)
        {
            if (stream == null)
            {
                throw new ArgumentNullException("stream");
            }

            if (!Route3MmapFormat.IsValidResolution(resolution))
            {
                throw new ArgumentOutOfRangeException("resolution");
            }

            int present = CountChannels(channelMask);
            int expectedFaces = present * Route3MmapFormat.FaceCount;
            if (paddedFaces == null || paddedFaces.Length != expectedFaces)
            {
                throw new ArgumentException("RPMM face array must be presentChannels*6.", "paddedFaces");
            }

            int stride = Route3MmapFormat.PaddedStride(resolution);
            int cells = stride * stride;
            for (int i = 0; i < paddedFaces.Length; i++)
            {
                if (paddedFaces[i] == null || paddedFaces[i].Length != cells)
                {
                    throw new ArgumentException("RPMM face " + i + " must contain stride*stride bytes.");
                }
            }

            long[] faceOffsets = new long[Route3MmapFormat.MaxChannelCount * Route3MmapFormat.FaceCount];
            long cursor = Route3MmapFormat.Align64(Route3MmapFormat.HeaderBytes);
            long faceBytes = Route3MmapFormat.FaceBytesU8(stride);
            int packed = 0;
            for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount; ch++)
            {
                if ((channelMask & (1u << ch)) == 0)
                {
                    continue;
                }

                for (int face = 0; face < Route3MmapFormat.FaceCount; face++)
                {
                    cursor = Route3MmapFormat.Align64(cursor);
                    faceOffsets[ch * Route3MmapFormat.FaceCount + face] = cursor;
                    cursor += faceBytes;
                    packed++;
                }
            }

            if (packed != expectedFaces)
            {
                throw new InvalidOperationException("RPMM channel packing mismatch.");
            }

            long expected = cursor;
            byte[] header = new byte[Route3MmapFormat.HeaderBytes];
            WriteFixedHeader(header, Route3MmapFormat.RpmmMagic, resolution, stride, flags, channelMask, faceOffsets, 0L, 0, 0u, expected);
            uint crc = Crc32.Seed;
            crc = Crc32.Update(crc, header, 0, 92);
            crc = Crc32.Finalize(crc);
            WriteU32(header, 92, crc);

            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(header, 0, header.Length);
            PadTo(stream, Route3MmapFormat.Align64(Route3MmapFormat.HeaderBytes));
            packed = 0;
            for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount; ch++)
            {
                if ((channelMask & (1u << ch)) == 0)
                {
                    continue;
                }

                for (int face = 0; face < Route3MmapFormat.FaceCount; face++)
                {
                    long offset = faceOffsets[ch * Route3MmapFormat.FaceCount + face];
                    PadTo(stream, offset);
                    stream.Write(paddedFaces[packed], 0, paddedFaces[packed].Length);
                    packed++;
                }
            }

            if (stream.Length != expected)
            {
                throw new InvalidOperationException("RPMM length mismatch.");
            }
        }

        public static bool TryParseRphmHeader(byte[] data, out Route3RphmHeader header, out Route3MmapHeightFaceMeta[] pruning)
        {
            header = default(Route3RphmHeader);
            pruning = null;
            if (data == null || data.Length < Route3MmapFormat.HeaderBytes)
            {
                return false;
            }

            using (MemoryStream ms = new MemoryStream(data, 0, data.Length, false))
            {
                return TryParseRphmHeader(ms, true, out header, out pruning);
            }
        }

        public static bool TryParseRphmHeader(Stream stream, bool requireExactLength, out Route3RphmHeader header, out Route3MmapHeightFaceMeta[] pruning)
        {
            header = default(Route3RphmHeader);
            pruning = null;
            if (stream == null || !stream.CanRead)
            {
                return false;
            }

            byte[] rawHeader = new byte[Route3MmapFormat.HeaderBytes];
            if (!ReadExact(stream, rawHeader, 0, rawHeader.Length))
            {
                return false;
            }

            uint magic = ReadU32(rawHeader, 0);
            uint version = ReadU32(rawHeader, 4);
            int resolution = ReadI32(rawHeader, 8);
            int stride = ReadI32(rawHeader, 12);
            uint flags = ReadU32(rawHeader, 16);
            uint channelMask = ReadU32(rawHeader, 20);
            int faceCount = ReadI32(rawHeader, 24);
            long[] faceOffsets = new long[Route3MmapFormat.FaceCount];
            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                faceOffsets[i] = ReadI64(rawHeader, 32 + i * 8);
            }

            long pruningOffset = ReadI64(rawHeader, 80);
            int pruningLength = ReadI32(rawHeader, 88);
            uint crc = ReadU32(rawHeader, 92);
            long expected = ReadI64(rawHeader, 96);

            if (magic != Route3MmapFormat.RphmMagic || version != Route3MmapFormat.FormatVersion)
            {
                return false;
            }

            if (!Route3MmapFormat.IsValidResolution(resolution) || stride != Route3MmapFormat.PaddedStride(resolution) || faceCount != Route3MmapFormat.FaceCount)
            {
                return false;
            }

            if (requireExactLength && stream.CanSeek && stream.Length != expected)
            {
                return false;
            }

            if (pruningOffset != Route3MmapFormat.HeaderBytes || pruningLength < 0 || pruningLength > Route3MmapFormat.MaxPruningBytes || pruningOffset + pruningLength > expected)
            {
                return false;
            }

            if (stream.CanSeek && pruningOffset + pruningLength > stream.Length)
            {
                return false;
            }

            byte[] pruningBytes = new byte[pruningLength];
            if (pruningLength > 0)
            {
                if (stream.CanSeek)
                {
                    stream.Position = pruningOffset;
                }

                if (!ReadExact(stream, pruningBytes, 0, pruningLength))
                {
                    return false;
                }
            }

            WriteU32(rawHeader, 92, 0u);
            uint computed = Crc32.Seed;
            computed = Crc32.Update(computed, rawHeader, 0, 92);
            computed = Crc32.Update(computed, pruningBytes, 0, pruningBytes.Length);
            computed = Crc32.Finalize(computed);
            if (computed != crc)
            {
                return false;
            }

            long faceBytes = Route3MmapFormat.FaceBytesU16(stride);
            long minStart = Route3MmapFormat.Align64(pruningOffset + pruningLength);
            for (int i = 0; i < Route3MmapFormat.FaceCount; i++)
            {
                if (faceOffsets[i] < minStart || (faceOffsets[i] % Route3MmapFormat.Alignment) != 0)
                {
                    return false;
                }

                if (faceOffsets[i] + faceBytes > expected)
                {
                    return false;
                }
            }

            if (requireExactLength && stream.CanSeek && stream.Length != expected)
            {
                return false;
            }

            if (!TryDeserializePruning(pruningBytes, out pruning))
            {
                return false;
            }

            header = new Route3RphmHeader
            {
                Magic = magic,
                Version = version,
                Resolution = resolution,
                PaddedStride = stride,
                Flags = flags,
                ChannelMask = channelMask,
                FaceCount = faceCount,
                FaceOffsets = faceOffsets,
                PruningOffset = pruningOffset,
                PruningLength = pruningLength,
                Crc32 = crc,
                ExpectedFileLength = expected
            };
            return true;
        }

        public static bool TryParseRpmmHeader(byte[] data, out Route3RpmmHeader header)
        {
            header = default(Route3RpmmHeader);
            if (data == null || data.Length < Route3MmapFormat.HeaderBytes)
            {
                return false;
            }

            using (MemoryStream ms = new MemoryStream(data, 0, data.Length, false))
            {
                return TryParseRpmmHeader(ms, true, out header);
            }
        }

        public static bool TryParseRpmmHeader(Stream stream, bool requireExactLength, out Route3RpmmHeader header)
        {
            header = default(Route3RpmmHeader);
            if (stream == null || !stream.CanRead)
            {
                return false;
            }

            byte[] rawHeader = new byte[Route3MmapFormat.HeaderBytes];
            if (!ReadExact(stream, rawHeader, 0, rawHeader.Length))
            {
                return false;
            }

            uint magic = ReadU32(rawHeader, 0);
            uint version = ReadU32(rawHeader, 4);
            int resolution = ReadI32(rawHeader, 8);
            int stride = ReadI32(rawHeader, 12);
            uint flags = ReadU32(rawHeader, 16);
            uint channelMask = ReadU32(rawHeader, 20);
            int faceCount = ReadI32(rawHeader, 24);
            long[] faceOffsets = new long[Route3MmapFormat.MaxChannelCount * Route3MmapFormat.FaceCount];
            for (int i = 0; i < faceOffsets.Length && i < 6; i++)
            {
                faceOffsets[i] = ReadI64(rawHeader, 32 + i * 8);
            }

            // Remaining 12 offsets live after the first six in the reserved tail (bytes 32..79 hold 6 qwords).
            // RPMM stores packed present-channel offsets only in those 6 slots when 1 channel is present;
            // extra channels continue at Align64(header) in file order. Reconstruct by walking the mask.
            uint crc = ReadU32(rawHeader, 92);
            long expected = ReadI64(rawHeader, 96);
            if (magic != Route3MmapFormat.RpmmMagic || version != Route3MmapFormat.FormatVersion)
            {
                return false;
            }

            if (!Route3MmapFormat.IsValidResolution(resolution) || stride != Route3MmapFormat.PaddedStride(resolution) || faceCount != Route3MmapFormat.FaceCount)
            {
                return false;
            }

            WriteU32(rawHeader, 92, 0u);
            uint computed = Crc32.Seed;
            computed = Crc32.Update(computed, rawHeader, 0, 92);
            computed = Crc32.Finalize(computed);
            if (computed != crc)
            {
                return false;
            }

            if (requireExactLength && stream.CanSeek && stream.Length != expected)
            {
                return false;
            }

            long faceBytes = Route3MmapFormat.FaceBytesU8(stride);
            long cursor = Route3MmapFormat.Align64(Route3MmapFormat.HeaderBytes);
            for (int ch = 0; ch < Route3MmapFormat.MaxChannelCount; ch++)
            {
                if ((channelMask & (1u << ch)) == 0)
                {
                    continue;
                }

                for (int face = 0; face < Route3MmapFormat.FaceCount; face++)
                {
                    cursor = Route3MmapFormat.Align64(cursor);
                    faceOffsets[ch * Route3MmapFormat.FaceCount + face] = cursor;
                    if ((cursor % Route3MmapFormat.Alignment) != 0 || cursor + faceBytes > expected)
                    {
                        return false;
                    }

                    cursor += faceBytes;
                }
            }

            if (cursor != expected)
            {
                return false;
            }

            header = new Route3RpmmHeader
            {
                Magic = magic,
                Version = version,
                Resolution = resolution,
                PaddedStride = stride,
                Flags = flags,
                ChannelMask = channelMask,
                FaceCount = faceCount,
                FaceOffsets = faceOffsets,
                Crc32 = crc,
                ExpectedFileLength = expected
            };
            return true;
        }

        public static int CountChannels(uint channelMask)
        {
            int n = 0;
            if ((channelMask & Route3MmapFormat.ChannelMaterial) != 0) n++;
            if ((channelMask & Route3MmapFormat.ChannelBiome) != 0) n++;
            if ((channelMask & Route3MmapFormat.ChannelOre) != 0) n++;
            return n;
        }

        public static uint ComputeCrc32(byte[] data, int offset, int count)
        {
            return Crc32.Finalize(Crc32.Update(Crc32.Seed, data, offset, count));
        }

        private static void WriteFixedHeader(byte[] header, uint magic, int resolution, int stride, uint flags, uint channelMask, long[] faceOffsets, long pruningOffset, int pruningLength, uint crc, long expected)
        {
            WriteU32(header, 0, magic);
            WriteU32(header, 4, Route3MmapFormat.FormatVersion);
            WriteI32(header, 8, resolution);
            WriteI32(header, 12, stride);
            WriteU32(header, 16, flags);
            WriteU32(header, 20, channelMask);
            WriteI32(header, 24, Route3MmapFormat.FaceCount);
            WriteI32(header, 28, Route3MmapFormat.HeaderBytes);
            int count = faceOffsets.Length < 6 ? faceOffsets.Length : 6;
            for (int i = 0; i < count; i++)
            {
                WriteI64(header, 32 + i * 8, faceOffsets[i]);
            }

            WriteI64(header, 80, pruningOffset);
            WriteI32(header, 88, pruningLength);
            WriteU32(header, 92, crc);
            WriteI64(header, 96, expected);
        }

        private static byte[] SerializePruning(Route3MmapHeightFaceMeta[] pruning)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write(Route3MmapFormat.FaceCount);
                for (int f = 0; f < Route3MmapFormat.FaceCount; f++)
                {
                    Route3MmapHeightFaceMeta face = pruning[f] ?? new Route3MmapHeightFaceMeta();
                    w.Write(face.RootMin);
                    w.Write(face.RootMax);
                    if (!face.HasPruningTree || face.Levels == null)
                    {
                        // -1 encodes MyHeightmapFace.PruningTree == null (e.g. 1024^2 / 4096^2 resolutions).
                        w.Write(-1);
                        continue;
                    }

                    Route3MmapHeightLevel[] levels = face.Levels;
                    w.Write(levels.Length);
                    for (int l = 0; l < levels.Length; l++)
                    {
                        Route3MmapHeightLevel level = levels[l] ?? new Route3MmapHeightLevel();
                        w.Write(level.Res);
                        Route3MmapHeightNode[] nodes = level.Nodes ?? Array.Empty<Route3MmapHeightNode>();
                        w.Write(nodes.Length);
                        for (int n = 0; n < nodes.Length; n++)
                        {
                            w.Write(nodes[n].Min);
                            w.Write(nodes[n].Max);
                        }
                    }
                }

                w.Flush();
                return ms.ToArray();
            }
        }

        private static bool TryDeserializePruning(byte[] bytes, out Route3MmapHeightFaceMeta[] pruning)
        {
            pruning = null;
            try
            {
                using (MemoryStream ms = new MemoryStream(bytes, false))
                using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    int faceCount = r.ReadInt32();
                    if (faceCount != Route3MmapFormat.FaceCount)
                    {
                        return false;
                    }

                    pruning = new Route3MmapHeightFaceMeta[faceCount];
                    for (int f = 0; f < faceCount; f++)
                    {
                        Route3MmapHeightFaceMeta face = new Route3MmapHeightFaceMeta();
                        face.RootMin = r.ReadSingle();
                        face.RootMax = r.ReadSingle();
                        int levelCount = r.ReadInt32();
                        if (levelCount == -1)
                        {
                            face.HasPruningTree = false;
                            face.Levels = null;
                            pruning[f] = face;
                            continue;
                        }

                        if (levelCount < 0 || levelCount > 16)
                        {
                            return false;
                        }

                        face.HasPruningTree = true;
                        face.Levels = new Route3MmapHeightLevel[levelCount];
                        for (int l = 0; l < levelCount; l++)
                        {
                            Route3MmapHeightLevel level = new Route3MmapHeightLevel();
                            level.Res = r.ReadUInt32();
                            int nodeCount = r.ReadInt32();
                            if (nodeCount < 0 || nodeCount > 1024 * 1024)
                            {
                                return false;
                            }

                            level.Nodes = new Route3MmapHeightNode[nodeCount];
                            for (int n = 0; n < nodeCount; n++)
                            {
                                level.Nodes[n].Min = r.ReadSingle();
                                level.Nodes[n].Max = r.ReadSingle();
                            }

                            face.Levels[l] = level;
                        }

                        pruning[f] = face;
                    }

                    return ms.Position == ms.Length;
                }
            }
            catch (Exception)
            {
                pruning = null;
                return false;
            }
        }

        private static void PadTo(Stream stream, long offset)
        {
            if (stream.Length < offset)
            {
                stream.SetLength(offset);
            }

            stream.Position = offset;
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = stream.Read(buffer, offset + got, count - got);
                if (n <= 0)
                {
                    return false;
                }

                got += n;
            }

            return true;
        }

        private static uint[] BuildCrcTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                {
                    c = ((c & 1) != 0) ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }

                table[i] = c;
            }

            return table;
        }

        private static class Crc32
        {
            public const uint Seed = 0xFFFFFFFFu;

            public static uint Update(uint crc, byte[] data, int offset, int count)
            {
                uint c = crc;
                for (int i = 0; i < count; i++)
                {
                    c = CrcTable[(c ^ data[offset + i]) & 0xFF] ^ (c >> 8);
                }

                return c;
            }

            public static uint Finalize(uint crc)
            {
                return crc ^ 0xFFFFFFFFu;
            }
        }

        private static char Nibble(int value)
        {
            return (char)(value < 10 ? ('0' + value) : ('a' + (value - 10)));
        }

        private static void WriteU32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
            data[offset + 2] = (byte)(value >> 16);
            data[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteI32(byte[] data, int offset, int value)
        {
            WriteU32(data, offset, unchecked((uint)value));
        }

        private static void WriteI64(byte[] data, int offset, long value)
        {
            WriteU32(data, offset, unchecked((uint)value));
            WriteU32(data, offset + 4, unchecked((uint)(value >> 32)));
        }

        private static uint ReadU32(byte[] data, int offset)
        {
            return (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
        }

        private static int ReadI32(byte[] data, int offset)
        {
            return unchecked((int)ReadU32(data, offset));
        }

        private static long ReadI64(byte[] data, int offset)
        {
            uint lo = ReadU32(data, offset);
            uint hi = ReadU32(data, offset + 4);
            return (long)((ulong)lo | ((ulong)hi << 32));
        }
    }

    public static class Route3MmapCache
    {
        public const string EnvDir = "REVALE_PLANET_CACHE_DIR";
        private static readonly ConcurrentDictionary<string, object> Locks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly int CachedPid = ProcessId();
        private static int s_disabled;

        public static bool IsEnabled
        {
            get { return Volatile.Read(ref s_disabled) == 0; }
        }

        public static void ResetForTests()
        {
            Volatile.Write(ref s_disabled, 0);
        }

        public static void Disable()
        {
            Volatile.Write(ref s_disabled, 1);
        }

        private static string s_configuredDir;
        private static long s_maxCacheBytes = 1024L * 1024L * 1024L;
        private static int s_maxCacheAgeDays = 30;
        private static string s_sweptDir;
        private static readonly object s_pruneSync = new object();
        private static readonly ConcurrentDictionary<string, byte> s_sessionActiveCacheFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static int s_sessionHintLogged;

        public static long MaxCacheBytes { get { return Volatile.Read(ref s_maxCacheBytes); } }
        public static int MaxCacheAgeDays { get { return Volatile.Read(ref s_maxCacheAgeDays); } }

        public static void Configure(string directory, int maxMB = 1024, int maxAgeDays = 30)
        {
            lock (s_pruneSync)
            {
                s_configuredDir = string.IsNullOrEmpty(directory) ? null : directory;
                Volatile.Write(ref s_maxCacheBytes, (long)Math.Max(64, maxMB) * 1024L * 1024L);
                Volatile.Write(ref s_maxCacheAgeDays, Math.Max(1, maxAgeDays));
                s_sweptDir = null;
            }
        }

        public static string ResolveDirectory()
        {
            string env = Environment.GetEnvironmentVariable(EnvDir);
            if (!string.IsNullOrEmpty(env))
            {
                return env;
            }

            string configured = Volatile.Read(ref s_configuredDir);
            if (!string.IsNullOrEmpty(configured))
            {
                return configured;
            }

            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RevEngineCore", "PlanetCache", "v1");
        }

        public static bool TryEnsureDirectory(out string directory)
        {
            directory = null;
            if (!IsEnabled)
            {
                return false;
            }

            try
            {
                directory = ResolveDirectory();
                Directory.CreateDirectory(directory);
                bool needSweep = false;
                lock (s_pruneSync)
                {
                    if (!string.Equals(s_sweptDir, directory, StringComparison.OrdinalIgnoreCase))
                    {
                        s_sweptDir = directory;
                        needSweep = true;
                    }
                }
                if (needSweep)
                {
                    SweepAndPrune(directory, 0L, MaxCacheAgeDays);
                }
                return true;
            }
            catch (Exception)
            {
                Disable();
                directory = null;
                return false;
            }
        }

        public static void TouchAccessTime(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path))
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch (Exception)
            {
            }
        }

        public static int SweepAndPrune(string directory, long maxBytes, int maxAgeDays, ConcurrentDictionary<string, byte> protectedFiles = null, Action<string> sizeHintLogger = null, DateTime? utcNowOverride = null)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return 0;

            int removed = 0;
            lock (s_pruneSync)
            {
                DateTime now = utcNowOverride ?? DateTime.UtcNow;
                TimeSpan maxAge = TimeSpan.FromDays(Math.Max(1, maxAgeDays));
                try
                {
                    // 1. Delete leftover temporary write files
                    string[] temps = Directory.GetFiles(directory, "*.tmp.*");
                    for (int i = 0; i < temps.Length; i++)
                    {
                        if (TryDeleteReporting(temps[i])) removed++;
                    }
                }
                catch (Exception) { }

                var entries = new System.Collections.Generic.List<FileInfo>();
                long totalBytes = 0;
                long activeBytes = 0;
                try
                {
                    string[] rphm = Directory.GetFiles(directory, "*.rphm");
                    string[] rpmm = Directory.GetFiles(directory, "*.rpmm");
                    for (int pass = 0; pass < 2; pass++)
                    {
                        string[] files = pass == 0 ? rphm : rpmm;
                        for (int i = 0; i < files.Length; i++)
                        {
                            try
                            {
                                var fi = new FileInfo(files[i]);
                                if (!fi.Exists) continue;
                                string fpath = fi.FullName;
                                bool isProtected = protectedFiles != null && protectedFiles.ContainsKey(fpath);
                                if (maxAgeDays > 0 && (now - fi.LastWriteTimeUtc) > maxAge && !isProtected)
                                {
                                    if (TryDeleteReporting(fi.FullName))
                                    {
                                        removed++;
                                        continue;
                                    }
                                }
                                if (isProtected)
                                {
                                    activeBytes += fi.Length;
                                }
                                else
                                {
                                    entries.Add(fi);
                                    totalBytes += fi.Length;
                                }
                            }
                            catch (Exception) { }
                        }
                    }

                    long combinedBytes = totalBytes + activeBytes;
                    if (protectedFiles != null && sizeHintLogger != null && maxBytes > 0 && activeBytes > maxBytes && Volatile.Read(ref s_sessionHintLogged) == 0)
                    {
                        int activeMB = (int)(activeBytes / 1048576L);
                        int limitMB = (int)(maxBytes / 1048576L);
                        sizeHintLogger("Current world planet cache files use " + activeMB + " MB (> PlanetCacheMaxMB=" + limitMB + " MB). Raise PlanetCacheMaxMB in RevEngineCore.EngineHooks.xml (or RevEngineCoreTorch.EngineHooks.xml on Torch) to prevent eviction and rewrite of current-world files every game start.");
                        Volatile.Write(ref s_sessionHintLogged, 1);
                    }

                    if (maxBytes > 0 && combinedBytes > maxBytes)
                    {
                        entries.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                        for (int i = 0; i < entries.Count && combinedBytes > maxBytes; i++)
                        {
                            long len = entries[i].Length;
                            if (TryDeleteReporting(entries[i].FullName))
                            {
                                combinedBytes -= len;
                                removed++;
                            }
                        }
                    }
                }
                catch (Exception) { }
            }
            return removed;
        }

        private static bool TryDeleteReporting(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                    return true;
                }
            }
            catch (Exception) { }
            return false;
        }
        public static void MarkSessionActive(string path)
        {
            if (string.IsNullOrEmpty(path) || !IsEnabled) return;
            try { path = Path.GetFullPath(path); } catch (Exception) { }
            s_sessionActiveCacheFiles.TryAdd(path, 0);
        }

        public static void ClearSessionActiveFiles()
        {
            s_sessionActiveCacheFiles.Clear();
            Volatile.Write(ref s_sessionHintLogged, 0);
        }

        /// <summary>
        /// Called on session unload (from both client plugin and Torch plugin) to perform size-based
        /// cache pruning while protecting the session-active set of cache files written/mapped this session.
        /// Logs a once-per-session hint if active files alone exceed the configured max.
        /// </summary>
        public static void PruneOnSessionUnload(Action<string> sizeHintLogger = null)
        {
            if (!IsEnabled)
            {
                ClearSessionActiveFiles();
                return;
            }
            string directory = ResolveDirectory();
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                ClearSessionActiveFiles();
                return;
            }
            SweepAndPrune(directory, MaxCacheBytes, MaxCacheAgeDays, s_sessionActiveCacheFiles, sizeHintLogger);
            ClearSessionActiveFiles();
        }

        public static string CachePath(string kind, string key)
        {
            string dir;
            if (!TryEnsureDirectory(out dir))
            {
                return null;
            }

            string ext = string.Equals(kind, "rpmm", StringComparison.OrdinalIgnoreCase) ? ".rpmm" : ".rphm";
            return Path.Combine(dir, key + ext);
        }

        public static bool TryAtomicWrite(string targetPath, byte[] contents)
        {
            if (contents == null)
            {
                return false;
            }

            return TryAtomicWriteStream(targetPath, stream => stream.Write(contents, 0, contents.Length));
        }

        public static bool TryAtomicWriteStream(string targetPath, Action<Stream> writeAction)
        {
            if (!IsEnabled || string.IsNullOrEmpty(targetPath) || writeAction == null)
            {
                return false;
            }

            object gate = Locks.GetOrAdd(targetPath, _ => new object());
            lock (gate)
            {
                // Always write to a unique temp file and attempt atomic Replace/Move so corrupt cache files are repaired.
                // If targetPath is currently memory-mapped by another reader, File.Replace throws IOException and we safely keep the live valid file.
                string tmp = targetPath + ".tmp." + CachedPid + "." + Thread.CurrentThread.ManagedThreadId + "." + Guid.NewGuid().ToString("N");
                bool wroteTemp = false;
                try
                {
                    string parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                    {
                        writeAction(fs);
                        fs.Flush(true);
                    }

                    wroteTemp = true;

                    if (File.Exists(targetPath))
                    {
                        try
                        {
                            File.Replace(tmp, targetPath, null);
                            MarkSessionActive(targetPath);
                            return true;
                        }
                        catch (IOException)
                        {
                            // Another reader/process currently has targetPath memory-mapped; treat existing file as authoritative.
                            TryDeleteQuiet(tmp);
                            return File.Exists(targetPath);
                        }
                    }

                    try
                    {
                        File.Move(tmp, targetPath);
                        MarkSessionActive(targetPath);
                        return true;
                    }
                    catch (IOException)
                    {
                        // Concurrent writer beat us to File.Move; keep winner without disabling cache.
                        TryDeleteQuiet(tmp);
                        return File.Exists(targetPath);
                    }
                }
                catch (Exception)
                {
                    TryDeleteQuiet(tmp);
                    if (!wroteTemp)
                    {
                        Disable();
                    }

                    return false;
                }
            }
        }

        private static void TryDeleteQuiet(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        private static int ProcessId()
        {
            try
            {
                return System.Diagnostics.Process.GetCurrentProcess().Id;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// Ref-counted read-only mapped view. Callers that pin via
    /// <c>SafeMemoryMappedViewHandle.AcquirePointer</c> must
    /// <see cref="MarkPointerAcquired"/> so teardown can <c>ReleasePointer</c>.
    /// </summary>
    public sealed class Route3MmapViewLease : IDisposable
    {
        private readonly object _sync = new object();
        private MemoryMappedFile _mmf;
        private MemoryMappedViewAccessor _view;
        private int _refs;
        private int _disposed;
        private int _telemetryOpen;
        private bool _acquired;
        private long _length;

        private Route3MmapViewLease()
        {
        }

        public IntPtr Pointer { get; private set; }
        public long Length { get { return _length; } }
        public int RefCount { get { return Volatile.Read(ref _refs); } }
        public bool IsDisposed { get { return Volatile.Read(ref _disposed) != 0; } }
        public Microsoft.Win32.SafeHandles.SafeMemoryMappedViewHandle SafeViewHandle
        {
            get { return _view == null ? null : _view.SafeMemoryMappedViewHandle; }
        }

        public static bool TryOpenRead(string path, int initialRefCount, out Route3MmapViewLease lease)
        {
            lease = null;
            if (string.IsNullOrEmpty(path) || initialRefCount < 1 || !File.Exists(path))
            {
                return false;
            }

            Route3MmapCache.TouchAccessTime(path);
            Route3MmapCache.MarkSessionActive(path);
            Route3MmapViewLease created = new Route3MmapViewLease();
            FileStream backing = null;
            try
            {
                backing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                created._length = backing.Length;
                if (created._length <= 0)
                {
                    backing.Dispose();
                    created.ForceDispose();
                    return false;
                }

                // Ownership of backing transfers to MemoryMappedFile (leaveOpen: false).
                created._mmf = MemoryMappedFile.CreateFromFile(backing, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, false);
                backing = null;
                created._view = created._mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                created.Pointer = created._view.SafeMemoryMappedViewHandle.DangerousGetHandle();
                created._refs = initialRefCount;
                created._telemetryOpen = 1;
                lease = created;
                Route3MmapTelemetryBus.RecordViewOpened(created._length);
                return true;
            }
            catch (Exception)
            {
                if (backing != null)
                {
                    try { backing.Dispose(); } catch (Exception) { }
                }

                created.ForceDispose();
                lease = null;
                return false;
            }
        }

        public void MarkPointerAcquired()
        {
            lock (_sync)
            {
                _acquired = true;
            }
        }

        public int AddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refs);
                if (current <= 0 || Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException("Route3MmapViewLease");
                }

                if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                {
                    return current + 1;
                }
            }
        }

        public int Release()
        {
            int remaining = Interlocked.Decrement(ref _refs);
            if (remaining == 0)
            {
                DisposeCore();
            }

            return remaining;
        }

        public void Dispose()
        {
            Release();
        }

        public void ForceDispose()
        {
            Volatile.Write(ref _refs, 0);
            DisposeCore();
        }

        public ushort ReadU16(long byteOffset)
        {
            MemoryMappedViewAccessor view = _view;
            if (view == null || Volatile.Read(ref _disposed) != 0 || byteOffset < 0 || byteOffset + 2 > _length)
            {
                throw new ObjectDisposedException("Route3MmapViewLease");
            }

            return view.ReadUInt16(byteOffset);
        }

        public byte ReadU8(long byteOffset)
        {
            MemoryMappedViewAccessor view = _view;
            if (view == null || Volatile.Read(ref _disposed) != 0 || byteOffset < 0 || byteOffset + 1 > _length)
            {
                throw new ObjectDisposedException("Route3MmapViewLease");
            }

            return view.ReadByte(byteOffset);
        }

        private void DisposeCore()
        {
            lock (_sync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                Volatile.Write(ref _disposed, 1);
                try
                {
                    if (_acquired && _view != null)
                    {
                        _view.SafeMemoryMappedViewHandle.ReleasePointer();
                        _acquired = false;
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    if (_view != null)
                    {
                        _view.Dispose();
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    if (_mmf != null)
                    {
                        _mmf.Dispose();
                    }
                }
                catch (Exception)
                {
                }

                _view = null;
                _mmf = null;
                Pointer = IntPtr.Zero;
                if (Interlocked.Exchange(ref _telemetryOpen, 0) != 0)
                {
                    Route3MmapTelemetryBus.RecordViewClosed(_length);
                }
            }
        }
    }

    public struct Route3MmapTelemetrySnapshot
    {
        public bool IsPatchActive;
        public int PatchedCount;
        public long HeightHits;
        public long HeightBakes;
        public long MapHits;
        public long MapBakes;
        public long Fallbacks;
        public long ActiveViews;
        public long TotalMappedBytes;
        public long FreedHeapBytes;
        public long CloseOrderFixes;
    }

    /// <summary>Separate AppDomain bank from Route 3A <see cref="Route3TelemetryBus"/>.</summary>
    public static class Route3MmapTelemetryBus
    {
        public const string AppDomainKey = "Rev.EngineCore.Route3Mmap.v1";
        private const string BankKey = "CounterBank";
        private static readonly long[] Bank = GetOrCreateBank();

        private enum Slot
        {
            PatchState = 0,
            HeightHits = 1,
            HeightBakes = 2,
            MapHits = 3,
            MapBakes = 4,
            Fallbacks = 5,
            ActiveViews = 6,
            TotalMappedBytes = 7,
            FreedHeapBytes = 8,
            CloseOrderFixes = 9,
            Count = 10
        }

        public static bool IsPatchActive { get { return (Read(Slot.PatchState) & 1L) != 0; } }
        public static int PatchedCount { get { return (int)(Read(Slot.PatchState) >> 1); } }

        public static void SetPatchActive(bool active, int patchedCount)
        {
            Write(Slot.PatchState, ((long)patchedCount << 1) | (active ? 1L : 0L));
        }

        public static void RecordHeightHit() { Increment(Slot.HeightHits); }
        public static void RecordHeightBake() { Increment(Slot.HeightBakes); }
        public static void RecordMapHit() { Increment(Slot.MapHits); }
        public static void RecordMapBake() { Increment(Slot.MapBakes); }
        public static void RecordFallback() { Increment(Slot.Fallbacks); }
        public static void RecordCloseOrderFix() { Increment(Slot.CloseOrderFixes); }

        public static void RecordFreedHeap(long bytes)
        {
            if (bytes > 0)
            {
                Interlocked.Add(ref Bank[(int)Slot.FreedHeapBytes], bytes);
            }
        }

        public static void RecordViewOpened(long mappedBytes)
        {
            Increment(Slot.ActiveViews);
            if (mappedBytes > 0)
            {
                Interlocked.Add(ref Bank[(int)Slot.TotalMappedBytes], mappedBytes);
            }
        }

        public static void RecordViewClosed(long mappedBytes)
        {
            long views = Interlocked.Decrement(ref Bank[(int)Slot.ActiveViews]);
            if (views < 0)
            {
                Interlocked.Exchange(ref Bank[(int)Slot.ActiveViews], 0);
            }

            if (mappedBytes > 0)
            {
                long mapped = Interlocked.Add(ref Bank[(int)Slot.TotalMappedBytes], -mappedBytes);
                if (mapped < 0)
                {
                    Interlocked.Exchange(ref Bank[(int)Slot.TotalMappedBytes], 0);
                }
            }
        }

        public static Route3MmapTelemetrySnapshot GetSnapshot()
        {
            long patch = Read(Slot.PatchState);
            return new Route3MmapTelemetrySnapshot
            {
                IsPatchActive = (patch & 1L) != 0,
                PatchedCount = (int)(patch >> 1),
                HeightHits = Read(Slot.HeightHits),
                HeightBakes = Read(Slot.HeightBakes),
                MapHits = Read(Slot.MapHits),
                MapBakes = Read(Slot.MapBakes),
                Fallbacks = Read(Slot.Fallbacks),
                ActiveViews = Read(Slot.ActiveViews),
                TotalMappedBytes = Read(Slot.TotalMappedBytes),
                FreedHeapBytes = Read(Slot.FreedHeapBytes),
                CloseOrderFixes = Read(Slot.CloseOrderFixes)
            };
        }

        public static void ResetCounters()
        {
            for (int i = (int)Slot.HeightHits; i < Bank.Length; i++)
            {
                Interlocked.Exchange(ref Bank[i], 0);
            }
        }

        public static void ResetForTests()
        {
            ResetCounters();
            SetPatchActive(false, 0);
        }

        public static string FormatSummary()
        {
            Route3MmapTelemetrySnapshot s = GetSnapshot();
            return string.Format(CultureInfo.InvariantCulture,
                "[ROUTE3B MMAP] active={0} patched={1}/5 hits(h/m)={2}/{3} bakes(h/m)={4}/{5} fallbacks={6} views={7} mappedBytes={8} freedHeapBytes={9} closeOrderFixes={10}",
                s.IsPatchActive ? 1 : 0, s.PatchedCount, s.HeightHits, s.MapHits, s.HeightBakes, s.MapBakes,
                s.Fallbacks, s.ActiveViews, s.TotalMappedBytes, s.FreedHeapBytes, s.CloseOrderFixes);
        }

        private static long Read(Slot slot)
        {
            return Interlocked.Read(ref Bank[(int)slot]);
        }

        private static void Write(Slot slot, long value)
        {
            Interlocked.Exchange(ref Bank[(int)slot], value);
        }

        private static void Increment(Slot slot)
        {
            Interlocked.Increment(ref Bank[(int)slot]);
        }

        private static long[] GetOrCreateBank()
        {
            lock (string.Intern(AppDomainKey))
            {
                AppDomain domain = AppDomain.CurrentDomain;
                ConcurrentDictionary<string, object> store = domain.GetData(AppDomainKey) as ConcurrentDictionary<string, object>;
                if (store == null)
                {
                    store = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
                    domain.SetData(AppDomainKey, store);
                }

                object value;
                if (!store.TryGetValue(BankKey, out value))
                {
                    long[] bank = new long[(int)Slot.Count];
                    store[BankKey] = bank;
                    return bank;
                }

                return (long[])value;
            }
        }
    }
}
