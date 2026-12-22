using System;
using System.Collections.Generic;
using HarmonyLib;

/// <summary>
/// Preserves extended paint IDs through prefab simplification and imposter swaps.
/// Vanilla block-exchange data stores only byte-sized IDs, so the high bits must
/// be restored after the game rebuilds the prefab mesh.
/// </summary>
internal static class ExtendedImposterTextures
{
    /// <summary>Captures a block's position, replacement target, and full paint value before imposter simplification.</summary>
    sealed class PrefabTextureSnapshot
    {
        internal Chunk Chunk;
        internal int X;
        internal int Y;
        internal int Z;
        internal int TargetBlockId;
        internal int PaintId;
        internal long TextureFull;
    }

    /// <summary>Tracks paint snapshots and the global texture-ignore flag across one prefab simplification pass.</summary>
    sealed class PrefabSimplifyState
    {
        internal bool IgnorePaintTextures;
        internal readonly List<PrefabTextureSnapshot> Snapshots =
            new List<PrefabTextureSnapshot>();
    }

    static readonly object PaintIdsLock = new object();
    static volatile Dictionary<int, int> ExtendedPaintIdMap;
    static PrefabSimplifyState PendingPrefabSimplify;

    static bool TryGetExtendedPaintId(Block block, out int paintId)
    {
        paintId = 0;
        if (block.ImposterExchange == 0 ||
            !block.Properties.Params1.TryGetValue("ImposterExchange",
                out string value))
            return false;

        if (!int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int configuredPaintId))
            throw new ArgumentException("ImposterExchange paint ID must be an integer.", nameof(value));
        if (configuredPaintId < 0 ||
            configuredPaintId >= ExtendedPaintIds.PaintIdCapacity)
            throw new ArgumentOutOfRangeException(nameof(block),
                configuredPaintId,
                "ImposterExchange paint IDs must be between 0 and 1023.");
        if (configuredPaintId <= byte.MaxValue) return false;

        paintId = configuredPaintId;
        return true;
    }

    static Dictionary<int, int> BuildExtendedPaintIdMap()
    {
        Dictionary<int, int> map = new Dictionary<int, int>();
        foreach (Block block in Block.list)
        {
            if (block == null) continue;
            if (TryGetExtendedPaintId(block, out int paintId))
                map[block.blockID] = paintId;
        }
        return map;
    }

    static Dictionary<int, int> GetExtendedPaintIdMap()
    {
        if (ExtendedPaintIdMap != null) return ExtendedPaintIdMap;
        lock (PaintIdsLock)
        {
            if (ExtendedPaintIdMap == null)
                ExtendedPaintIdMap = BuildExtendedPaintIdMap();
            return ExtendedPaintIdMap;
        }
    }

    static void RefreshExtendedPaintIdMap()
    {
        lock (PaintIdsLock)
            ExtendedPaintIdMap = BuildExtendedPaintIdMap();
    }

    /// <summary>Preserves the global paint-ignore flag while prefab saving can temporarily change it.</summary>
    sealed class PrefabSaveState
    {
        internal bool IgnorePaintTextures;
    }

    /// <summary>Restores paint-ignore state and leaves a failed prefab marked dirty instead of appearing safely saved.</summary>
    [HarmonyPatch(typeof(PrefabEditModeManager), "SaveVoxelPrefab")]
    static class PrefabSaveStatePatch
    {
        static void Prefix(out PrefabSaveState __state)
        {
            __state = new PrefabSaveState
            {
                IgnorePaintTextures = Chunk.IgnorePaintTextures
            };
        }

        static void Postfix(PrefabEditModeManager __instance, bool __result)
        {
            if (!__result && __instance.VoxelPrefab != null)
                __instance.NeedsSaving = true;
        }

        static Exception Finalizer(PrefabEditModeManager __instance, PrefabSaveState __state,
            ref bool __result, Exception __exception)
        {
            if (__state != null)
                Chunk.IgnorePaintTextures = __state.IgnorePaintTextures;
            if (__exception == null) return null;
            if (__instance.VoxelPrefab != null) __instance.NeedsSaving = true;
            __result = false;
            Log.Error("[OcbCustomTextures] Prefab save failed; some files may already have been written: {0}", __exception);
            return null;
        }
    }

    /// <summary>Refreshes the extended imposter paint-ID map after the game's block-swap table is initialized.</summary>
    [HarmonyPatch(typeof(DynamicMeshBlockSwap), "Init")]
    static class DynamicMeshBlockSwapInitPatch
    {
        static void Postfix() => RefreshExtendedPaintIdMap();
    }

    /// <summary>Snapshots extended paint before prefab simplification and temporarily allows vanilla to process it.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), "SimplifyPrefab")]
    static class PrefabSimplifyPatch
    {
        static void Prefix(out PrefabSimplifyState __state)
        {
            __state = null;
            if (PrefabEditModeManager.Instance.VoxelPrefab == null) return;

            Dictionary<int, int> paintIds = GetExtendedPaintIdMap();
            PrefabSimplifyState state = new PrefabSimplifyState();
            if (paintIds.Count > 0)
            {
                List<Chunk> chunks = GameManager.Instance.World.ChunkCache
                    .GetChunkArrayCopySync();
                foreach (Chunk chunk in chunks)
                {
                    chunk.LoopOverAllBlocks((ChunkBlockLayer.LoopBlocksDelegate)
                        ((_x, _y, _z, blockValue) =>
                        {
                            if (blockValue.isair ||
                                !paintIds.TryGetValue(blockValue.type,
                                    out int paintId))
                                return;

                            state.Snapshots.Add(new PrefabTextureSnapshot
                            {
                                Chunk = chunk,
                                X = _x,
                                Y = _y,
                                Z = _z,
                                TargetBlockId = blockValue.Block.ImposterExchange,
                                PaintId = paintId,
                                TextureFull = ExtendedPaintIds.GetRawTexture(chunk,
                                    _x, _y, _z)
                            });
                        }), true);
                }
            }

            state.IgnorePaintTextures = Chunk.IgnorePaintTextures;
            __state = state;
            if (state.Snapshots.Count > 0) PendingPrefabSimplify = state;
            Chunk.IgnorePaintTextures = false;
        }

        static Exception Finalizer(PrefabSimplifyState __state,
            Exception __exception)
        {
            if (__state == null) return __exception;
            Chunk.IgnorePaintTextures = __state.IgnorePaintTextures;
            if (ReferenceEquals(PendingPrefabSimplify, __state))
                PendingPrefabSimplify = null;
            return __exception;
        }
    }

    /// <summary>Restores high paint IDs after simplification replaces blocks and rebuilds the prefab mesh.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), "rebuildMesh")]
    static class PrefabRebuildMeshPatch
    {
        static void Prefix()
        {
            PrefabSimplifyState state = PendingPrefabSimplify;
            if (state == null) return;

            ChunkCluster chunkCache = GameManager.Instance.World.ChunkCache;
            int offsetX = -chunkCache.ChunkMinPos.x * 16;
            int offsetZ = -chunkCache.ChunkMinPos.y * 16;
            foreach (PrefabTextureSnapshot snapshot in state.Snapshots)
            {
                if (snapshot.TextureFull != 0L) continue;
                Vector3i chunkPos = snapshot.Chunk.ToWorldPos();
                int x = snapshot.X + chunkPos.x + offsetX;
                int z = snapshot.Z + chunkPos.z + offsetZ;
                if ((uint)x >= (uint)PrefabHelpers.dim.x ||
                    (uint)snapshot.Y >= (uint)PrefabHelpers.dim.y ||
                    (uint)z >= (uint)PrefabHelpers.dim.z)
                    continue;
                int index = x + snapshot.Y * PrefabHelpers.dim.x +
                    z * PrefabHelpers.dim.x * PrefabHelpers.dim.y;
                if (!PrefabHelpers.bTouched[index] ||
                    PrefabHelpers.eInsideOutside[index] == EnumInsideOutside.Inside ||
                    PrefabHelpers.blockIds[index].type != snapshot.TargetBlockId ||
                    snapshot.Chunk.GetBlock(snapshot.X, snapshot.Y, snapshot.Z).type !=
                        snapshot.TargetBlockId)
                    continue;

                long current = ExtendedPaintIds.GetRawTexture(snapshot.Chunk,
                    snapshot.X, snapshot.Y, snapshot.Z);
                // Vanilla may have applied the truncated byte-sized override.
                long legacyOverride = ExtendedPaintIds.CreateUniform(
                    snapshot.PaintId & byte.MaxValue);
                if (current != 0L && current != legacyOverride) continue;
                snapshot.Chunk.SetTextureFull(snapshot.X, snapshot.Y,
                    snapshot.Z, ExtendedPaintIds.CreateUniform(snapshot.PaintId));
            }
        }
    }

    /// <summary>Restores configured extended paint on swapped imposter blocks after dynamic mesh data is applied.</summary>
    [HarmonyPatch(typeof(DynamicMeshChunkData), "ApplyToChunk")]
    static class DynamicMeshChunkDataApplyToChunkPatch
    {
        static void Postfix(DynamicMeshChunkData __instance, Chunk chunk)
        {
            if (!DynamicMeshSettings.UseImposterValues) return;
            Dictionary<int, int> paintIds = GetExtendedPaintIdMap();
            if (paintIds.Count == 0) return;

            int blockIndex = 0;
            int textureIndex = 0;
            for (int y = 0; y < 256; y++)
            {
                if (y < __instance.OffsetY - 1 || y >= __instance.EndY)
                    continue;
                for (int x = 0; x < 16; x++)
                    for (int z = 0; z < 16; z++)
                    {
                        uint rawBlock = __instance.BlockRaw[blockIndex++];
                        if (rawBlock == 0U) continue;

                        BlockValue sourceBlock = new BlockValue(rawBlock);
                        if (paintIds.TryGetValue(sourceBlock.type,
                                out int paintId) &&
                            DynamicMeshBlockSwap.BlockSwaps.TryGetValue(
                                sourceBlock.type, out int targetBlockId) &&
                            targetBlockId != 0 &&
                            (Block.list[targetBlockId].shape.IsTerrain() ||
                             __instance.Textures[textureIndex] == 0L) &&
                            chunk.GetBlock(x, y, z).type == targetBlockId)
                            chunk.SetTextureFull(x, y, z,
                                ExtendedPaintIds.CreateUniform(paintId));

                        textureIndex++;
                    }
            }
        }
    }
}
