using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

/// <summary>
/// Builds UI previews from banked block-paint texture arrays. The vanilla view
/// assumes consecutive slices live in one array and cannot decode custom normal
/// ranges, so previews need a compact, correctly remapped array.
/// </summary>
internal static class PaintTexturePreviews
{
    /// <summary>Maps one UI view's virtual paint slice to its currently bound preview array and local index.</summary>
    private sealed class Binding
    {
        internal int VirtualSlice;
        internal float Size;
        internal Texture Texture;
        internal int LocalSlice;
    }

    /// <summary>Compact four-slice arrays used when a tiled preview crosses a bank boundary or needs normal decoding.</summary>
    private sealed class BoundaryPreview
    {
        internal Texture2DArray Albedo;
        internal Texture2DArray Normal;
    }

    private static readonly Dictionary<XUiV_TextureBased, Binding> Bindings =
        new Dictionary<XUiV_TextureBased, Binding>();
    private static Dictionary<int, BoundaryPreview> Previews =
        new Dictionary<int, BoundaryPreview>();

    /// <summary>Binds texture-based UI previews to the correct bank and compact array for custom paint slices.</summary>
    [HarmonyPatch(typeof(XUiV_TextureBased), "updateData")]
    private static class UpdateTextureView
    {
        private static void Prefix(XUiV_TextureBased __instance)
        {
            if (!TryGetAtlas(out TextureAtlas atlas)) return;
            if (!ReferenceEquals(__instance.texture, atlas.diffuseTexture))
            {
                if (Bindings.TryGetValue(__instance, out Binding existing) &&
                    !ReferenceEquals(__instance.texture, existing.Texture))
                    Bindings.Remove(__instance);
                return;
            }
            Material material = __instance.Material;
            if (material == null || !material.HasProperty("_Index") ||
                !material.HasProperty("_Size") || !material.HasProperty("_BumpMap")) return;
            int slice = Mathf.RoundToInt(material.GetFloat("_Index"));
            float size = material.GetFloat("_Size");
            Bind(__instance, atlas, slice, size);
        }
    }

    /// <summary>Releases a view's preview binding when the game destroys its texture widget.</summary>
    [HarmonyPatch(typeof(XUiV_TextureBased), nameof(XUiV_TextureBased.Cleanup))]
    private static class CleanupTextureView
    {
        private static void Prefix(XUiV_TextureBased __instance) => Bindings.Remove(__instance);
    }

    /// <summary>Rebuilds active preview bindings after texture arrays are replaced during reload.</summary>
    [HarmonyPatch(typeof(MeshDescription), nameof(MeshDescription.ReloadTextureArrays))]
    private static class ReloadTextureArrays
    {
        private static void Postfix(MeshDescription __instance)
        {
            if (!TryGetAtlas(out TextureAtlas atlas) ||
                !ReferenceEquals(__instance, MeshDescription.meshes[MeshDescription.MESH_OPAQUE]) ||
                atlas.diffuseTexture != __instance.TexDiffuse || atlas.normalTexture != __instance.TexNormal ||
                atlas.specularTexture != __instance.TexSpecular) return;

            Dictionary<int, BoundaryPreview> previous = Previews;
            Previews = new Dictionary<int, BoundaryPreview>();
            try
            {
                foreach (var item in new List<KeyValuePair<XUiV_TextureBased, Binding>>(Bindings))
                {
                    XUiV_TextureBased view = item.Key;
                    Binding binding = item.Value;
                    if (!IsBound(view, binding)) continue;
                    Bind(view, atlas, binding.VirtualSlice, binding.Size);
                    view.ForceTextureUpdate();
                }
            }
            finally { DestroyPreviews(previous); }
        }
    }

    /// <summary>Destroys all preview arrays and view bindings when the current world is unloaded.</summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.SaveAndCleanupWorld))]
    private static class CleanupWorld
    {
        private static void Prefix()
        {
            Bindings.Clear();
            DestroyPreviews(Previews);
            Previews.Clear();
        }
    }

    private static bool TryGetAtlas(out TextureAtlas atlas)
    {
        atlas = null;
        if (!PaintTextures.Ready || PaintTextures.BankCount <= 1 ||
            MeshDescription.meshes == null || MeshDescription.meshes.Length <= MeshDescription.MESH_OPAQUE)
            return false;
        MeshDescription mesh = MeshDescription.meshes[MeshDescription.MESH_OPAQUE];
        if (mesh == null || !mesh.bTextureArray) return false;
        atlas = mesh.textureAtlas;
        return atlas != null;
    }

    private static bool IsBound(XUiV_TextureBased view, Binding binding)
    {
        return ReferenceEquals(view.texture, binding.Texture) && view.Material != null &&
            Mathf.RoundToInt(view.Material.GetFloat("_Index")) == binding.LocalSlice;
    }

    private static void Bind(XUiV_TextureBased view, TextureAtlas atlas, int slice, float size)
    {
        Texture2DArray albedo = PaintTextures.GetSlice(atlas, 0, slice, out int localSlice);
        Texture2DArray normal = PaintTextures.GetSlice(atlas, 1, slice, out int normalSlice);
        if (localSlice != normalSlice)
            throw new InvalidOperationException("Block paint preview texture banks have inconsistent slice indices.");

        // The game's tiled preview shader samples up to four consecutive slices.
        int last = (int)Math.Min((long)slice + (size > 1.01f ? 3 : 0), PaintTextures.SliceCount - 1L);
        if (slice / PaintTextures.BankSize != last / PaintTextures.BankSize)
        {
            if (!Previews.TryGetValue(slice, out BoundaryPreview preview))
            {
                preview = CreatePreview(albedo, normal);
                Previews.Add(slice, preview);
            }
            CopyPreview(atlas, slice, preview);
            albedo = preview.Albedo;
            normal = preview.Normal;
            localSlice = 0;
        }

        // The Texture setter may auto-unload the shared atlas.
        view.texture = albedo;
        view.Material.SetTexture("_BumpMap", normal);
        view.Material.SetFloat("_Index", localSlice);
        Bindings[view] = new Binding { VirtualSlice = slice, Size = size, Texture = albedo, LocalSlice = localSlice };
    }

    private static BoundaryPreview CreatePreview(Texture2DArray albedo, Texture2DArray normal)
    {
        var preview = new BoundaryPreview();
        try
        {
            preview.Albedo = CreateArray(albedo);
            preview.Normal = CreateArray(normal);
            return preview;
        }
        catch
        {
            if (preview.Albedo != null) UnityEngine.Object.Destroy(preview.Albedo);
            if (preview.Normal != null) UnityEngine.Object.Destroy(preview.Normal);
            throw;
        }
    }

    private static Texture2DArray CreateArray(Texture2DArray source)
    {
        var result = new Texture2DArray(source.width, source.height, 4,
            source.graphicsFormat, TextureCreationFlags.MipChain, source.mipmapCount);
        try
        {
            result.name = "extended_paint_preview";
            result.filterMode = source.filterMode;
            result.wrapModeU = source.wrapModeU;
            result.wrapModeV = source.wrapModeV;
            result.wrapModeW = source.wrapModeW;
            result.anisoLevel = source.anisoLevel;
            result.mipMapBias = source.mipMapBias;
            result.Apply(false, true);
            return result;
        }
        catch
        {
            UnityEngine.Object.Destroy(result);
            throw;
        }
    }

    private static void CopyPreview(TextureAtlas atlas, int first, BoundaryPreview preview)
    {
        using (new OcbTextureUtils.ResetQualitySettings())
        {
            for (int channel = 0; channel < 2; channel++)
            {
                Texture2DArray target = channel == 0 ? preview.Albedo : preview.Normal;
                for (int i = 0; i < 4; i++)
                {
                    int slice = (int)Math.Min((long)first + i, PaintTextures.SliceCount - 1L);
                    Texture2DArray source = PaintTextures.GetSlice(atlas, channel, slice, out int local);
                    for (int mip = 0; mip < target.mipmapCount; mip++)
                        Graphics.CopyTexture(source, local, mip, target, i, mip);
                }
            }
        }
    }

    internal static void Refresh(int first, int count)
    {
        BlockPlacementPreview.Refresh(first, count);
        if (!TryGetAtlas(out TextureAtlas atlas)) return;
        foreach (var item in Previews)
            if ((long)item.Key < (long)first + count && (long)item.Key + 4 > first)
                CopyPreview(atlas, item.Key, item.Value);
    }

    private static void DestroyPreviews(Dictionary<int, BoundaryPreview> previews)
    {
        foreach (BoundaryPreview preview in previews.Values)
        {
            if (preview.Albedo != null) UnityEngine.Object.Destroy(preview.Albedo);
            if (preview.Normal != null) UnityEngine.Object.Destroy(preview.Normal);
        }
    }
}
