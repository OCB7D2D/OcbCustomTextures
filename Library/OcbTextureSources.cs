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
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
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
            string problem = ParseOnDemandTexture(asset, out int width, out int height, out Color color, out bool rgba);
            if (problem != null)
            {
                Log.Error("[OcbCustomTextures] Invalid on-demand texture {0}: {1}", asset, problem);
                return null;
            }
            var tex = new Texture2D(width, height, rgba ?
                TextureFormat.RGBA32 : TextureFormat.RGB24, true, linear);
            try
            {
                var pixels = tex.GetPixels();
                for (int i = 0; i < pixels.Length; i += 1)
                    pixels[i] = color;
                tex.SetPixels(pixels);
                tex.Apply(true, false);
                UploadSource(tex, true);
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
            Log.Error("[OcbCustomTextures] Can't load texture from disk {0}", asset);
        }
        return null;
    }

    /// <summary>Parses a uniform texture written as `width:height:red:green:blue[:alpha]`.</summary>
    /// <returns>What is wrong with it, or null if it is valid.</returns>
    public static string ParseOnDemandTexture(string asset, out int width, out int height, out Color color, out bool rgba)
    {
        const int MaxOnDemandPixels = 16 * 1024 * 1024;
        width = height = 0;
        color = Color.white;
        string[] parts = asset.Split(':');
        rgba = parts.Length == 6;
        if (parts.Length < 5 || parts.Length > 6)
            return "a color must be written as width:height:red:green:blue, optionally followed by :alpha.";
        if (!int.TryParse(parts[0], out width) || !int.TryParse(parts[1], out height) ||
            width < 1 || height < 1 || width > SystemInfo.maxTextureSize || height > SystemInfo.maxTextureSize ||
            (long)width * height > MaxOnDemandPixels)
            return "its width or height is invalid.";
        for (int i = 2; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float value) ||
                float.IsNaN(value) || float.IsInfinity(value))
                return "its color is invalid.";
            color[i - 2] = value;
        }
        return null;
    }

    public static Texture LoadTexture(DataLoader.DataPathIdentifier path, out int idx)
        => LoadTexture(path.BundlePath, path.AssetName, out idx);

    /// <summary>Loads one indexed asset from a bundle or standalone texture source, without cutting it into tiles.</summary>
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
        {
            Texture texture = LoadTexture(source.Path.BundlePath, source.Assets[index], out idx);
            if (source.Columns > 0 && texture is Texture2DArray) idx = index;
            return texture;
        }
        idx = 0;
        string asset = source.Assets[index];
        if (Regex.Match(asset, @"^[0-9.:]+$").Success)
            return LoadTexture(string.Empty, asset, linear, out idx);
        return source.LoadTexture2D(linear, index, false);
    }

    /// <summary>Loads the texture of one tile, and cuts it out of an image that covers the whole paint.</summary>
    /// <param name="destination">The array the tile is for, which sets the size of cut tiles.</param>
    /// <param name="owned">Receives all created textures. Destroy them once they were copied.</param>
    public static Texture LoadTile(TextureAssetUrl source, int index, bool linear,
        Texture2DArray destination, List<Texture> owned, out int idx)
    {
        idx = 0;
        if (source.LoadedOwner != owned || source.Loaded == null)
        {
            source.LoadedOwner = owned;
            source.Loaded = new Texture[source.Assets.Length];
        }
        if (source.Loaded[index] != null) return source.Loaded[index];
        Texture texture = LoadTextureSource(source, index, linear, out idx);
        if (texture == null) return null;
        if (source.Columns > 0 && texture is Texture2D image)
        {
            try
            {
                string problem = source.Path.IsBundle ? null : FindGridProblem(image, source.Columns, source.Rows);
                if (problem != null) throw new InvalidOperationException(problem);
                CutTiles(image, source.Columns, source.Rows, destination, source.Loaded, owned);
            }
            finally { if (!source.Path.IsBundle) UnityEngine.Object.Destroy(image); }
            return source.Loaded[index];
        }
        if (source.Path.IsBundle) return texture;
        owned.Add(texture);
        return source.Loaded[index] = texture;
    }

    // Images can be scaled, but their tiles have to be about square
    public static string FindGridProblem(Texture2D image, int columns, int rows)
    {
        float aspect = (float)image.width * rows / (image.height * columns);
        return aspect > 0.99f && aspect < 1.01f ? null : string.Format(
            "it is {0}x{1}, which can't be cut into {2}x{3} square tiles.", image.width, image.height, columns, rows);
    }

    /// <summary>Cuts an image into tiles with the size of the destination, starting at the top left, row by row.</summary>
    public static void CutTiles(Texture2D image, int columns, int rows,
        Texture2DArray destination, Texture[] tiles, List<Texture> owned)
    {
        TextureFormat format = image.format;
        int size = destination.width, mips = destination.mipmapCount;
        int offset = GetMipMapOffset(image.width / columns, image.height / rows, destination);
        // Keep compressed images as they are, if a mip has the right size
        bool copy = (format == TextureFormat.DXT1 || format == TextureFormat.DXT5 || format == TextureFormat.BC5) &&
            image.width == (size << offset) * columns && image.height == (destination.height << offset) * rows;
        bool srgb = GraphicsFormatUtility.IsSRGBFormat(image.graphicsFormat);
        GraphicsFormat uncompressed = srgb ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
        Color32[] averages = copy ? ReadAverages(image, columns, rows, uncompressed) : null;
        RenderTexture active = RenderTexture.active;
        try
        {
            for (int i = 0; i < tiles.Length; i++)
            {
                // Textures start at the bottom
                int x = i % columns, y = rows - 1 - i / columns;
                var tile = new Texture2D(size, destination.height, copy ? image.graphicsFormat : uncompressed, mips,
                    TextureCreationFlags.MipChain | TextureCreationFlags.IgnoreMipmapLimit);
                owned.Add(tile);
                tile.name = image.name;
                tile.wrapMode = image.wrapMode;
                tile.Apply(false, true);
                if (copy)
                {
                    for (int mip = 0; mip < mips && size >> mip >= 4; mip++)
                        CopyRegion(image, offset + mip, x, y, columns, rows, tile, mip);
                    FillSmallMips(tile, averages[y * columns + x], owned);
                }
                else
                {
                    var scale = new Vector2(1f / columns, 1f / rows);
                    // Drawing each mip on its own uses the matching mips of the image
                    for (int mip = 0; mip < mips; mip++)
                    {
                        RenderTexture render = RenderTexture.GetTemporary(Math.Max(1, size >> mip),
                            Math.Max(1, destination.height >> mip), 0, uncompressed);
                        Graphics.Blit(image, render, scale, new Vector2(x * scale.x, y * scale.y));
                        Graphics.CopyTexture(render, 0, 0, tile, 0, mip);
                        RenderTexture.active = active;
                        RenderTexture.ReleaseTemporary(render);
                    }
                }
                tiles[i] = tile;
            }
        }
        finally { RenderTexture.active = active; }
    }

    // As in `CopyMip`, the rectangle is given without the limit applied
    static void CopyRegion(Texture2D image, int mip, int x, int y, int columns, int rows, Texture2D tile, int tileMip)
    {
        int from = mip - MipLimit(image);
        if (from < 0) throw new InvalidOperationException(
            "Mip " + mip + " of " + image.name + " is not loaded at this texture quality.");
        int width = (image.width >> from) / columns, height = (image.height >> from) / rows;
        Graphics.CopyTexture(image, 0, from, x * width, y * height, width, height, tile, 0, tileMip, 0, 0);
    }

    static Color32[] ReadAverages(Texture2D image, int columns, int rows, GraphicsFormat format)
    {
        RenderTexture active = RenderTexture.active;
        RenderTexture render = RenderTexture.GetTemporary(columns, rows, 0, format);
        var pixels = new Texture2D(columns, rows, TextureFormat.RGBA32, false, !GraphicsFormatUtility.IsSRGBFormat(format));
        try
        {
            Graphics.Blit(image, render);
            RenderTexture.active = render;
            pixels.ReadPixels(new Rect(0, 0, columns, rows), 0, 0, false);
            return pixels.GetPixels32();
        }
        finally
        {
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(render);
            UnityEngine.Object.Destroy(pixels);
        }
    }

    // Compressed textures are only copied in blocks of 4x4 pixels, so smaller mips
    // can't be cut out of an image. Fill them with the average color of the tile.
    static void FillSmallMips(Texture2D tile, Color32 color, List<Texture> owned)
    {
        int first = 0;
        while (first < tile.mipmapCount && tile.width >> first >= 4) first++;
        if (first == tile.mipmapCount) return;
        byte[] block;
        int rgb = (color.r * 31 + 127) / 255 << 11 | (color.g * 63 + 127) / 255 << 5 | (color.b * 31 + 127) / 255;
        byte low = (byte)rgb, high = (byte)(rgb >> 8);
        if (tile.format == TextureFormat.DXT1) block = new byte[] { low, high, low, high, 0, 0, 0, 0 };
        else if (tile.format == TextureFormat.DXT5) block = new byte[]
            { color.a, color.a, 0, 0, 0, 0, 0, 0, low, high, low, high, 0, 0, 0, 0 };
        else block = new byte[] { color.r, color.r, 0, 0, 0, 0, 0, 0, color.g, color.g, 0, 0, 0, 0, 0, 0 };
        // The largest mip has to be a full block
        int count = tile.mipmapCount - first + 1;
        var small = new Texture2D(4, 4, tile.graphicsFormat, count,
            TextureCreationFlags.MipChain | TextureCreationFlags.IgnoreMipmapLimit);
        owned.Add(small);
        var data = new byte[block.Length * count];
        for (int i = 0; i < count; i++) block.CopyTo(data, i * block.Length);
        small.LoadRawTextureData(data);
        small.Apply(false, true);
        for (int i = 1; i < count; i++) Graphics.CopyTexture(small, 0, i, tile, 0, first + i - 1);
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
                UploadSource(tex, true);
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
