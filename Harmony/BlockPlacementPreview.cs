using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

/// <summary>
/// Supplies bank-aware texture arrays to block-placement previews. Vanilla
/// preview meshes address one array directly, which fails for higher paint
/// banks and range-remapped normals.
/// </summary>
internal static class BlockPlacementPreview
{
    /// <summary>Stores compact channel arrays and source-slice mappings for one placement preview owner.</summary>
    private sealed class PreviewAtlas
    {
        internal TextureAtlas Atlas;
        internal int[] Slices;
        internal Texture2DArray[] Textures;
        internal Texture2DArray[][] Sources;
        internal int[][] LocalSlices;
    }

    /// <summary>Scopes the active owner and generated atlas while vanilla constructs a placement preview mesh.</summary>
    private sealed class PreviewContext
    {
        internal RenderDisplacedCube Owner;
        internal PreviewAtlas Atlas;
    }

    private static readonly Dictionary<RenderDisplacedCube, PreviewAtlas> Atlases =
        new Dictionary<RenderDisplacedCube, PreviewAtlas>();
    private static readonly HashSet<RenderDisplacedCube> DirectPreviews =
        new HashSet<RenderDisplacedCube>();
    [ThreadStatic] private static PreviewContext current;

    private static bool UsesTextureArray(string name, string suffix)
    {
        return name.EndsWith(suffix) ||
            (suffix == "_TA" && PaintShader.IsActiveShader(name));
    }

    /// <summary>Routes placement preview creation through bank-aware texture setup and recognizes the custom shader.</summary>
    [HarmonyPatch(typeof(RenderDisplacedCube), "update0")]
    private static class UpdatePreview
    {
        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var original = AccessTools.Method(typeof(string), nameof(string.EndsWith),
                new[] { typeof(string) });
            var replacement = AccessTools.Method(typeof(BlockPlacementPreview),
                nameof(UsesTextureArray));
            var createMesh = AccessTools.Method(typeof(ItemClassBlock), nameof(ItemClassBlock.CreateMesh));
            var createPreview = AccessTools.Method(typeof(BlockPlacementPreview), nameof(CreatePreview));
            int checks = 0, creations = 0;
            for (int i = 1; i < code.Count; i++)
            {
                if (code[i].Calls(original) && code[i - 1].opcode == OpCodes.Ldstr &&
                    Equals(code[i - 1].operand, "_TA"))
                {
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = replacement;
                    checks++;
                }
                else if (code[i].Calls(createMesh))
                {
                    var owner = new CodeInstruction(OpCodes.Ldarg_0);
                    owner.labels.AddRange(code[i].labels);
                    owner.blocks.AddRange(code[i].blocks);
                    code[i].labels.Clear();
                    code[i].blocks.Clear();
                    code.Insert(i++, owner);
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = createPreview;
                    creations++;
                }
            }
            if (checks != 1 || creations != 1)
                throw new InvalidOperationException(
                    "Expected one texture-array shader check and one mesh creation in the block placement preview.");
            return code;
        }
    }

    private static Transform CreatePreview(GameObject go, World world, BlockValue block,
        Vector3[] vertices, Vector3 position, Transform parent, BlockShape.MeshPurpose purpose,
        TextureFullArray texture, RenderDisplacedCube owner)
    {
        PreviewContext previous = current;
        var context = new PreviewContext { Owner = owner };
        DirectPreviews.Remove(owner);
        current = context;
        try
        {
            Transform result = ItemClassBlock.CreateMesh(go, world, block, vertices,
                position, parent, purpose, texture);
            if (context.Atlas != null)
            {
                Renderer renderer = result != null ? result.GetComponent<Renderer>() : null;
                if (renderer == null)
                    throw new InvalidOperationException("The block placement preview has no renderer.");
                Material material = renderer.material;
                material.SetTexture("_MainTex", context.Atlas.Textures[0]);
                material.SetTexture("_BumpMap", context.Atlas.Textures[1]);
                material.SetTexture("_MetallicGlossMap", context.Atlas.Textures[2]);
            }
            return result;
        }
        finally { current = previous; }
    }

    /// <summary>Collects virtual paint slices from preview vertices and remaps them to a compact atlas when needed.</summary>
    [HarmonyPatch(typeof(VoxelMesh), nameof(VoxelMesh.CopyToMesh))]
    private static class CopyPreviewMesh
    {
        private static void Prefix(VoxelMesh __instance)
        {
            if (current == null || __instance.meshIndex != MeshDescription.MESH_OPAQUE ||
                !PaintTextures.Ready) return;
            MeshDescription mesh = MeshDescription.meshes[MeshDescription.MESH_OPAQUE];
            if (mesh?.material == null || mesh.material.shader == null ||
                !PaintShader.IsActiveShader(mesh.material.shader.name)) return;

            PaintNormalRanges ranges = PaintNormalRanges.Get(mesh.textureAtlas.normalTexture);
            var slices = new List<int>();
            var indices = new Dictionary<int, int>();
            bool needsAtlas = false;
            for (int i = 0; i < __instance.m_ColorVertices.Count; i++)
            {
                int slice = Mathf.RoundToInt(__instance.m_ColorVertices[i].g);
                if (slice < 0 || slice >= PaintTextures.SliceCount)
                    throw new InvalidOperationException("Invalid block placement preview texture slice: " + slice);
                if (!indices.ContainsKey(slice))
                {
                    indices.Add(slice, slices.Count);
                    slices.Add(slice);
                }
                needsAtlas |= slice >= PaintTextures.BankSize ||
                    ranges != null && !ranges.Get(slice).Equals(PaintNormalRanges.Identity);
            }
            if (!needsAtlas)
            {
                DirectPreviews.Add(current.Owner);
                return;
            }
            if (slices.Count > SystemInfo.maxTextureArraySlices)
                throw new InvalidOperationException("The block placement preview exceeds the texture array slice limit.");

            PreviewAtlas atlas = GetPreviewAtlas(current.Owner, mesh.textureAtlas, slices);
            for (int i = 0; i < __instance.m_ColorVertices.Count; i++)
            {
                Color color = __instance.m_ColorVertices[i];
                color.g = indices[Mathf.RoundToInt(color.g)];
                __instance.m_ColorVertices[i] = color;
            }
            current.Atlas = atlas;
        }
    }

    private static PreviewAtlas GetPreviewAtlas(RenderDisplacedCube owner,
        TextureAtlas atlas, List<int> slices)
    {
        Atlases.TryGetValue(owner, out PreviewAtlas previous);
        if (previous != null && Matches(previous, atlas, slices)) return previous;
        var result = new PreviewAtlas
        {
            Atlas = atlas,
            Slices = slices.ToArray(),
            Textures = new Texture2DArray[3],
            Sources = new Texture2DArray[3][],
            LocalSlices = new int[3][]
        };
        try
        {
            for (int channel = 0; channel < result.Textures.Length; channel++)
            {
                result.Sources[channel] = new Texture2DArray[slices.Count];
                result.LocalSlices[channel] = new int[slices.Count];
                for (int i = 0; i < slices.Count; i++)
                    result.Sources[channel][i] = PaintTextures.GetSlice(atlas, channel, slices[i], out result.LocalSlices[channel][i]);
                Texture2DArray source = result.Sources[channel][0];
                var target = new Texture2DArray(source.width, source.height, slices.Count,
                    source.graphicsFormat, TextureCreationFlags.MipChain, source.mipmapCount);
                result.Textures[channel] = target;
                target.name = "block_placement_preview";
                target.filterMode = source.filterMode;
                target.wrapModeU = source.wrapModeU;
                target.wrapModeV = source.wrapModeV;
                target.wrapModeW = source.wrapModeW;
                target.anisoLevel = source.anisoLevel;
                target.mipMapBias = source.mipMapBias;
                target.Apply(false, true);
            }
            CopySlices(result, 0, PaintTextures.SliceCount);
        }
        catch
        {
            Destroy(result);
            throw;
        }
        Atlases[owner] = result;
        Destroy(previous);
        return result;
    }

    private static bool Matches(PreviewAtlas preview, TextureAtlas atlas, IList<int> slices)
    {
        if (!ReferenceEquals(preview.Atlas, atlas) || preview.Slices.Length != slices.Count) return false;
        for (int i = 0; i < slices.Count; i++)
        {
            if (preview.Slices[i] != slices[i] || slices[i] < 0 ||
                slices[i] >= PaintTextures.SliceCount) return false;
            for (int channel = 0; channel < preview.Textures.Length; channel++)
            {
                Texture2DArray source = PaintTextures.GetSlice(atlas, channel, slices[i], out int localSlice);
                if (source == null || !ReferenceEquals(preview.Sources[channel][i], source) ||
                    preview.LocalSlices[channel][i] != localSlice) return false;
            }
        }
        return true;
    }

    private static void CopySlices(PreviewAtlas preview, int first, int count)
    {
        using (new OcbTextureUtils.ResetQualitySettings())
        {
            for (int i = 0; i < preview.Slices.Length; i++)
            {
                int slice = preview.Slices[i];
                if (slice < first || (long)slice >= (long)first + count) continue;
                for (int channel = 0; channel < preview.Textures.Length; channel++)
                {
                    Texture2DArray source = preview.Sources[channel][i];
                    int local = preview.LocalSlices[channel][i];
                    PaintNormalRanges ranges = channel == 1 ? PaintNormalRanges.Get(preview.Atlas.normalTexture) : null;
                    Vector4 range = ranges != null ? ranges.Get(slice) : PaintNormalRanges.Identity;
                    Texture2D converted = null;
                    try
                    {
                        if (!range.Equals(PaintNormalRanges.Identity))
                            converted = PaintNormalBC5.ConvertRangeSlice(source, local, range);
                        for (int mip = 0; mip < preview.Textures[channel].mipmapCount; mip++)
                            Graphics.CopyTexture(converted != null ? (Texture)converted : source,
                                converted != null ? 0 : local, mip, preview.Textures[channel], i, mip);
                    }
                    finally { if (converted != null) UnityEngine.Object.Destroy(converted); }
                }
            }
        }
    }

    internal static void Refresh(int first, int count)
    {
        if (!PaintTextures.Ready) return;
        foreach (RenderDisplacedCube owner in DirectPreviews) owner.DestroyPreview();
        DirectPreviews.Clear();
        MeshDescription[] meshes = MeshDescription.meshes;
        MeshDescription mesh = meshes != null && meshes.Length > MeshDescription.MESH_OPAQUE
            ? meshes[MeshDescription.MESH_OPAQUE] : null;
        foreach (var item in new List<KeyValuePair<RenderDisplacedCube, PreviewAtlas>>(Atlases))
        {
            PreviewAtlas atlas = item.Value;
            if (mesh == null || !Matches(atlas, mesh.textureAtlas, atlas.Slices))
            {
                if (atlas.Textures != null && item.Key.previewMaterial != null &&
                    ReferenceEquals(item.Key.previewMaterial.GetTexture("_MainTex"), atlas.Textures[0]))
                    item.Key.DestroyPreview();
                Atlases.Remove(item.Key);
                Destroy(atlas);
                continue;
            }
            CopySlices(atlas, first, count);
        }
    }

    private static void Destroy(PreviewAtlas atlas)
    {
        if (atlas == null) return;
        if (atlas.Textures != null)
            foreach (Texture2DArray texture in atlas.Textures)
                if (texture != null) UnityEngine.Object.Destroy(texture);
        atlas.Textures = null;
    }

    /// <summary>Releases the texture arrays owned by a placement preview when that preview is destroyed.</summary>
    [HarmonyPatch(typeof(RenderDisplacedCube), nameof(RenderDisplacedCube.Cleanup))]
    private static class CleanupPreview
    {
        private static void Postfix(RenderDisplacedCube __instance)
        {
            DirectPreviews.Remove(__instance);
            if (!Atlases.TryGetValue(__instance, out PreviewAtlas atlas)) return;
            Atlases.Remove(__instance);
            Destroy(atlas);
        }
    }

    /// <summary>Releases every cached placement-preview array before world teardown.</summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.SaveAndCleanupWorld))]
    private static class CleanupWorld
    {
        private static void Prefix()
        {
            DirectPreviews.Clear();
            foreach (PreviewAtlas atlas in Atlases.Values) Destroy(atlas);
            Atlases.Clear();
        }
    }
}
