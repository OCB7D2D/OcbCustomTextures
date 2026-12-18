using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;

internal static class ExtendedPaintIds
{
    internal const int PaintIdCapacity = 1024;

    // Keep the six legacy bytes and use the unused upper bits for extended IDs.
    const int FaceCount = 6;
    const int MaxPaintId = PaintIdCapacity - 1;
    const ulong FormatMask = 0xF000000000000000UL;
    const ulong FormatTag = 0xA000000000000000UL;

    internal static int GetPaintId(long textureFull, BlockFace face)
    {
        int faceIndex = (int)face;
        if ((uint)faceIndex >= FaceCount)
            throw new ArgumentOutOfRangeException(nameof(face));
        return GetPaintId(textureFull, faceIndex);
    }

    static bool IsExtended(long textureFull)
        => (unchecked((ulong)textureFull) & FormatMask) == FormatTag;

    internal static int GetExtendedPaintBits(long textureFull)
        => IsExtended(textureFull)
            ? (int)(unchecked((ulong)textureFull) >> 48 & 0x0FFFUL)
            : 0;

    internal static long GetLegacyTexture(long textureFull)
        => unchecked((long)(unchecked((ulong)textureFull) &
            0x0000FFFFFFFFFFFFUL));

    internal static long RestoreExtendedPaintBits(long textureFull,
        int highPaintBits)
    {
        ulong value = unchecked((ulong)textureFull) & 0x0000FFFFFFFFFFFFUL;
        if (highPaintBits != 0)
            value |= (ulong)(highPaintBits & 0x0FFF) << 48 | FormatTag;
        return unchecked((long)value);
    }

    internal static int GetPaintId(long textureFull, int faceIndex)
    {
        if ((uint)faceIndex >= FaceCount)
            throw new ArgumentOutOfRangeException(nameof(faceIndex));

        ulong value = unchecked((ulong)textureFull);
        int paintId = (int)(value >> (faceIndex * 8) & byte.MaxValue);
        if ((value & FormatMask) == FormatTag)
            paintId |= (int)(value >> (48 + faceIndex * 2) & 3UL) << 8;
        return paintId;
    }

    internal static long SetPaintId(long textureFull, BlockFace face, int paintId)
    {
        int faceIndex = (int)face;
        if ((uint)faceIndex >= FaceCount)
            throw new ArgumentOutOfRangeException(nameof(face));
        if ((uint)paintId > MaxPaintId)
            throw new ArgumentOutOfRangeException(nameof(paintId), paintId,
                "Paint IDs must be between 0 and 1023.");

        int id0 = GetPaintId(textureFull, 0);
        int id1 = GetPaintId(textureFull, 1);
        int id2 = GetPaintId(textureFull, 2);
        int id3 = GetPaintId(textureFull, 3);
        int id4 = GetPaintId(textureFull, 4);
        int id5 = GetPaintId(textureFull, 5);
        switch (faceIndex)
        {
            case 0: id0 = paintId; break;
            case 1: id1 = paintId; break;
            case 2: id2 = paintId; break;
            case 3: id3 = paintId; break;
            case 4: id4 = paintId; break;
            case 5: id5 = paintId; break;
        }

        bool hasExtendedId = id0 > byte.MaxValue || id1 > byte.MaxValue ||
            id2 > byte.MaxValue || id3 > byte.MaxValue ||
            id4 > byte.MaxValue || id5 > byte.MaxValue;
        ulong encoded = (ulong)(id0 & byte.MaxValue) |
            (ulong)(id1 & byte.MaxValue) << 8 |
            (ulong)(id2 & byte.MaxValue) << 16 |
            (ulong)(id3 & byte.MaxValue) << 24 |
            (ulong)(id4 & byte.MaxValue) << 32 |
            (ulong)(id5 & byte.MaxValue) << 40;
        if (hasExtendedId)
        {
            encoded |= (ulong)(id0 >> 8 & 3) << 48 |
                (ulong)(id1 >> 8 & 3) << 50 |
                (ulong)(id2 >> 8 & 3) << 52 |
                (ulong)(id3 >> 8 & 3) << 54 |
                (ulong)(id4 >> 8 & 3) << 56 |
                (ulong)(id5 >> 8 & 3) << 58 | FormatTag;
        }
        return unchecked((long)encoded);
    }

    internal static long CreateUniform(int paintId)
    {
        long textureFull = 0;
        for (int i = 0; i < FaceCount; i++)
            textureFull = SetPaintId(textureFull, (BlockFace)i, paintId);
        return textureFull;
    }

    internal static long ReplaceStoredPaints(long textureFull, int sourceId, int targetId)
    {
        for (int i = 0; i < FaceCount; i++)
            if (GetPaintId(textureFull, i) == sourceId)
                textureFull = SetPaintId(textureFull, (BlockFace)i, targetId);
        return textureFull;
    }

    internal static TextureFullArray MirrorTexture(
        EnumMirrorAlong axis,
        BlockShape shape,
        int sourceRotation,
        int targetRotation,
        TextureFullArray texture)
    {
        TextureFullArray mirrored = new TextureFullArray(0L);
        for (int i = 0; i < FaceCount; i++)
        {
            BlockFace targetFace = (BlockFace)i;
            shape.MirrorFace(axis, sourceRotation, targetRotation, targetFace,
                out BlockFace sourceFace, out BlockFace mirroredFace);
            int paintId = GetPaintId(texture[0], sourceFace);
            mirrored[0] = SetPaintId(mirrored[0], mirroredFace, paintId);
        }
        return mirrored;
    }

    internal static long GetRawTexture(Chunk chunk, int x, int y, int z)
        => chunk.GetTextureFullArray(x, y, z, false)[0];

    static int GetHeldBlockPaintId(EntityPlayerLocal player)
        => GetPaintId(player.inventory.holdingItemItemValue.TextureFullArray[0], 0);

    [HarmonyPatch(typeof(Chunk), "GetBlockFaceTexture")]
    static class ChunkGetBlockFaceTexturePatch
    {
        static bool Prefix(Chunk __instance, int _x, int _y, int _z,
            BlockFace _face, int channel, ref int __result)
        {
            if ((uint)_face >= FaceCount || channel != 0) return true;
            __result = GetPaintId(GetRawTexture(__instance, _x, _y, _z), _face);
            return false;
        }
    }

    [HarmonyPatch(typeof(XUiC_ItemStack), "updateBackgroundTexture")]
    static class ItemStackBackgroundTexturePatch
    {
        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = new List<CodeInstruction>(instructions);
            int conversions = 0;
            foreach (CodeInstruction instruction in code)
            {
                if (instruction.opcode != OpCodes.Conv_U1) continue;
                instruction.opcode = OpCodes.Nop;
                instruction.operand = null;
                conversions++;
            }
            if (conversions != 1)
                throw new InvalidOperationException(
                    "Expected one byte conversion in item-stack texture preview.");
            return code;
        }
    }

    [HarmonyPatch(typeof(Chunk), "SetBlockFaceTexture")]
    static class ChunkSetBlockFaceTexturePatch
    {
        static bool Prefix(Chunk __instance, int _x, int _y, int _z,
            BlockFace _face, int _texture, int channel, ref long __result)
        {
            if ((uint)_face >= FaceCount || channel != 0) return true;
            long previous = GetRawTexture(__instance, _x, _y, _z);
            __result = previous;
            __instance.SetTextureFull(_x, _y, _z,
                SetPaintId(previous, _face, _texture), channel);
            return false;
        }
    }

    [HarmonyPatch(typeof(Chunk), "Value64FullToIndex")]
    static class ChunkValue64FullToIndexPatch
    {
        static bool Prefix(long _valueFull, BlockFace _blockFace, ref int __result)
        {
            if ((uint)_blockFace >= FaceCount) return true;
            __result = GetPaintId(_valueFull, _blockFace);
            return false;
        }
    }

    [HarmonyPatch(typeof(Chunk), "TextureIdxToTextureFullValue64")]
    static class ChunkTextureIdxToTextureFullValue64Patch
    {
        static bool Prefix(int _idx, ref long __result)
        {
            __result = CreateUniform(_idx);
            return false;
        }
    }

    // Reuse channel values outside the game's supported 0/255 range.
    static byte EncodeNetworkChannel(byte channel, int paintId)
    {
        return (byte)(0x40 | (channel == byte.MaxValue ? 0x80 : 0) |
            (paintId >> 8 & 3));
    }

    static bool TryDecodeNetworkChannel(byte encoded, out byte channel,
        out int highPaintIdBits)
    {
        if ((encoded & 0x7C) != 0x40)
        {
            channel = encoded;
            highPaintIdBits = 0;
            return false;
        }
        channel = (encoded & 0x80) != 0 ? byte.MaxValue : (byte)0;
        highPaintIdBits = encoded & 3;
        return true;
    }

    [HarmonyPatch(typeof(NetPackageSetBlockTexture), "Setup")]
    static class NetPackageSetBlockTextureSetupPatch
    {
        static bool Prefix(NetPackageSetBlockTexture __instance,
            Vector3i _blockPos, BlockFace _blockFace, int _idx,
            int _playerIdThatChanged, byte _channel,
            ref NetPackageSetBlockTexture __result)
        {
            if (_idx <= byte.MaxValue) return true;
            if (_idx > MaxPaintId)
                throw new ArgumentOutOfRangeException(nameof(_idx));
            if (_channel != 0 && _channel != byte.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(_channel));

            __instance.blockPos = _blockPos;
            __instance.blockFace = _blockFace;
            __instance.idx = (byte)_idx;
            __instance.playerIdThatChanged = _playerIdThatChanged;
            __instance.channel = EncodeNetworkChannel(_channel, _idx);
            __result = __instance;
            return false;
        }
    }

    [HarmonyPatch(typeof(NetPackageSetBlockTexture), "ProcessPackage")]
    static class NetPackageSetBlockTextureProcessPackagePatch
    {
        static bool Prefix(NetPackageSetBlockTexture __instance, World _world)
        {
            if (!TryDecodeNetworkChannel(__instance.channel,
                out byte channel, out int highPaintIdBits)) return true;

            int paintId = __instance.idx | highPaintIdBits << 8;
            if (_world != null && _world.ChunkCache != null)
                GameManager.Instance.SetBlockTextureClient(
                    (BlockValueRef)__instance.blockPos, __instance.blockFace,
                    paintId, channel);
            if (!SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer)
                return false;

            NetPackageSetBlockTexture package = NetPackageManager
                .GetPackage<NetPackageSetBlockTexture>().Setup(
                    __instance.blockPos, __instance.blockFace, paintId,
                    __instance.playerIdThatChanged, channel);
            SingletonMonoBehaviour<ConnectionManager>.Instance.SendPackage(
                (NetPackage)package,
                _allButAttachedToEntityId: __instance.playerIdThatChanged);
            return false;
        }
    }

    [HarmonyPatch(typeof(GameManager), "SetBlockTextureClient")]
    static class GameManagerSetBlockTextureClientPatch
    {
        static bool Prefix(GameManager __instance, BlockValueRef _bvRef,
            BlockFace _blockFace, int _idx, byte _channel)
        {
            if (_blockFace != BlockFace.None) return true;
            if (_channel == byte.MaxValue)
                _channel = 0;
            else if (_channel != 0)
            {
                Log.Error("Specified texture channel \"{0}\" is out of range of the project channel count of \"1\".", _channel);
                return false;
            }
            __instance.m_World.ChunkCache.SetTextureFull(
                _bvRef, CreateUniform(_idx), _channel);
            return false;
        }
    }

    [HarmonyPatch(typeof(Prefab), "mirrorTexture")]
    static class PrefabMirrorTexturePatch
    {
        static bool Prefix(EnumMirrorAlong _axis, BlockShape _shape,
            int _sourceRot, int _targetRot, TextureFullArray _tex,
            ref TextureFullArray __result)
        {
            __result = MirrorTexture(_axis, _shape, _sourceRot, _targetRot, _tex);
            return false;
        }
    }

    [HarmonyPatch(typeof(Prefab.PrefabChunk), "GetBlockFaceTexture")]
    static class PrefabChunkGetBlockFaceTexturePatch
    {
        static bool Prefix(Prefab.PrefabChunk __instance, int _x, int _y,
            int _z, BlockFace _blockFace, int _channel, ref int __result)
        {
            if ((uint)_blockFace >= FaceCount || _channel != 0) return true;
            long textureFull = __instance.GetTextureFull(
                _x, _y, _z, _channel);
            if (!IsExtended(textureFull)) return true;
            __result = GetPaintId(textureFull, _blockFace);
            return false;
        }
    }

    [HarmonyPatch(typeof(PrefabHelpers), "mergePrefab")]
    static class PrefabMergeTexturePatch
    {
        sealed class TextureSnapshot
        {
            internal Chunk Chunk;
            internal int X;
            internal int Y;
            internal int Z;
            internal int TargetBlockId;
            internal long TextureFull;
            internal int[] MergeTextureIds;
        }

        sealed class State
        {
            internal bool RebuildMesh;
            internal readonly List<TextureSnapshot> Snapshots =
                new List<TextureSnapshot>();
        }

        static void Prefix(ref bool _bRebuildMesh, out State __state)
        {
            State state = new State { RebuildMesh = _bRebuildMesh };
            List<Chunk> chunks = GameManager.Instance.World.ChunkCache
                .GetChunkArrayCopySync();
            foreach (Chunk chunk in chunks)
            {
                chunk.LoopOverAllBlocks((ChunkBlockLayer.LoopBlocksDelegate)
                    ((_x, _y, _z, blockValue) =>
                    {
                        if (blockValue.isair || _y < 1 || _y > 252) return;
                        Block block = blockValue.Block;
                        int[] mergeTextureIds = block.MergeIntoTexIds;
                        if (block.MergeIntoId == 0 || mergeTextureIds == null)
                            return;

                        long textureFull = GetRawTexture(chunk, _x, _y, _z);
                        bool needsExtendedFormat = IsExtended(textureFull);
                        for (int i = 0; i < mergeTextureIds.Length &&
                            !needsExtendedFormat; i++)
                            needsExtendedFormat =
                                mergeTextureIds[i] > byte.MaxValue;
                        if (!needsExtendedFormat) return;

                        state.Snapshots.Add(new TextureSnapshot
                        {
                            Chunk = chunk,
                            X = _x,
                            Y = _y,
                            Z = _z,
                            TargetBlockId = block.MergeIntoId,
                            TextureFull = textureFull,
                            MergeTextureIds = mergeTextureIds
                        });
                    }), true);
            }

            __state = state;
            if (state.Snapshots.Count > 0 && state.RebuildMesh)
                _bRebuildMesh = false;
        }

        static void Postfix(State __state)
        {
            if (__state == null || __state.Snapshots.Count == 0) return;
            foreach (TextureSnapshot snapshot in __state.Snapshots)
            {
                if (snapshot.Chunk.GetBlock(snapshot.X, snapshot.Y,
                    snapshot.Z).type != snapshot.TargetBlockId)
                    continue;

                long textureFull = 0;
                for (int i = 0; i < FaceCount; i++)
                {
                    int paintId = GetPaintId(snapshot.TextureFull, i);
                    if (paintId == 0)
                        paintId = snapshot.MergeTextureIds[i];
                    textureFull = SetPaintId(textureFull, (BlockFace)i, paintId);
                }
                snapshot.Chunk.SetTextureFull(snapshot.X, snapshot.Y,
                    snapshot.Z, textureFull);
            }

            if (__state.RebuildMesh)
                PrefabHelpers.rebuildMesh();
        }
    }

    [HarmonyPatch(typeof(Prefab), "Replace",
        new Type[] { typeof(int), typeof(int), typeof(int) })]
    static class PrefabReplacePatch
    {
        static bool Prefix(Prefab __instance, int _searchPaintId,
            int _replacePaintId, int _blockId = -1)
        {
            for (int x = 0; x < __instance.size.x; x++)
                for (int z = 0; z < __instance.size.z; z++)
                    for (int y = 0; y < __instance.size.y; y++)
                    {
                        BlockValue block = __instance.GetBlock(x, y, z);
                        if (block.ischild ||
                            _blockId != -1 && _blockId != block.type)
                            continue;

                        TextureFullArray texture = __instance.GetTexture(x, y, z);
                        long before = texture[0];
                        long after = ReplaceStoredPaints(before,
                            _searchPaintId, _replacePaintId);
                        if (after == before) continue;
                        texture[0] = after;
                        __instance.SetTexture(x, y, z, texture);
                    }
            return false;
        }
    }

    [HarmonyPatch(typeof(Prefab), "hasTexture")]
    static class PrefabHasTexturePatch
    {
        static bool Prefix(TextureFullArray _fullTexture, int _textureIdx,
            ref bool __result)
        {
            for (int i = 0; i < FaceCount; i++)
                if (GetPaintId(_fullTexture[0], i) == _textureIdx)
                {
                    __result = true;
                    return false;
                }
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(XUiC_MaterialStack), "SetSelectedTextureForItem")]
    static class MaterialStackSetSelectedTextureForItemPatch
    {
        static bool Prefix(XUiC_MaterialStack __instance)
        {
            if (!__instance.IsLocked)
            {
                EntityPlayerLocal player = __instance.xui.playerUI.entityPlayer;
                if (player.inventory.holdingItem is ItemClassBlock)
                {
                    player.inventory.holdingItemItemValue.SetTextureFull(0,
                        Chunk.TextureIdxToTextureFullValue64(
                            __instance.textureData.ID));
                }
                else
                {
                    ((ItemActionTextureBlock.ItemActionTextureBlockData)
                        player.inventory.holdingItemData.actionData[1]).idx =
                        __instance.textureData.ID;
                    player.inventory.holdingItemItemValue.Meta =
                        __instance.textureData.ID;
                }
            }
            __instance.IsSelected = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(XUiC_MaterialStackGrid), "SetMaterials")]
    static class MaterialStackGridSetMaterialsPatch
    {
        static void Prefix(XUiC_MaterialStackGrid __instance,
            ref int newSelectedMaterial)
        {
            EntityPlayerLocal player = __instance.xui.playerUI.entityPlayer;
            if (!(player.inventory.holdingItem is ItemClassBlock)) return;

            int paintId = GetHeldBlockPaintId(player);
            if (paintId > byte.MaxValue &&
                newSelectedMaterial == (paintId & byte.MaxValue))
                newSelectedMaterial = paintId;
        }
    }

    [HarmonyPatch(typeof(ItemActionTextureBlock), "replacePaintInCurrentPrefab")]
    static class ReplacePaintInCurrentPrefabPatch
    {
        static bool Prefix(Vector3i _blockPos, int _searchPaintId,
            int _replacePaintId, int _channel)
        {
            World world = GameManager.Instance.World;
            DynamicPrefabDecorator decorator = world.ChunkCache.ChunkProvider
                .GetDynamicPrefabDecorator();
            if (decorator == null) return false;
            PrefabInstance prefab = decorator.GetPrefabFromWorldPosInside(
                _blockPos.x, _blockPos.z);
            if (prefab == null) return false;

            Vector3i min = prefab.boundingBoxPosition;
            Vector3i max = min + prefab.boundingBoxSize;
            for (int x = min.x; x <= max.x; x++)
                for (int z = min.z; z <= max.z; z++)
                    for (int y = 0; y < 256; y++)
                    {
                        BlockValue block = world.GetBlock(x, y, z);
                        if (block.isair) continue;
                        long texture = world.GetTexture(x, y, z, _channel);
                        long replaced = ReplacePaintWithBaseFallback(texture,
                            block, _searchPaintId, _replacePaintId, _channel);
                        if (replaced != texture)
                            world.SetTexture(x, y, z, replaced, _channel);
                    }
            return false;
        }
    }

    [HarmonyPatch(typeof(ItemActionTextureBlock), "replacePaintInCurrentSelection")]
    static class ReplacePaintInCurrentSelectionPatch
    {
        static bool Prefix(int _searchPaintId, int _replacePaintId, int _channel)
        {
            if (!(GameManager.Instance.GetActiveBlockTool() is
                BlockToolSelection selection)) return false;
            World world = GameManager.Instance.World;
            Vector3i min = selection.SelectionMin;
            Vector3i size = selection.SelectionSize;
            for (int x = min.x; x < min.x + size.x; x++)
                for (int z = min.z; z < min.z + size.z; z++)
                    for (int y = min.y; y < min.y + size.y; y++)
                    {
                        BlockValue block = world.GetBlock(x, y, z);
                        if (block.isair) continue;
                        long texture = world.GetTexture(x, y, z, _channel);
                        long replaced = ReplacePaintWithBaseFallback(texture,
                            block, _searchPaintId, _replacePaintId, _channel);
                        if (replaced != texture)
                            world.SetTexture(x, y, z, replaced, _channel);
                    }
            return false;
        }
    }

    [HarmonyPatch(typeof(XUiC_LevelToolsHelpers), "ReplacePaint")]
    static class LevelToolsReplacePaintPatch
    {
        static bool Prefix(int _sourcePaintId, int _targetPaintId)
        {
            HashSet<Chunk> changedChunks = new HashSet<Chunk>();
            bool useSelection = BlockToolSelection.Instance.SelectionActive;
            Vector3i selectionMin = BlockToolSelection.Instance.SelectionMin;
            Vector3i selectionMax = selectionMin +
                BlockToolSelection.Instance.SelectionSize - Vector3i.one;
            List<Chunk> chunks = GameManager.Instance.World.ChunkCache
                .GetChunkArrayCopySync();
            foreach (Chunk chunk in chunks)
            {
                chunk.LoopOverAllBlocks((ChunkBlockLayer.LoopBlocksDelegate)
                    ((_x, _y, _z, _block) =>
                    {
                        if (useSelection)
                        {
                            Vector3i worldPos = chunk.ToWorldPos(
                                new Vector3i(_x, _y, _z));
                            if (worldPos.x < selectionMin.x ||
                                worldPos.x > selectionMax.x ||
                                worldPos.y < selectionMin.y ||
                                worldPos.y > selectionMax.y ||
                                worldPos.z < selectionMin.z ||
                                worldPos.z > selectionMax.z)
                                return;
                        }

                        long texture = chunk.GetTextureFull(_x, _y, _z, 0);
                        long replaced = ReplaceStoredPaints(texture,
                            _sourcePaintId, _targetPaintId);
                        if (replaced == texture) return;
                        chunk.SetTextureFull(_x, _y, _z, replaced);
                        changedChunks.Add(chunk);
                    }));
            }
            foreach (Chunk chunk in changedChunks)
                chunk.NeedsRegeneration = true;
            if (changedChunks.Count > 0)
                PrefabEditModeManager.Instance.NeedsSaving = true;
            return false;
        }
    }

    static long ReplacePaintWithBaseFallback(long texture, BlockValue block,
        int sourceId, int targetId, int channel)
    {
        for (int i = 0; i < FaceCount; i++)
        {
            BlockFace face = (BlockFace)i;
            int paintId = GetPaintId(texture, face);
            if (paintId == 0)
                paintId = GameUtils.FindPaintIdForBlockFace(block, face,
                    out string _, channel);
            if (paintId == sourceId)
                texture = SetPaintId(texture, face, targetId);
        }
        return texture;
    }
}
