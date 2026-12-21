using System;
using System.IO;
using UnityEngine;

// ####################################################################
// Helper class for loading textures from disk/asset-bundles
// ####################################################################

public class TextureAssetUrl
{

    // ####################################################################
    // ####################################################################

    public DataLoader.DataPathIdentifier Path;
    public string[] Assets;

    // ####################################################################
    // ####################################################################

    public TextureAssetUrl(string url)
    {
        Path = DataLoader.ParseDataPathIdentifier(url);

        if (Path.IsBundle)
        {
            // Try to load the (cached) asset bundle resource (once)
            AssetBundleManager.Instance.LoadAssetBundle(Path.BundlePath);
        }
        // Support different face textures
        Assets = Path.AssetName.Split(',');
    }

    // ####################################################################
    // ####################################################################

    public Texture2D LoadTexture2D() => LoadTexture2D(false, 0);

    public Texture2D LoadTexture2D(bool linear) => LoadTexture2D(linear, 0);

    public Texture2D LoadTexture2D(bool linear, int index)
    {
        if (Path.IsBundle)
        {
            return OcbTextureUtils.LoadTexture(
                Path, out int _) as Texture2D;
        }
        else
        {
            // Load texture from image file directly
            // Not recommended at all to do it this way!
            // May or may not work, so beware!
            if (index < 0 || index >= Assets.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            var data = File.ReadAllBytes(Assets[index]);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear);
            try
            {
                if (!tex.LoadImage(data))
                    throw new InvalidDataException(
                        $"Unable to decode texture image '{Assets[index]}'.");
                return tex;
            }
            catch
            {
                UnityEngine.Object.Destroy(tex);
                throw;
            }
        }
    }

    // ####################################################################
    // ####################################################################

    public void CopyTo(Texture2D dst, int x, int y)
    {
        var texture = LoadTexture2D();
        if (texture == null)
            throw new InvalidOperationException(
                $"Unable to load source texture '{Assets[0]}'.");
        try
        {
            dst.SetPixels(x, y,
                texture.width,
                texture.height,
                texture.GetPixels(0));
        }
        finally
        {
            if (!Path.IsBundle)
                UnityEngine.Object.Destroy(texture);
        }
    }

    // ####################################################################
    // ####################################################################

}
