using System;
using System.Collections.Generic;
using HarmonyLib;

internal static class ExtendedImposterTextures
{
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

        int configuredPaintId = int.Parse(value);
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

    [HarmonyPatch(typeof(DynamicMeshBlockSwap), "Init")]
    static class DynamicMeshBlockSwapInitPatch
    {
        static void Postfix() => RefreshExtendedPaintIdMap();
    }

    [HarmonyPatch(typeof(PrefabHelpers), "SimplifyPrefab")]
    static class PrefabSimplifyPatch
    {
        static void Prefix(out PrefabSimplifyState __state)
        {
            __state = null;
            if (PrefabEditModeManager.Instance.VoxelPrefab == null) return;

            Dictionary<int, int> paintIds = GetExtendedPaintIdMap();
            if (paintIds.Count == 0) return;

            PrefabSimplifyState state = new PrefabSimplifyState();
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
            if (state.Snapshots.Count == 0) return;

            state.IgnorePaintTextures = Chunk.IgnorePaintTextures;
            __state = state;
            PendingPrefabSimplify = state;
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

    [HarmonyPatch(typeof(PrefabHelpers), "simplifyPrefab1")]
    static class PrefabSimplifyStep1Patch
    {
        static void Postfix()
        {
            PrefabSimplifyState state = PendingPrefabSimplify;
            if (state == null) return;

            ChunkCluster chunkCache = GameManager.Instance.World.ChunkCache;
            int offsetX = -chunkCache.ChunkMinPos.x * 16;
            int offsetZ = -chunkCache.ChunkMinPos.y * 16;
            foreach (PrefabTextureSnapshot snapshot in state.Snapshots)
            {
                Vector3i chunkPos = snapshot.Chunk.ToWorldPos();
                int index = snapshot.X + chunkPos.x + offsetX +
                    snapshot.Y * PrefabHelpers.dim.x +
                    (snapshot.Z + chunkPos.z + offsetZ) *
                    PrefabHelpers.dim.x * PrefabHelpers.dim.y;
                if ((uint)index >= (uint)PrefabHelpers.blockIds.Length ||
                    !PrefabHelpers.bTouched[index] ||
                    PrefabHelpers.blockIds[index].type !=
                        snapshot.TargetBlockId || snapshot.TextureFull != 0L)
                    continue;

                snapshot.Chunk.SetTextureFull(snapshot.X, snapshot.Y,
                    snapshot.Z, ExtendedPaintIds.CreateUniform(snapshot.PaintId));
            }
        }
    }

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
