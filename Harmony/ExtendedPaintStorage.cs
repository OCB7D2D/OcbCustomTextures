using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using HarmonyLib;

/// <summary>
/// Persists extended paint-ID bits in versioned chunk custom-data segments.
/// </summary>
/// <remarks>Vanilla chunk texture values retain six bytes, so each segment
/// stores the high face bits separately.</remarks>
internal static class ExtendedPaintStorage
{
    // ####################################################################
    // Track sidecar keys, cached chunk data, and validation
    // ####################################################################

    // ChunkBlockChannel persists only six bytes per texture value.
    const string DataKeyPrefix = "ocb.customtextures.extendedpaint.";
    const string MissingFirstSegment = "Extended paint chunk data is missing its first segment.";
    const string InvalidSegmentKey = "Extended paint chunk data has an invalid segment key.";
    const byte DataVersion = 1;
    const int RecordSize = 4;
    const int RecordsPerSegment = (ushort.MaxValue - 1) / RecordSize;

    /// <summary>Caches one chunk's per-block high paint bits and its versioned custom-data segments.</summary>
    sealed class ChunkData
    {
        internal readonly Dictionary<int, ushort> HighBits =
            new Dictionary<int, ushort>();
        internal readonly Dictionary<int, ChunkCustomData> Segments =
            new Dictionary<int, ChunkCustomData>();
        internal int Revision;
        internal int SerializedRevision = -1;
        internal byte[][] SerializedSegments;
        internal string InvalidDataMessage;
    }

    static readonly ConditionalWeakTable<Chunk, ChunkData> ChunkDataByChunk =
        new ConditionalWeakTable<Chunk, ChunkData>();
    static readonly object ChunkDataCacheLock = new object();

    static string GetDataKey(int segment)
        => DataKeyPrefix + segment.ToString(CultureInfo.InvariantCulture);

    static bool IsExtendedPaintDataKey(string key)
        => key != null && key.StartsWith(DataKeyPrefix, StringComparison.Ordinal);

    static bool TryGetSegment(string key, out int segment)
    {
        segment = 0;
        if (!IsExtendedPaintDataKey(key) ||
            !int.TryParse(key.Substring(DataKeyPrefix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out segment) ||
            segment < 0)
            return false;
        return string.Equals(key, GetDataKey(segment), StringComparison.Ordinal);
    }

    // Chunk reads replace sidecar entries, so identity invalidates the cache.
    // Any future in-place sidecar mutation must invalidate it explicitly.
    static bool IsCurrentLocked(Chunk chunk, ChunkData data)
    {
        if (data.InvalidDataMessage != null) return true;
        if (!data.Segments.TryGetValue(0, out ChunkCustomData cached))
            return !chunk.ChunkCustomData.dict.TryGetValue(GetDataKey(0),
                out ChunkCustomData current);

        return chunk.ChunkCustomData.dict.TryGetValue(GetDataKey(0),
                out ChunkCustomData entry) && ReferenceEquals(cached, entry);
    }

    static bool IsCurrent(Chunk chunk, ChunkData data)
    {
        lock (data) return IsCurrentLocked(chunk, data);
    }

    static ChunkData RequireValid(ChunkData data)
    {
        if (data.InvalidDataMessage != null)
            throw new InvalidDataException(data.InvalidDataMessage);
        return data;
    }

    static ChunkData GetChunkData(Chunk chunk, bool create)
    {
        if (ChunkDataByChunk.TryGetValue(chunk, out ChunkData data))
        {
            if (IsCurrent(chunk, data)) return RequireValid(data);
        }
        else if (!create && !chunk.ChunkCustomData.dict.ContainsKey(GetDataKey(0)))
            return null;

        lock (ChunkDataCacheLock)
        {
            if (ChunkDataByChunk.TryGetValue(chunk, out data))
            {
                if (IsCurrent(chunk, data)) return RequireValid(data);
                ChunkDataByChunk.Remove(chunk);
            }

            bool hasData = chunk.ChunkCustomData.dict.TryGetValue(GetDataKey(0),
                out ChunkCustomData firstSegment);
            if (!hasData && !create) return null;

            data = new ChunkData();
            if (hasData)
            {
                if (firstSegment.data == null || firstSegment.data.Length == 0)
                    throw new InvalidDataException(
                        "Extended paint chunk data has an empty first segment.");
                foreach (ChunkCustomData segment in chunk.ChunkCustomData.valueList)
                {
                    if (!IsExtendedPaintDataKey(segment.key)) continue;
                    if (!TryGetSegment(segment.key, out int segmentIndex))
                        throw new InvalidDataException(InvalidSegmentKey);
                    data.Segments.Add(segmentIndex, segment);
                    ReadSegment(data, segment.data);
                }
                int lastDataSegment = data.Segments.Count - 1;
                while (lastDataSegment > 0)
                {
                    if (!data.Segments.TryGetValue(lastDataSegment,
                        out ChunkCustomData segment))
                        throw new InvalidDataException(
                            "Extended paint chunk data is missing segment " + lastDataSegment + ".");
                    if (segment.data != null && segment.data.Length > 0) break;
                    lastDataSegment--;
                }
                for (int index = 0; index < data.Segments.Count; index++)
                {
                    if (!data.Segments.TryGetValue(index,
                        out ChunkCustomData segment))
                        throw new InvalidDataException(
                            "Extended paint chunk data is missing segment " + index + ".");
                    byte[] bytes = segment.data;
                    if (index < lastDataSegment &&
                        (bytes == null || bytes.Length != 1 + RecordsPerSegment * RecordSize))
                        throw new InvalidDataException(
                            "Extended paint chunk data has a truncated segment " + index + ".");
                }
                foreach (var segment in data.Segments)
                    AttachWriteCallback(data, segment.Key, segment.Value);
            }

            ChunkDataByChunk.Add(chunk, data);
            return data;
        }
    }

    // ####################################################################
    // Load and serialize chunk sidecar segments
    // ####################################################################

    /// <summary>Removes stale sidecar cache state when the game recycles a chunk object.</summary>
    [HarmonyPatch(typeof(Chunk), "Reset")]
    static class ChunkResetPatch
    {
        static void Postfix(Chunk __instance)
        {
            lock (ChunkDataCacheLock) ChunkDataByChunk.Remove(__instance);
        }
    }

    /// <summary>Validates sidecar segments after chunk deserialization and rebuilds the high-bit cache.</summary>
    [HarmonyPatch(typeof(Chunk), "read", new Type[]
        { typeof(PooledBinaryReader), typeof(uint), typeof(bool) })]
    static class ChunkReadPatch
    {
        static void Postfix(Chunk __instance)
        {
            bool hasFirst = __instance.ChunkCustomData.dict.ContainsKey(GetDataKey(0));
            bool hasSegments = false;
            string invalidDataMessage = null;
            foreach (ChunkCustomData segment in __instance.ChunkCustomData.valueList)
            {
                if (!IsExtendedPaintDataKey(segment.key)) continue;
                hasSegments = true;
                if (!TryGetSegment(segment.key, out int index))
                {
                    invalidDataMessage = InvalidSegmentKey;
                    break;
                }
            }
            if (invalidDataMessage == null && !hasFirst && hasSegments)
                invalidDataMessage = MissingFirstSegment;

            lock (ChunkDataCacheLock)
            {
                ChunkDataByChunk.Remove(__instance);
                if (invalidDataMessage != null)
                    ChunkDataByChunk.Add(__instance,
                        new ChunkData { InvalidDataMessage = invalidDataMessage });
            }
            if (invalidDataMessage != null)
                Log.Error("[OcbCustomTextures] Chunk ({0}, {1}): {2}",
                    __instance.X, __instance.Z, invalidDataMessage);
        }
    }

    static void ReadSegment(ChunkData data, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return;
        if (bytes.Length < 1 || bytes[0] != DataVersion ||
            (bytes.Length - 1) % RecordSize != 0)
            throw new InvalidDataException(
                "Extended paint chunk data has an invalid format.");

        for (int offset = 1; offset < bytes.Length; offset += RecordSize)
        {
            int blockIndex = bytes[offset] | bytes[offset + 1] << 8;
            ushort highBits = (ushort)(bytes[offset + 2] |
                bytes[offset + 3] << 8);
            if (highBits == 0 || highBits > ExtendedPaintIds.ExtendedBitsMask ||
                data.HighBits.ContainsKey(blockIndex))
                throw new InvalidDataException(
                    "Extended paint chunk data contains an invalid entry.");
            data.HighBits.Add(blockIndex, highBits);
        }
    }

    static void AttachWriteCallback(ChunkData data, int segmentIndex,
        ChunkCustomData segment)
    {
        segment.isSavedToNetwork = true;
        segment.expiresInWorldTime = ulong.MaxValue;
        segment.TriggerWriteDataDelegate = delegate
        {
            WriteSegment(data, segmentIndex);
        };
    }

    static void EnsureSegments(Chunk chunk, ChunkData data, int count)
    {
        for (int segmentIndex = 0; segmentIndex < count; segmentIndex++)
        {
            if (!data.Segments.TryGetValue(segmentIndex,
                out ChunkCustomData segment))
            {
                string key = GetDataKey(segmentIndex);
                if (!chunk.ChunkCustomData.dict.TryGetValue(key, out segment))
                {
                    segment = new ChunkCustomData(key, ulong.MaxValue, true)
                    {
                        data = new byte[0]
                    };
                    chunk.ChunkCustomData.Set(key, segment);
                }
                data.Segments.Add(segmentIndex, segment);
            }
            AttachWriteCallback(data, segmentIndex, segment);
        }
    }

    static byte[][] Serialize(ChunkData data)
    {
        List<KeyValuePair<int, ushort>> entries =
            new List<KeyValuePair<int, ushort>>(data.HighBits);
        entries.Sort((left, right) => left.Key.CompareTo(right.Key));
        int segmentCount = Math.Max(1,
            (entries.Count + RecordsPerSegment - 1) / RecordsPerSegment);
        byte[][] segments = new byte[segmentCount][];
        for (int segmentIndex = 0; segmentIndex < segmentCount;
            segmentIndex++)
        {
            int start = segmentIndex * RecordsPerSegment;
            int count = Math.Min(RecordsPerSegment, entries.Count - start);
            byte[] bytes = new byte[1 + count * RecordSize];
            bytes[0] = DataVersion;
            for (int i = 0; i < count; i++)
            {
                KeyValuePair<int, ushort> entry = entries[start + i];
                int offset = 1 + i * RecordSize;
                bytes[offset] = (byte)entry.Key;
                bytes[offset + 1] = (byte)(entry.Key >> 8);
                bytes[offset + 2] = (byte)entry.Value;
                bytes[offset + 3] = (byte)(entry.Value >> 8);
            }
            segments[segmentIndex] = bytes;
        }
        return segments;
    }

    static void WriteSegment(ChunkData data, int segmentIndex)
    {
        lock (data)
        {
            if (data.SerializedRevision != data.Revision)
            {
                data.SerializedSegments = Serialize(data);
                data.SerializedRevision = data.Revision;
            }
            if (data.Segments.TryGetValue(segmentIndex,
                out ChunkCustomData segment))
            {
                segment.data = segmentIndex < data.SerializedSegments.Length
                    ? data.SerializedSegments[segmentIndex] : new byte[0];
            }
        }
    }

    // ####################################################################
    // Reconstruct paint values and intercept chunk texture access
    // ####################################################################

    static int GetBlockIndex(int x, int y, int z)
        => x + z * 16 + y * 256;

    static ushort GetHighBits(Chunk chunk, int x, int y, int z)
    {
        int blockIndex = GetBlockIndex(x, y, z);
        if (ChunkDataByChunk.TryGetValue(chunk, out ChunkData data))
        {
            lock (data)
            {
                if (IsCurrentLocked(chunk, data))
                {
                    RequireValid(data);
                    return data.HighBits.TryGetValue(blockIndex,
                        out ushort cachedBits) ? cachedBits : (ushort)0;
                }
            }
        }
        else if (!chunk.ChunkCustomData.dict.ContainsKey(GetDataKey(0)))
            return 0;

        data = GetChunkData(chunk, false);
        if (data == null) return 0;
        lock (data)
        {
            return data.HighBits.TryGetValue(blockIndex,
                out ushort highBits) ? highBits : (ushort)0;
        }
    }

    static void SetHighBits(Chunk chunk, int x, int y, int z,
        ushort highBits)
    {
        ChunkData data = GetChunkData(chunk, highBits != 0);
        if (data == null) return;

        lock (data)
        {
            int blockIndex = GetBlockIndex(x, y, z);
            bool hasCurrent = data.HighBits.TryGetValue(blockIndex,
                out ushort current);
            if ((highBits == 0 && !hasCurrent) ||
                (highBits != 0 && hasCurrent && current == highBits))
                return;
            if (highBits == 0)
                data.HighBits.Remove(blockIndex);
            else
                data.HighBits[blockIndex] = highBits;
            data.Revision++;
            data.SerializedRevision = -1;

            if (data.HighBits.Count > 0)
            {
                int segmentCount = (data.HighBits.Count + RecordsPerSegment - 1) /
                    RecordsPerSegment;
                EnsureSegments(chunk, data, segmentCount);
            }
        }
    }

    static long ReadStoredTexture(Chunk chunk, int x, int y, int z)
        => chunk.chnTextures[0].Get(x, y, z);

    /// <summary>Reads a chunk texture value with its extended paint bits restored.</summary>
    /// <param name="chunk">The chunk containing the block.</param>
    /// <param name="x">The block-local X coordinate.</param>
    /// <param name="y">The block-local Y coordinate.</param>
    /// <param name="z">The block-local Z coordinate.</param>
    /// <returns>The packed six-face texture value.</returns>
    internal static long GetTexture(Chunk chunk, int x, int y, int z)
    {
        long stored = ReadStoredTexture(chunk, x, y, z);
        return ExtendedPaintIds.RestoreExtendedPaintBits(stored,
            GetHighBits(chunk, x, y, z));
    }

    /// <summary>Reads a texture value from the requested chunk channel.</summary>
    /// <param name="chunk">The chunk containing the block.</param>
    /// <param name="x">The block-local X coordinate.</param>
    /// <param name="y">The block-local Y coordinate.</param>
    /// <param name="z">The block-local Z coordinate.</param>
    /// <param name="channel">The texture channel index.</param>
    /// <returns>The texture value, restoring extended paint bits for channel zero.</returns>
    internal static long GetTexture(Chunk chunk, int x, int y, int z,
        int channel)
    {
        if (channel != 0) return chunk.chnTextures[channel].Get(x, y, z);
        return GetTexture(chunk, x, y, z);
    }

    /// <summary>Reconstructs a full texture value by merging sidecar high bits with vanilla's packed bytes.</summary>
    [HarmonyPatch(typeof(Chunk), "GetTextureFull")]
    static class ChunkGetTextureFullPatch
    {
        static bool Prefix(Chunk __instance, int _x, int _y, int _z,
            int channel, ref long __result)
        {
            if (channel != 0 || Chunk.IgnorePaintTextures) return true;
            __result = GetTexture(__instance, _x, _y, _z);
            return false;
        }
    }

    /// <summary>Returns all channel values with extended paint bits restored for callers that need a texture array.</summary>
    [HarmonyPatch(typeof(Chunk), "GetTextureFullArray")]
    static class ChunkGetTextureFullArrayPatch
    {
        static bool Prefix(Chunk __instance, int _x, int _y, int _z,
            bool applyIgnore, ref TextureFullArray __result)
        {
            if (applyIgnore && Chunk.IgnorePaintTextures) return true;
            __result = new TextureFullArray(GetTexture(__instance, _x, _y,
                _z));
            return false;
        }
    }

    /// <summary>Stores high paint bits in custom data while leaving vanilla's six face bytes unchanged.</summary>
    [HarmonyPatch(typeof(Chunk), "SetTextureFull")]
    static class ChunkSetTextureFullPatch
    {
        static void Prefix(Chunk __instance, int _x, int _y, int _z,
            ref long _texturefull, int channel, out int __state)
        {
            __state = -1;
            if (channel != 0) return;
            GetChunkData(__instance, false);
            __state = ExtendedPaintIds.GetExtendedPaintBits(_texturefull);
            _texturefull = ExtendedPaintIds.GetLegacyTexture(_texturefull);
        }

        static void Postfix(Chunk __instance, int _x, int _y, int _z,
            int channel, int __state)
        {
            if (__state < 0 || channel != 0) return;
            SetHighBits(__instance, _x, _y, _z, (ushort)__state);
        }
    }

    /// <summary>Tracks old and incoming face bits across vanilla's texture-array setter.</summary>
    sealed class SetArrayState
    {
        internal long PreviousTexture;
        internal ushort NewHighBits;
    }

    /// <summary>Restores extended IDs after the combined chunk texture-array getter/setter updates legacy data.</summary>
    [HarmonyPatch(typeof(Chunk), "GetSetTextureFullArray")]
    static class ChunkGetSetTextureFullArrayPatch
    {
        static void Prefix(Chunk __instance, int _x, int _y, int _z,
            ref TextureFullArray _texturefullArray, out SetArrayState __state)
        {
            __state = new SetArrayState
            {
                PreviousTexture = GetTexture(__instance, _x, _y, _z),
                NewHighBits = (ushort)ExtendedPaintIds.GetExtendedPaintBits(
                    _texturefullArray[0])
            };
            _texturefullArray[0] = ExtendedPaintIds.GetLegacyTexture(
                _texturefullArray[0]);
        }

        static void Postfix(Chunk __instance, int _x, int _y, int _z,
            SetArrayState __state, ref TextureFullArray __result)
        {
            SetHighBits(__instance, _x, _y, _z, __state.NewHighBits);
            __result[0] = __state.PreviousTexture;
        }
    }
}
