using System;
using System.Collections;
using System.IO;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

// ####################################################################
// Haven't been tested rencently with A21, so use with caution
// ####################################################################

public class HelperGrassTextures
{
    public static IEnumerator StartGrassHelper(string path, int x, int y)
    {
        string lastError = null;
        while (true)
        {
            try
            {
                DynamicGrassPatcher(path, x, y);
                if (lastError != null)
                    Log.Out("[OcbCustomTextures] Grass helper resumed for {0}", path);
                lastError = null;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is InvalidOperationException ||
                ex is NotSupportedException || ex is UnityException)
            {
                string error = ex.GetType().FullName + ": " + ex.Message;
                if (!string.Equals(error, lastError, StringComparison.Ordinal))
                    Log.Error("[OcbCustomTextures] Grass helper failed for {0}; retrying: {1}", path, error);
                lastError = error;
            }
            yield return new WaitForSeconds(1);
        }
    }

    static System.DateTime mt1 = new System.DateTime();
    static System.DateTime mt2 = new System.DateTime();
    static System.DateTime mt3 = new System.DateTime();
    static string cachedPath = null;
    static int cachedX = int.MinValue;
    static int cachedY = int.MinValue;
    static Texture2D cachedAlbedoAtlas;
    static Texture2D cachedNormalAtlas;
    static Texture2D cachedSpecularAtlas;

    private static void ValidateGrassCopy(Texture2D atlas, Texture2D source,
        int x, int y, string channel)
    {
        if (atlas == null)
            throw new InvalidOperationException("Grass " + channel + " atlas is unavailable.");
        if (source == null || source.width != GrassTextures.GrassTextureSize ||
            source.height != GrassTextures.GrassTextureSize)
            throw new InvalidOperationException("Grass " + channel + " texture must be 512x512.");
        if (x < 0 || y < 0 || (long)x + source.width > atlas.width ||
            (long)y + source.height > atlas.height)
            throw new InvalidOperationException("Grass " + channel + " texture destination bounds are invalid.");
        if (!atlas.isReadable || !source.isReadable || source.mipmapCount > atlas.mipmapCount)
            throw new InvalidOperationException("Grass " + channel + " textures must be readable and have compatible mip levels.");
    }

    private static void CopyGrassTile(Texture2D atlas, Texture2D source, int x, int y)
    {
        bool compressed = atlas.format == TextureFormat.DXT1 || atlas.format == TextureFormat.DXT5;
        if (!compressed && atlas.format != TextureFormat.RGBA32 &&
            atlas.format != TextureFormat.ARGB32 && atlas.format != TextureFormat.RGB24)
            throw new NotSupportedException("Unsupported grass atlas format: " + atlas.format);

        CustomTexturesCmd.NotifyAtlasChanged("grass");
        using (new OcbTextureUtils.ResetQualitySettings())
        {
            for (int mip = 0; mip < source.mipmapCount; mip++)
            {
                int width = Math.Max(1, source.width >> mip);
                int height = Math.Max(1, source.height >> mip);
                int left = x >> mip, bottom = y >> mip;
                if (!compressed)
                {
                    atlas.SetPixels(left, bottom, width, height, source.GetPixels(mip), mip);
                    continue;
                }

                int atlasWidth = Math.Max(1, atlas.width >> mip);
                int atlasHeight = Math.Max(1, atlas.height >> mip);
                int blockLeft = left / 4 * 4, blockBottom = bottom / 4 * 4;
                int blockRight = Math.Min(atlasWidth, (left + width + 3) / 4 * 4);
                int blockTop = Math.Min(atlasHeight, (bottom + height + 3) / 4 * 4);
                int blockWidth = blockRight - blockLeft, blockHeight = blockTop - blockBottom;
                // Compress needs a 4x4 base level even for smaller destination mips.
                int patchWidth = blockWidth, patchHeight = blockHeight, patchMip = 0;
                while (patchWidth < 4 || patchHeight < 4)
                {
                    patchWidth *= 2;
                    patchHeight *= 2;
                    patchMip++;
                }
                bool linear = !GraphicsFormatUtility.IsSRGBFormat(atlas.graphicsFormat);
                var patch = new Texture2D(patchWidth, patchHeight,
                    atlas.format == TextureFormat.DXT1 ? TextureFormat.RGB24 : TextureFormat.RGBA32,
                    patchMip > 0, linear);
                try
                {
                    patch.SetPixels(atlas.GetPixels(blockLeft, blockBottom, blockWidth, blockHeight, mip), patchMip);
                    patch.SetPixels(left - blockLeft, bottom - blockBottom, width, height, source.GetPixels(mip), patchMip);
                    patch.Apply(false, false);
                    patch.Compress(true);
                    if (patch.graphicsFormat != atlas.graphicsFormat)
                        throw new NotSupportedException("Unable to encode grass atlas format " + atlas.graphicsFormat + ".");

                    // Region copies of compressed textures do not update the CPU copy.
                    NativeArray<byte> pixels = patch.GetPixelData<byte>(patchMip);
                    NativeArray<byte> destination = atlas.GetPixelData<byte>(mip);
                    int blockSize = atlas.format == TextureFormat.DXT1 ? 8 : 16;
                    int rowBytes = ((blockWidth + 3) / 4) * blockSize;
                    int atlasRowBytes = ((atlasWidth + 3) / 4) * blockSize;
                    for (int row = 0; row < (blockHeight + 3) / 4; row++)
                        NativeArray<byte>.Copy(pixels, row * rowBytes, destination,
                            (blockBottom / 4 + row) * atlasRowBytes + blockLeft / 4 * blockSize, rowBytes);
                    patch.Apply(false, true);
                    if (blockWidth == atlasWidth && blockHeight == atlasHeight)
                        Graphics.CopyTexture(patch, 0, patchMip, atlas, 0, mip);
                    else
                        Graphics.CopyTexture(patch, 0, patchMip, 0, 0, blockWidth, blockHeight,
                            atlas, 0, mip, blockLeft, blockBottom);
                }
                finally { UnityEngine.Object.Destroy(patch); }
            }
            if (!compressed) atlas.Apply(false, false);
        }
    }

    static public Texture2D LoadTexture(string path)
    {
        var data = File.ReadAllBytes(path);
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
        try
        {
            if (!tex.LoadImage(data))
                throw new InvalidDataException("Unable to decode grass helper texture: " + path);
            tex.Apply(true, false);
            return tex;
        }
        catch
        {
            UnityEngine.Object.Destroy(tex);
            throw;
        }
    }

    public static void DynamicGrassPatcher(string path, int x, int y)
    {

        MeshDescription grass = MeshDescription.meshes[MeshDescription.MESH_GRASS];
        if (grass == null)
            throw new InvalidOperationException("Grass texture mesh is unavailable.");

        var albedo_atlas = grass.TexDiffuse as Texture2D;
        var norm_atlas = grass.TexNormal as Texture2D;
        var spec_atlas = grass.TexSpecular as Texture2D;
        if (albedo_atlas == null || norm_atlas == null || spec_atlas == null)
            throw new InvalidOperationException("Grass texture atlases are unavailable.");
        if (x < 0 || (long)x * GrassTextures.GrassTileStride + GrassTextures.GrassTileInset +
            GrassTextures.GrassTextureSize > albedo_atlas.width)
            throw new ArgumentOutOfRangeException(nameof(x), x, "Grass helper tile is outside the atlas.");
        if (y < 0 || (long)y * GrassTextures.GrassTileStride + GrassTextures.GrassTileInset +
            GrassTextures.GrassTextureSize > albedo_atlas.height)
            throw new ArgumentOutOfRangeException(nameof(y), y, "Grass helper tile is outside the atlas.");

        System.DateTime nmt1 = File.GetLastWriteTime($"{path}.albedo.png");
        System.DateTime nmt2 = File.GetLastWriteTime($"{path}.normal.png");
        System.DateTime nmt3 = File.GetLastWriteTime($"{path}.aost.png");

        x = GrassTextures.GrassTileStride * x + GrassTextures.GrassTileInset;
        y = GrassTextures.GrassTileStride * y + GrassTextures.GrassTileInset;

        if (!string.Equals(cachedPath, path, StringComparison.Ordinal) || cachedX != x || cachedY != y)
        {
            cachedPath = path;
            cachedX = x;
            cachedY = y;
            mt1 = default(System.DateTime);
            mt2 = default(System.DateTime);
            mt3 = default(System.DateTime);
        }
        if (!ReferenceEquals(cachedAlbedoAtlas, albedo_atlas))
        {
            cachedAlbedoAtlas = albedo_atlas;
            mt1 = default(System.DateTime);
        }
        if (!ReferenceEquals(cachedNormalAtlas, norm_atlas))
        {
            cachedNormalAtlas = norm_atlas;
            mt2 = default(System.DateTime);
        }
        if (!ReferenceEquals(cachedSpecularAtlas, spec_atlas))
        {
            cachedSpecularAtlas = spec_atlas;
            mt3 = default(System.DateTime);
        }

        bool do1 = mt1 != nmt1;
        bool do2 = mt2 != nmt2;
        bool do3 = mt3 != nmt3;
        bool initial = mt1 == default(System.DateTime) && mt2 == default(System.DateTime) && mt3 == default(System.DateTime);
        bool all = initial;
        if (!do1 && !do2 && !do3 && !all) return;

        //DumpTexure2D(albedo_atlas, "Mods/OcbCustomTexturesPlants/org-grass-albedo-atlas.png");
        //DumpTexure2D(norm_atlas, "Mods/OcbCustomTexturesPlants/org-grass-norm-atlas.png");
        //DumpTexure2D(spec_atlas, "Mods/OcbCustomTexturesPlants/org-grass-spec-atlas.png");

        if (do1 || all)
        {
            var new_albedo = LoadTexture($"{path}.albedo.png");
            try
            {
                ValidateGrassCopy(albedo_atlas, new_albedo, x, y, "albedo");
                CopyGrassTile(albedo_atlas, new_albedo, x, y);
                grass.TexDiffuse = albedo_atlas;
                grass.textureAtlas.diffuseTexture = albedo_atlas;
                mt1 = nmt1;
                Log.Out("[OcbCustomTextures] Reloaded Albedo: {0}", path);
            }
            finally
            {
                UnityEngine.Object.Destroy(new_albedo);
            }
        }

        if (do2 || all)
        {
            var new_normal = LoadTexture($"{path}.normal.png");
            try
            {
                ValidateGrassCopy(norm_atlas, new_normal, x, y, "normal");
                // var t2n = grass.TexNormal as Texture2D;
                // DumpTexure2D(t2n, "Mods/OcbCustomTextures/org-grass-norm-atlas.png");
                // Texture2D norm_atlas = new Texture2D(8192, 8192, t2n.format, false);
                // var norm_rects = norm_atlas.PackTextures(normals.ToArray(), 0, 8192, false);

                new_normal.filterMode = FilterMode.Trilinear;

                var px = new_normal.GetPixels32();
                for (var i = 0; i < px.Length; i += 1)
                {
                    byte r = px[i].r;
                    byte g = px[i].g;
                    // Linear to gamma
                    // r = (byte)(255 * Mathf.Pow(r / 255f, 1f / 2.2f));
                    g = (byte)Linear2Gamma(g);
                    px[i].a = r;
                    px[i].g = g;
                    px[i].b = g;
                    px[i].r = 255;
                }
                new_normal.SetPixels32(px);
                new_normal.Apply();

                CopyGrassTile(norm_atlas, new_normal, x, y);
                grass.TexNormal = norm_atlas;
                grass.textureAtlas.normalTexture = norm_atlas;
                mt2 = nmt2;
                Log.Out("[OcbCustomTextures] Reloaded Normal: {0}", path);
            }
            finally
            {
                UnityEngine.Object.Destroy(new_normal);
            }
        }

        if (do3 || all)
        {
            var new_spec = LoadTexture($"{path}.aost.png");
            try
            {
                ValidateGrassCopy(spec_atlas, new_spec, x, y, "specular");
                // var t2s = grass.TexSpecular as Texture2D;
                // DumpTexure2D(t2s, "Mods/OcbCustomTextures/org-grass-spec-atlas.png");
                // Texture2D spec_atlas = new Texture2D(8192, 8192, t2s.format, false);
                // var spec_rects = spec_atlas.PackTextures(speculars.ToArray(), 0, 8192, false);

                new_spec.filterMode = FilterMode.Trilinear;

                var px = new_spec.GetPixels32();
                for (var i = 0; i < px.Length; i += 1)
                {
                    //px[i].r = (byte)Gamma2Linear(px[i].r);
                    //px[i].b = (byte)Gamma2Linear(px[i].b);
                }
                new_spec.SetPixels32(px);
                new_spec.Apply();

                CopyGrassTile(spec_atlas, new_spec, x, y);
                grass.TexSpecular = spec_atlas;
                grass.textureAtlas.specularTexture = spec_atlas;
                mt3 = nmt3;
                Log.Out("[OcbCustomTextures] Reloaded Specular: {0}", path);
            }
            finally
            {
                UnityEngine.Object.Destroy(new_spec);
            }
        }


        // grass.ReloadTextureArrays(false);

        grass.material.SetTexture("_Albedo", grass.textureAtlas.diffuseTexture);
        grass.material.SetTexture("_Normal", grass.textureAtlas.normalTexture);
        grass.material.SetTexture("_Gloss_AO_SSS", grass.textureAtlas.specularTexture);

        // DumpTexure2D(albedo_atlas, "Mods/OcbCustomTexturesPlants/patched-grass-albedo-atlas.png");
        // DumpTexure2D(norm_atlas, "Mods/OcbCustomTexturesPlants/patched-grass-norm-atlas.png");
        // DumpTexure2D(spec_atlas, "Mods/OcbCustomTexturesPlants/patched-grass-spec-atlas.png");

    }

    private static float Linear2Gamma(byte g)
    {
        return 255 * Mathf.Pow((g + 0.5f) / 255f, 1f / 2.2f);
    }

    private static float Gamma2Linear(byte g)
    {
        return 255 * Mathf.Pow((g + 0.5f) / 255f, 2.2f);
    }

}
