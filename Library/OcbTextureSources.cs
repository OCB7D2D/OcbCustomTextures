/* MIT License

Copyright (c) 2022-2023 OCB7D2D

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using System;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;

// Loading block paint textures from bundles, images and colors
public static partial class OcbTextureUtils
{
    public static readonly System.Collections.Generic.HashSet<string> LoadedBundles
        = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static void LoadBundleOnce(string bundle)
    {
        if (string.IsNullOrEmpty(bundle) || LoadedBundles.Contains(bundle)) return;
        AssetBundleManager.Instance.LoadAssetBundle(bundle);
        LoadedBundles.Add(bundle);
    }

    public static void ResetBundleCache()
    {
        LoadedBundles.Clear();
    }


    // ####################################################################
    // ####################################################################

    public static Texture LoadTexture(string bundle, string asset, out int idx)
        => LoadTexture(bundle, asset, false, out idx);

    public static Texture LoadTexture(string bundle, string asset, bool linear, out int idx)
    {
        idx = 0; // Unity APIs will accept zero
        string re_rgba = @"^[0-9.:]+$";
        if (asset.EndsWith("]"))
        {
            var start = asset.LastIndexOf("[");
            if (start != -1)
            {
                if (!int.TryParse(asset.Substring(start + 1, asset.Length - start - 2),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out idx) || idx < 0)
                    throw new ArgumentException("Invalid texture array slice index: " + asset);
                AssetBundleManager.Instance.LoadAssetBundle(bundle);
                return AssetBundleManager.Instance.Get<Texture>(
                    bundle, asset.Substring(0, start));
            }
            else
            {
                throw new Exception("Missing `[` to match ending `]`");
            }
        }
        else if (!string.IsNullOrWhiteSpace(bundle))
        {
            AssetBundleManager.Instance.LoadAssetBundle(bundle);
            return AssetBundleManager.Instance.Get<Texture>(bundle, asset);
        }
        // Experimental feature to create uniform textures
        else if (Regex.Match(asset, re_rgba).Success)
        {
            var parts = asset.Split(new char[] { ':' });
            if (parts.Length >= 5 && parts.Length <= 6)
            {
                const int MaxOnDemandPixels = 16 * 1024 * 1024;
                if (!int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height) ||
                    width < 1 || height < 1 || width > SystemInfo.maxTextureSize || height > SystemInfo.maxTextureSize ||
                    (long)width * height > MaxOnDemandPixels)
                {
                    Log.Error("[OcbCustomTextures] Invalid on-demand texture dimensions: {0}", asset);
                    return null;
                }
                bool rgba = parts.Length == 6;
                float alpha = 1f;
                if (!float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float red) ||
                    !float.TryParse(parts[3], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float green) ||
                    !float.TryParse(parts[4], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float blue) ||
                    (rgba && (!float.TryParse(parts[5], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out alpha))) ||
                    float.IsNaN(red) || float.IsInfinity(red) || float.IsNaN(green) ||
                    float.IsInfinity(green) || float.IsNaN(blue) || float.IsInfinity(blue) ||
                    (rgba && (float.IsNaN(alpha) || float.IsInfinity(alpha))))
                {
                    Log.Error("[OcbCustomTextures] Invalid on-demand texture color: {0}", asset);
                    return null;
                }
                Color color = new Color(red, green, blue, rgba ? alpha : 1);
                var tex = new Texture2D(width, height, rgba ?
                    TextureFormat.RGBA32 : TextureFormat.RGB24, true, linear);
                try
                {
                    var pixels = tex.GetPixels();
                    for (int i = 0; i < pixels.Length; i += 1)
                        pixels[i] = color;
                    tex.SetPixels(pixels);
                    tex.Apply(true, false);
                    tex.Compress(true);
                    tex.Apply(false, false);
                    return tex;
                }
                catch
                {
                    UnityEngine.Object.Destroy(tex);
                    throw;
                }
            }
            else
            {
                Log.Error("[OcbCustomTextures] Invalid on-demand texture {0}", asset);
            }
        }
        else
        {
            Log.Error("[OcbCustomTextures] Can't load texture from disk {0}", asset);
        }
        return null;
    }

    public static Texture LoadTexture(DataLoader.DataPathIdentifier path, out int idx)
        => LoadTexture(path.BundlePath, path.AssetName, out idx);

    /// <summary>Loads one indexed asset from a bundle or standalone texture source.</summary>
    /// <param name="source">The bundle or standalone source.</param>
    /// <param name="index">The asset's zero-based index.</param>
    /// <param name="linear">Whether standalone texture data should be loaded as linear.</param>
    /// <param name="idx">Receives the texture-array slice when applicable.</param>
    /// <returns>The loaded texture.</returns>
    public static Texture LoadTextureSource(TextureAssetUrl source, int index,
        bool linear, out int idx)
    {
        if (source == null)
            throw new ArgumentNullException(nameof(source));
        if (index < 0 || index >= source.Assets.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (source.Path.IsBundle)
            return LoadTexture(source.Path.BundlePath, source.Assets[index], out idx);
        idx = 0;
        string asset = source.Assets[index];
        if (Regex.Match(asset, @"^[0-9.:]+$").Success)
            return LoadTexture(string.Empty, asset, linear, out idx);
        return source.LoadTexture2D(linear, index);
    }

    // ####################################################################
    // ####################################################################

    public static void PatchTexture(
        CommandBuffer cmds, Texture2DArray dst,
        int dstidx, string bundle, string asset)
    {
        var tex = LoadTexture(bundle, asset, out int srcidx);
        PatchTexture(cmds, dst, dstidx, tex, srcidx);
    }

    public static void PatchTexture(
        CommandBuffer cmds, Texture2DArray dst,
        int dstidx, DataLoader.DataPathIdentifier path)
    {
        var tex = LoadTexture(path, out int srcidx);
        PatchTexture(cmds, dst, dstidx, tex, srcidx);
    }

    public static void PatchMicroSplatNormal(
        CommandBuffer cmds, Texture2DArray dst,
        int dstidx, DataLoader.DataPathIdentifier path,
        bool convert = false)
    {
        var gpu = LoadTexture(path, out int srcidx);
        if (convert)
        {
            Texture2D tex = TextureFromGPU(gpu, srcidx, true);
            if (tex == null)
                throw new InvalidOperationException("Unable to read back the MicroSplat normal texture.");
            try
            {
                for (var m = 0; m < tex.mipmapCount; m++)
                {
                    var pixels = tex.GetPixels(m);
                    for (var i = 0; i < pixels.Length; i++)
                        (pixels[i].g, pixels[i].a) =
                            (pixels[i].a, pixels[i].g);
                    tex.SetPixels(pixels, m);
                }
                tex.Compress(true);
                tex.Apply(false, false);
                PatchTexture(cmds, dst, dstidx, tex, 0);
            }
            finally { UnityEngine.Object.Destroy(tex); }
        }
        else
        {
            // Just copy from one array slot to another
            PatchTexture(cmds, dst, dstidx, gpu, srcidx);
        }
    }

    // ####################################################################
    // ####################################################################

}
