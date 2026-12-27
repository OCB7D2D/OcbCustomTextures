using System;
using System.Collections;
using System.IO;
using System.Runtime.ExceptionServices;
using UnityEngine;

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
                    Log.Error("[OcbCustomTextures] Grass helper failed for {0}: {1}", path, error);
                lastError = error;
            }
            yield return new WaitForSeconds(1);
        }
    }

    // What the atlases were last built with
    public static string cachedState;

    // Write one tile of the helper into the atlas being built
    public static void SetTile(Texture2D atlas, string file, int x, int y, bool normal)
    {
        Texture2D source = LoadTexture(file);
        try
        {
            if (source.width != GrassTextures.GrassTextureSize ||
                source.height != GrassTextures.GrassTextureSize)
                throw new InvalidOperationException("Grass helper texture must be 512x512: " + file);
            Color32[] pixels = source.GetPixels32();
            if (normal)
                for (int i = 0; i < pixels.Length; i++)
                {
                    byte r = pixels[i].r;
                    byte g = (byte)Linear2Gamma(pixels[i].g);
                    pixels[i] = new Color32(255, g, g, r);
                }
            atlas.SetPixels32(x, y, source.width, source.height, pixels);
        }
        finally
        {
            UnityEngine.Object.Destroy(source);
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

    // The atlases only exist on the GPU, so changed images are applied by
    // building them again with the helper tile on top
    public static void DynamicGrassPatcher(string path, int x, int y)
    {
        MeshDescription grass = MeshDescription.meshes[MeshDescription.MESH_GRASS];
        if (grass == null)
            throw new InvalidOperationException("Grass texture mesh is unavailable.");
        var atlas = grass.TexDiffuse as Texture2D;
        if (atlas == null || !GrassTextures.HasCustomAtlas(grass))
            throw new InvalidOperationException("Grass helper requires a world with custom grass textures.");
        if (x < 0 || (long)x * GrassTextures.GrassTileStride + GrassTextures.GrassTileInset +
            GrassTextures.GrassTextureSize > atlas.width)
            throw new ArgumentOutOfRangeException(nameof(x), x, "Grass helper tile is outside the atlas.");
        if (y < 0 || (long)y * GrassTextures.GrassTileStride + GrassTextures.GrassTileInset +
            GrassTextures.GrassTextureSize > atlas.height)
            throw new ArgumentOutOfRangeException(nameof(y), y, "Grass helper tile is outside the atlas.");

        string albedoFile = path + ".albedo.png", normalFile = path + ".normal.png", aostFile = path + ".aost.png";
        string state = string.Join("|", path, x, y, File.GetLastWriteTime(albedoFile).Ticks,
            File.GetLastWriteTime(normalFile).Ticks, File.GetLastWriteTime(aostFile).Ticks);
        // A rebuild takes seconds, so do not even start with a mistyped path
        foreach (string file in new[] { albedoFile, normalFile, aostFile })
            if (!File.Exists(file))
                throw new FileNotFoundException("Grass helper image not found: " + file, file);
        if (state == cachedState) return;

        int left = GrassTextures.GrassTileStride * x + GrassTextures.GrassTileInset;
        int bottom = GrassTextures.GrassTileStride * y + GrassTextures.GrassTileInset;
        Exception failure = null;
        // Stays set until `Stop`, so rebuilds by others keep the tile. A bad
        // file must not fail those, so the error is kept for the caller here.
        GrassTextures.HelperPatch = (albedo, normal, aost) =>
        {
            try
            {
                SetTile(albedo, albedoFile, left, bottom, false);
                SetTile(normal, normalFile, left, bottom, true);
                SetTile(aost, aostFile, left, bottom, false);
            }
            catch (Exception ex) { failure = ex; }
        };
        CustomTexturesCmd.NotifyAtlasChanged("grass");
        // A failed rebuild takes seconds too, so only retry it for changed images
        cachedState = state;
        GrassTextures.Rebuild();
        if (ReferenceEquals(grass.TexDiffuse, atlas))
            throw new InvalidOperationException("Grass helper could not rebuild the atlases.");
        // Rebuilding takes seconds, so only retry what can fix itself
        if (failure is IOException || failure is UnauthorizedAccessException) cachedState = null;
        // Let the caller report it
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        Log.Out("[OcbCustomTextures] Reloaded grass helper textures: {0}", path);
    }

    public static void Stop()
    {
        GrassTextures.HelperPatch = null;
        cachedState = null;
    }

    private static float Linear2Gamma(byte g)
    {
        return 255 * Mathf.Pow((g + 0.5f) / 255f, 1f / 2.2f);
    }


}
