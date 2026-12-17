using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

/// <summary>
/// Encodes extended block-paint IDs while preserving vanilla's six-face texture format.
/// </summary>
/// <remarks>
/// The low 48 bits remain the six legacy bytes; a tagged upper-bit payload stores
/// the high two bits for each face.
/// </remarks>
internal static class ExtendedPaintIds
{
    // ####################################################################
    // Pack and retrieve extended paint IDs
    // ####################################################################

    internal const int PaintIdCapacity = 1024;

    // Keep the six legacy bytes and use the unused upper bits for extended IDs.
    const int FaceCount = 6;
    internal const int ExtendedBitsMask = (1 << (FaceCount * 2)) - 1;
    const int MaxPaintId = PaintIdCapacity - 1;
    const ulong FormatMask = 0xF000000000000000UL;
    const ulong FormatTag = 0xA000000000000000UL;

    /// <summary>Gets the paint ID assigned to a block face.</summary>
    /// <param name="textureFull">The packed six-face texture value.</param>
    /// <param name="face">The face whose paint ID is requested.</param>
    /// <returns>The face paint ID, from 0 through 1023.</returns>
    internal static int GetPaintId(long textureFull, BlockFace face)
    {
        int faceIndex = (int)face;
        if ((uint)faceIndex >= FaceCount)
            throw new ArgumentOutOfRangeException(nameof(face));
        return GetPaintId(textureFull, faceIndex);
    }

    static bool IsExtended(long textureFull)
        => (unchecked((ulong)textureFull) & FormatMask) == FormatTag;

    /// <summary>Gets the packed high bits for the six face paint IDs.</summary>
    /// <param name="textureFull">The packed six-face texture value.</param>
    /// <returns>The 12-bit extension payload, or zero for a legacy value.</returns>
    internal static int GetExtendedPaintBits(long textureFull)
        => IsExtended(textureFull)
            ? (int)(unchecked((ulong)textureFull) >> 48 & ExtendedBitsMask)
            : 0;

    /// <summary>Returns the six legacy face bytes without the extended-ID payload.</summary>
    /// <param name="textureFull">The packed six-face texture value.</param>
    /// <returns>The value that vanilla chunk texture storage can preserve.</returns>
    internal static long GetLegacyTexture(long textureFull)
        => unchecked((long)(unchecked((ulong)textureFull) &
            0x0000FFFFFFFFFFFFUL));

    /// <summary>Restores an extended paint payload to a legacy texture value.</summary>
    /// <param name="textureFull">The texture value read from vanilla storage.</param>
    /// <param name="highPaintBits">The packed two-bit extensions for the six faces.</param>
    /// <returns>The combined texture value, including its extension tag when needed.</returns>
    internal static long RestoreExtendedPaintBits(long textureFull,
        int highPaintBits)
    {
        ulong value = unchecked((ulong)textureFull) & 0x0000FFFFFFFFFFFFUL;
        if (highPaintBits != 0)
            value |= (ulong)(highPaintBits & ExtendedBitsMask) << 48 | FormatTag;
        return unchecked((long)value);
    }

    /// <summary>Gets the paint ID at a zero-based face index.</summary>
    /// <param name="textureFull">The packed six-face texture value.</param>
    /// <param name="faceIndex">The face index, from 0 through 5.</param>
    /// <returns>The face paint ID, from 0 through 1023.</returns>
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

    /// <summary>Updates one face paint ID while preserving the other five.</summary>
    /// <param name="textureFull">The packed six-face texture value.</param>
    /// <param name="face">The face to update.</param>
    /// <param name="paintId">The paint ID to assign, from 0 through 1023.</param>
    /// <returns>The packed texture value with the requested face updated.</returns>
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
        ulong encoded = (ulong)((uint)id0 & byte.MaxValue) |
            (ulong)((uint)id1 & byte.MaxValue) << 8 |
            (ulong)((uint)id2 & byte.MaxValue) << 16 |
            (ulong)((uint)id3 & byte.MaxValue) << 24 |
            (ulong)((uint)id4 & byte.MaxValue) << 32 |
            (ulong)((uint)id5 & byte.MaxValue) << 40;
        if (hasExtendedId)
        {
            encoded |= (ulong)((uint)id0 >> 8 & 3) << 48 |
                (ulong)((uint)id1 >> 8 & 3) << 50 |
                (ulong)((uint)id2 >> 8 & 3) << 52 |
                (ulong)((uint)id3 >> 8 & 3) << 54 |
                (ulong)((uint)id4 >> 8 & 3) << 56 |
                (ulong)((uint)id5 >> 8 & 3) << 58 | FormatTag;
        }
        return unchecked((long)encoded);
    }

    /// <summary>Creates a texture value that assigns one paint ID to every face.</summary>
    /// <param name="paintId">The paint ID to assign, from 0 through 1023.</param>
    /// <returns>The packed six-face texture value.</returns>
    internal static long CreateUniform(int paintId)
    {
        long textureFull = 0;
        for (int i = 0; i < FaceCount; i++)
            textureFull = SetPaintId(textureFull, (BlockFace)i, paintId);
        return textureFull;
    }

    /// <summary>Replaces matching paint IDs across all six faces.</summary>
    /// <param name="textureFull">The packed six-face texture value.</param>
    /// <param name="sourceId">The paint ID to replace.</param>
    /// <param name="targetId">The replacement paint ID.</param>
    /// <returns>The updated packed texture value.</returns>
    internal static long ReplaceStoredPaints(long textureFull, int sourceId, int targetId)
    {
        for (int i = 0; i < FaceCount; i++)
            if (GetPaintId(textureFull, i) == sourceId)
                textureFull = SetPaintId(textureFull, (BlockFace)i, targetId);
        return textureFull;
    }

    /// <summary>Mirrors all face paint IDs for the requested block orientation.</summary>
    /// <param name="axis">The mirror axis.</param>
    /// <param name="shape">The block shape used to map mirrored faces.</param>
    /// <param name="sourceRotation">The source block rotation.</param>
    /// <param name="targetRotation">The target block rotation.</param>
    /// <param name="texture">The source face paint IDs.</param>
    /// <returns>The mirrored face paint IDs.</returns>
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

    // ####################################################################
    // Integrate extended IDs with chunk, item, and network access
    // ####################################################################

    static int GetHeldBlockPaintId(EntityPlayerLocal player)
        => GetPaintId(player.inventory.holdingItemItemValue.TextureFullArray[0], 0);

    /// <summary>Returns the full custom ID for a chunk face instead of the vanilla byte-sized index.</summary>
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

    /// <summary>Removes the UI's byte cast so held-item previews can display extended paint IDs.</summary>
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

    /// <summary>Reads the full face IDs from item data without passing through vanilla's byte-limited property accessor.</summary>
    [HarmonyPatch(typeof(ItemValue), "ReadData")]
    static class ItemValueReadPaintPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo getter = AccessTools.PropertyGetter(typeof(ItemValue), nameof(ItemValue.TextureFullArray));
            FieldInfo field = AccessTools.Field(typeof(ItemValue), "textureFullArray");
            MethodInfo read = AccessTools.Method(typeof(TextureFullArray), nameof(TextureFullArray.Read));
            MethodInfo fill = AccessTools.Method(typeof(TextureFullArray), nameof(TextureFullArray.Fill));
            int reads = 0, clears = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(getter)) continue;
                if (i == 0 || i + 5 >= code.Count || code[i - 1].opcode != OpCodes.Ldarg_0 ||
                    (code[i + 1].opcode != OpCodes.Stloc && code[i + 1].opcode != OpCodes.Stloc_S) ||
                    (code[i + 2].opcode != OpCodes.Ldloca && code[i + 2].opcode != OpCodes.Ldloca_S) ||
                    !Equals(code[i + 1].operand, code[i + 2].operand) ||
                    code[i + 1].labels.Count != 0 || code[i + 2].labels.Count != 0 ||
                    code[i + 1].blocks.Count != 0 || code[i + 2].blocks.Count != 0)
                    throw new InvalidOperationException("Unexpected item paint deserialization instructions.");
                if (code[i + 3].opcode == OpCodes.Ldarg_1 && code[i + 4].opcode == OpCodes.Ldc_I4_1 &&
                    code[i + 5].Calls(read)) reads++;
                else if (code[i + 3].opcode == OpCodes.Ldc_I4_0 && code[i + 4].opcode == OpCodes.Conv_I8 &&
                    code[i + 5].Calls(fill)) clears++;
                else throw new InvalidOperationException("Unexpected item paint deserialization operation.");
                code[i].opcode = OpCodes.Ldflda;
                code[i].operand = field;
                code[i + 1].opcode = code[i + 2].opcode = OpCodes.Nop;
                code[i + 1].operand = code[i + 2].operand = null;
            }
            if (reads != 1 || clears != 1)
                throw new InvalidOperationException("Expected one item paint read and one clear.");
            return code;
        }
    }

    /// <summary>Stores high face-ID bits separately while preserving the vanilla chunk texture value.</summary>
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

    /// <summary>Extracts the selected face's extended ID from the packed texture value.</summary>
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

    /// <summary>Builds a packed value containing the complete ID on all six faces.</summary>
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

    /// <summary>Encodes high paint-ID bits in unused channel values before the vanilla network package truncates the ID.</summary>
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

    /// <summary>Decodes extended IDs from incoming packages and forwards them through the normal server/client update path.</summary>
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

    /// <summary>Applies extended paint IDs to the client chunk without vanilla's byte-sized texture setter.</summary>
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
                Log.Error("[OcbCustomTextures] Specified texture channel \"{0}\" is out of range of the project channel count of \"1\".", _channel);
                return false;
            }
            __instance.m_World.ChunkCache.SetTextureFull(
                _bvRef, CreateUniform(_idx), _channel);
            return false;
        }
    }

    // ####################################################################
    // Preserve extended IDs in prefabs and editor operations
    // ####################################################################

    /// <summary>Mirrors prefab face IDs with the extended-aware mapping instead of vanilla's truncated copy.</summary>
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

    /// <summary>Returns full paint IDs when rendering or querying prefab chunk faces.</summary>
    [HarmonyPatch(typeof(Prefab.PrefabChunk), "GetBlockFaceTexture")]
    static class PrefabChunkGetBlockFaceTexturePatch
    {
        static bool Prefix(Prefab.PrefabChunk __instance, int _x, int _y,
            int _z, BlockFace _blockFace, int _channel, ref int __result)
        {
            if ((uint)_blockFace >= FaceCount || _channel != 0) return true;
            long textureFull = __instance.GetTextureFull(
                _x, _y, _z, _channel);
            __result = GetPaintId(textureFull, _blockFace);
            return false;
        }
    }

    /// <summary>Restores extended face IDs after prefab merging applies vanilla block-exchange texture values.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), "mergePrefab")]
    static class PrefabMergeTexturePatch
    {
        /// <summary>Records the block and original full-width face value needed to reconstruct a merged prefab texture.</summary>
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

        /// <summary>Collects merge snapshots and remembers whether vanilla should rebuild the prefab mesh afterward.</summary>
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
                        bool needsReconstruction = IsExtended(textureFull) ||
                            (Chunk.IgnorePaintTextures && textureFull != 0L);
                        for (int i = 0; i < mergeTextureIds.Length &&
                            !needsReconstruction; i++)
                            needsReconstruction =
                                mergeTextureIds[i] > byte.MaxValue;
                        if (!needsReconstruction) return;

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

    /// <summary>Replaces matching extended IDs in every eligible prefab face.</summary>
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

    /// <summary>Checks all six full-width face IDs when prefab tools query for a texture.</summary>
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

    /// <summary>Writes the selected paint's full ID to the held block or texture tool.</summary>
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

    /// <summary>Keeps the UI selection aligned with the full held paint ID, not its low byte.</summary>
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

    /// <summary>Replaces extended paint IDs throughout the selected dynamic prefab using sidecar-aware reads and writes.</summary>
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
            for (int x = min.x; x < max.x; x++)
                for (int z = min.z; z < max.z; z++)
                    for (int y = Math.Max(0, min.y); y < Math.Min(256, max.y); y++)
                    {
                        BlockValue block = world.GetBlock(x, y, z);
                        if (block.isair) continue;
                        long texture = GetStoredWorldTexture(world, x, y, z, _channel);
                        long replaced = ReplacePaintWithBaseFallback(texture,
                            block, _searchPaintId, _replacePaintId, _channel);
                        if (replaced != texture)
                            world.SetTexture(x, y, z, replaced, _channel);
                    }
            return false;
        }
    }

    /// <summary>Applies paint replacement to selected world blocks without truncating stored face IDs.</summary>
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
                        long texture = GetStoredWorldTexture(world, x, y, z, _channel);
                        long replaced = ReplacePaintWithBaseFallback(texture,
                            block, _searchPaintId, _replacePaintId, _channel);
                        if (replaced != texture)
                            world.SetTexture(x, y, z, replaced, _channel);
                    }
            return false;
        }
    }

    /// <summary>Replaces extended IDs in level-tool chunks and marks changed chunks and prefabs dirty.</summary>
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

                        long texture = GetRawTexture(chunk, _x, _y, _z);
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

    /// <summary>Routes prefab texture-stripping reads through sidecar storage so save-time processing retains high ID bits.</summary>
    [HarmonyPatch]
    static class PrefabStripTexturesPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            string[] actions = { "StripTextures", "StripInternalTextures" };
            var targets = new MethodBase[actions.Length];
            foreach (Type nested in typeof(PrefabEditModeManager).GetNestedTypes(
                BindingFlags.Public | BindingFlags.NonPublic))
                foreach (MethodInfo method in nested.GetMethods(BindingFlags.Instance |
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly))
                    for (int i = 0; i < actions.Length; i++)
                        if (method.Name.StartsWith("<" + actions[i] + ">b__", StringComparison.Ordinal))
                        {
                            if (targets[i] != null)
                                throw new InvalidOperationException("Multiple prefab paint stripping callbacks found for " + actions[i] + ".");
                            targets[i] = method;
                        }
            for (int i = 0; i < actions.Length; i++)
                if (targets[i] == null)
                    throw new InvalidOperationException("Prefab paint stripping callback not found for " + actions[i] + ".");
            return targets;
        }

        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var original = AccessTools.Method(typeof(Chunk), nameof(Chunk.GetTextureFull));
            var replacement = AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredChunkTexture));
            int matches = 0;
            foreach (CodeInstruction instruction in code)
            {
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) ||
                    !Equals(instruction.operand, original)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                matches++;
            }
            if (matches != 1)
                throw new InvalidOperationException("Expected one chunk texture read in each prefab paint stripping callback.");
            return code;
        }
    }

    // ####################################################################
    // Route texture reads through extended paint storage
    // ####################################################################

    static long GetStoredChunkTexture(Chunk chunk, int x, int y, int z, int channel)
        => channel == 0 ? GetRawTexture(chunk, x, y, z) : chunk.GetTextureFull(x, y, z, channel);

    static void ReplaceTextureRead(List<CodeInstruction> code, MethodInfo original,
        MethodInfo replacement, string operation, int expected = 1)
    {
        int matches = 0;
        foreach (CodeInstruction instruction in code)
        {
            if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) ||
                !Equals(instruction.operand, original)) continue;
            instruction.opcode = OpCodes.Call;
            instruction.operand = replacement;
            matches++;
        }
        if (matches != expected)
            throw new InvalidOperationException("Expected " + expected + " " + operation + " texture read(s).");
    }

    /// <summary>Preserves extended IDs while editor copy, storage, placement, and undo paths read world textures.</summary>
    [HarmonyPatch]
    static class EditorWorldTextureReadsPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            var methods = new[]
            {
                AccessTools.Method(typeof(Prefab), "copyFromWorld"),
                AccessTools.Method(typeof(BlockTools), "CopyIntoStorage"),
                AccessTools.Method(typeof(BlockToolSelection), "setBlock"),
                AccessTools.Method(typeof(BlockToolSelection), "addToUndo")
            };
            foreach (MethodInfo method in methods)
                if (method == null) throw new InvalidOperationException("Editor paint-read target not found.");
            return methods;
        }

        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(World), nameof(World.GetTextureFullArray)),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredWorldTextureArray)),
                "editor world");
            return code;
        }
    }

    /// <summary>Redirects block-copy and replacement iterators to reads that include the extended paint sidecar.</summary>
    [HarmonyPatch]
    static class ReplaceBlockTextureReadsPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo fireShot = AccessTools.Method(typeof(ItemActionReplaceBlock), "fireShotLater");
            var stateMachine = fireShot?.GetCustomAttribute<IteratorStateMachineAttribute>();
            MethodBase iterator = stateMachine == null ? null : AccessTools.Method(stateMachine.StateMachineType, "MoveNext");
            MethodBase replace = AccessTools.Method(typeof(ItemActionReplaceBlock), "replaceSingleBlock");
            MethodBase copy = AccessTools.Method(typeof(ItemActionTextureBlock), "CopyBlockFromWorld");
            if (iterator == null || replace == null || copy == null)
                throw new InvalidOperationException("Block copy or replacement paint-read target not found.");
            return new[] { iterator, replace, copy };
        }

        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(ChunkCluster), nameof(ChunkCluster.GetTextureFullArray),
                    new[] { typeof(Vector3i) }),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredClusterTextureArray)),
                "block copy or replacement");
            return code;
        }
    }

    /// <summary>Copies selected blocks using full texture values rather than vanilla's six-byte chunk field.</summary>
    [HarmonyPatch(typeof(BlockToolSelection), "CheckKeys")]
    static class SelectionCopyTextureReadPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(ChunkCluster), nameof(ChunkCluster.GetTextureFullArray),
                    new[] { typeof(BlockValueRef) }),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredBlockRefTextureArray)),
                "selection block copy");
            return code;
        }
    }

    /// <summary>Preserves custom face IDs across the texture reads used when damaged blocks are transformed.</summary>
    [HarmonyPatch(typeof(Block), "OnBlockDamaged")]
    static class BlockDamageTextureReadsPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(ChunkCluster), nameof(ChunkCluster.GetTextureFull),
                    new[] { typeof(BlockValueRef) }),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredBlockRefTexture)),
                "block damage", 2);
            return code;
        }
    }

    /// <summary>Retains extended paint when triggered block downgrades copy a block's stored texture.</summary>
    [HarmonyPatch(typeof(BlockTriggerDowngrade), "HandleDowngrade")]
    static class TriggerDowngradeTextureReadPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(ChunkCluster), nameof(ChunkCluster.GetTextureFull),
                    new[] { typeof(Vector3i) }),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredClusterTexture)),
                "triggered block downgrade");
            return code;
        }
    }

    /// <summary>Preserves sidecar-backed paint during cluster block replacement and undo operations.</summary>
    [HarmonyPatch(typeof(ChunkCluster), "SetBlock", new Type[]
    {
        typeof(Vector3i), typeof(bool), typeof(BlockValue), typeof(bool), typeof(sbyte),
        typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(int)
    })]
    static class ChunkClusterSetBlockTextureReadsPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(Chunk), nameof(Chunk.GetTextureFullArray)),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredChunkTextureArray)),
                "block change undo");
            ReplaceTextureRead(code,
                AccessTools.Method(typeof(Chunk), nameof(Chunk.GetTextureFull)),
                AccessTools.Method(typeof(ExtendedPaintIds), nameof(GetStoredChunkTexture)),
                "block removal");
            return code;
        }
    }

    static TextureFullArray GetStoredChunkTextureArray(Chunk chunk,
        int x, int y, int z, bool applyIgnore)
        => chunk.GetTextureFullArray(x, y, z, false);

    static TextureFullArray GetStoredClusterTextureArray(ChunkCluster cluster, Vector3i pos)
    {
        if (!Chunk.IgnorePaintTextures) return cluster.GetTextureFullArray(pos);
        Chunk chunk = (Chunk)cluster.GetChunkFromWorldPos(pos);
        return chunk != null ? chunk.GetTextureFullArray(World.toBlockXZ(pos.x),
            World.toBlockY(pos.y), World.toBlockXZ(pos.z), false) : TextureFullArray.Default;
    }

    static TextureFullArray GetStoredBlockRefTextureArray(ChunkCluster cluster, BlockValueRef block)
    {
        if (!Chunk.IgnorePaintTextures || block.Type != BlockValueRefType.Block)
            return cluster.GetTextureFullArray(block);
        return GetStoredClusterTextureArray(cluster, block.BlockPosition);
    }

    static long GetStoredClusterTexture(ChunkCluster cluster, Vector3i pos)
    {
        if (!Chunk.IgnorePaintTextures) return cluster.GetTextureFull(pos);
        return GetStoredClusterTextureArray(cluster, pos)[0];
    }

    static long GetStoredBlockRefTexture(ChunkCluster cluster, BlockValueRef block)
    {
        if (!Chunk.IgnorePaintTextures || block.Type != BlockValueRefType.Block)
            return cluster.GetTextureFull(block);
        return GetStoredClusterTexture(cluster, block.BlockPosition);
    }

    static TextureFullArray GetStoredWorldTextureArray(World world,
        int x, int y, int z)
    {
        if (!Chunk.IgnorePaintTextures) return world.GetTextureFullArray(x, y, z);
        return new TextureFullArray(GetStoredWorldTexture(world, x, y, z, 0));
    }

    static long GetStoredWorldTexture(World world, int x, int y, int z,
        int channel)
    {
        if (channel != 0) return world.GetTexture(x, y, z, channel);
        Chunk chunk = (Chunk)world.ChunkCache.GetChunkFromWorldPos(x, y, z);
        return chunk != null ? GetRawTexture(chunk, World.toBlockXZ(x),
            World.toBlockY(y), World.toBlockXZ(z)) : 0L;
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
