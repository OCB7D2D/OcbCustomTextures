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
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

public static class OcbTextureUtils
{
    private static readonly System.Collections.Generic.HashSet<string> LoadedBundles
        = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static void LoadBundleOnce(string bundle)
    {
        if (string.IsNullOrEmpty(bundle) || LoadedBundles.Contains(bundle)) return;
        AssetBundleManager.Instance.LoadAssetBundle(bundle);
        LoadedBundles.Add(bundle);
    }

    internal static void ResetBundleCache()
    {
        LoadedBundles.Clear();
    }

    // ####################################################################
    // ####################################################################

    public class ResetQualitySettings : IDisposable
    {
        readonly int masterTextureLimit = 0;
        readonly int mipmapsReduction = 0;
        readonly bool streamingMips = false;
        readonly float mipSlope = 0.6776996f;
        public ResetQualitySettings()
        {
            masterTextureLimit = QualitySettings.globalTextureMipmapLimit;
            streamingMips = QualitySettings.streamingMipmapsActive;
            mipmapsReduction = QualitySettings.streamingMipmapsMaxLevelReduction;
            mipSlope = Shader.GetGlobalFloat("_MipSlope");
            QualitySettings.globalTextureMipmapLimit = 0;
            QualitySettings.streamingMipmapsActive = false;
            QualitySettings.streamingMipmapsMaxLevelReduction = 0;
            Shader.SetGlobalFloat("_MipSlope", 0.6776996f);
        }
        public void Dispose()
        {
            QualitySettings.globalTextureMipmapLimit = masterTextureLimit;
            QualitySettings.streamingMipmapsActive = streamingMips;
            QualitySettings.streamingMipmapsMaxLevelReduction = mipmapsReduction;
            Shader.SetGlobalFloat("_MipSlope", mipSlope);
        }
    }

    // ####################################################################
    // ####################################################################

    // Blit texture from GPU into RenderTexture and copy pixels back
    public static Texture2D TextureFromGPU(Texture src, int idx, bool linear)
    {
        if (src == null) return null;
        // Create render texture target
        var fmt = linear ? GraphicsFormat.R8G8B8A8_UNorm :
            GraphicsFormat.R8G8B8A8_SRGB;
        using (ResetQualitySettings reset = new ResetQualitySettings())
        {
            RenderTexture rt = RenderTexture.GetTemporary(
                src.width, src.height, 32, fmt);
            RenderTexture active = RenderTexture.active;
            Texture2D tex = null;
            bool completed = false;
            try
            {
                Graphics.Blit(src, rt, idx, 0);
                RenderTexture.active = rt;
                tex = new Texture2D(src.width, src.height,
                    fmt, src.mipmapCount, TextureCreationFlags.MipChain);
                tex.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0,
                    false);
                tex.Apply(true, false);
                completed = true;
                return tex;
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(rt);
                if (!completed && tex != null)
                    UnityEngine.Object.Destroy(tex);
            }
        }
    }

    // ####################################################################
    // ####################################################################

    public static Texture LoadTexture(string bundle, string asset, out int idx)
        => LoadTexture(bundle, asset, false, out idx);

    private static Texture LoadTexture(string bundle, string asset, bool linear, out int idx)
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
    public static Texture2D ConvertStandaloneSource(Texture source,
        Texture2DArray destination, bool linear, bool normalSource = false)
    {
        if (!(source is Texture2D texture) || destination == null)
            throw new InvalidOperationException("Standalone block paint source must be a single Texture2D.");
        if (!normalSource && destination.format != TextureFormat.DXT1 && destination.format != TextureFormat.DXT5 &&
            destination.format != TextureFormat.BC5 && destination.format != TextureFormat.RGB24 &&
            destination.format != TextureFormat.RGBA32)
            throw new NotSupportedException("Cannot convert a standalone block paint texture to " + destination.format + ".");
        GraphicsFormat format = linear ? GraphicsFormat.R8G8B8A8_UNorm : GraphicsFormat.R8G8B8A8_SRGB;
        RenderTexture active = RenderTexture.active;
        RenderTexture render = RenderTexture.GetTemporary(destination.width, destination.height, 0, format);
        Texture2D result = null;
        try
        {
            using (new ResetQualitySettings())
                Graphics.Blit(texture, render);
            RenderTexture.active = render;
            TextureFormat textureFormat = normalSource || destination.format == TextureFormat.DXT5 ||
                destination.format == TextureFormat.BC5 || destination.format == TextureFormat.RGBA32
                ? TextureFormat.RGBA32 : TextureFormat.RGB24;
            result = new Texture2D(destination.width, destination.height, textureFormat,
                destination.mipmapCount > 1, linear);
            result.ReadPixels(new Rect(0, 0, destination.width, destination.height), 0, 0, false);
            result.Apply(true, false);
            if (!normalSource && (destination.format == TextureFormat.DXT1 || destination.format == TextureFormat.DXT5))
                result.Compress(true);
            if (result.mipmapCount < destination.mipmapCount ||
                (!normalSource && destination.format != TextureFormat.BC5 && result.format != destination.format))
                throw new NotSupportedException("Standalone block paint conversion did not produce atlas format " + destination.format + ".");
            result.Apply(false, true);
            return result;
        }
        catch
        {
            if (result != null) UnityEngine.Object.Destroy(result);
            throw;
        }
        finally
        {
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(render);
        }
    }

    // ####################################################################

    public static Texture2DArray ResizeTextureArray(CommandBuffer cmd, Texture2DArray array,
        int size, bool mipChain = false, bool linear = true, bool destroy = false)
    {
        int limit = SystemInfo.maxTextureArraySlices;
        if (size < 1 || limit < 1 || size > limit)
            throw new ArgumentOutOfRangeException(nameof(size), size,
                "Texture2DArray depth exceeds the graphics device limit of " + limit + " slices.");
        if (array.depth >= size) return array;
        // Create a copy and add space for more textures
        var copy = new Texture2DArray(array.width, array.height,
            size, array.graphicsFormat, TextureCreationFlags.MipChain,
            array.mipmapCount);
        try
        {
            // Keep readable state same as original
            if (!array.isReadable) copy.Apply(false, true);
            copy.filterMode = array.filterMode;
            copy.wrapModeU = array.wrapModeU;
            copy.wrapModeV = array.wrapModeV;
            copy.wrapModeW = array.wrapModeW;
            copy.anisoLevel = array.anisoLevel;
            copy.mipMapBias = array.mipMapBias;
            if (!copy.name.StartsWith("extended_", StringComparison.Ordinal))
                copy.name = "extended_" + array.name;
            // Copy readable arrays before patches can modify the new array.
            if (array.isReadable)
            {
                for (int i = 0; i < array.depth; i++)
                    for (int mip = 0; mip < array.mipmapCount; mip++)
                        copy.SetPixelData(array.GetPixelData<byte>(mip, i), mip, i);
                copy.Apply(false, false);
            }
            else
            {
                for (int i = 0; i < array.depth; i++)
                    cmd.CopyTexture(array, i, copy, i);
            }
            // Optionally destroy the original object
            if (destroy) UnityEngine.Object.Destroy(array);
            // Return the copy
            return copy;
        }
        catch
        {
            UnityEngine.Object.Destroy(copy);
            throw;
        }
    }

    // ####################################################################
    // ####################################################################

    internal static int GetMipMapOffset()
    {
        int quality = GameOptionsManager.GetTextureQuality();
        return quality > 2 ? 2 : quality;
    }

    public static NativeArray<byte> GetPixelData(Texture src, int idx, int mip = 0)
    {
        if (src is Texture2DArray arr) return arr.GetPixelData<byte>(mip, idx);
        else if (src is Texture2D tex) return tex.GetPixelData<byte>(mip);
        else throw new Exception("Ivalid texture type to get pixel data");
    }

    public static void SetPixelData(NativeArray<byte> pixels, Texture src, int idx, int mip = 0)
    {
        if (src is Texture2DArray arr) arr.SetPixelData(pixels, mip, idx);
        else if (src is Texture2D tex) tex.SetPixelData(pixels, mip);
        else Log.Error("[OcbCustomTextures] Invalid texture type to set pixels");
    }

    public static void ApplyPixelData(
        Texture src, bool updateMipmaps = true,
        bool makeNoLongerReadable = false)
    {
        if (src is Texture2DArray arr) arr.Apply(updateMipmaps, makeNoLongerReadable);
        else if (src is Texture2D tex) tex.Apply(updateMipmaps, makeNoLongerReadable);
        else Log.Error("[OcbCustomTextures] Invalid texture type to apply pixels");
    }

    // Reject invalid source slices, formats, or mip dimensions before patching the atlas.
    internal static void ValidatePatchTextureSource(Texture2DArray destination, int slice,
        Texture texture, int sourceSlice, string sourceName = null, bool convertNormal = false,
        int mipOffset = -1)
    {
        string source = string.IsNullOrEmpty(sourceName) ? string.Empty : " '" + sourceName + "'";
        int offset = mipOffset >= 0 ? mipOffset : GetMipMapOffset();
        if (destination == null || slice < 0 || slice >= destination.depth)
            throw new InvalidOperationException("Invalid block paint destination slice " + slice + ".");
        if (texture == null)
            throw new InvalidOperationException("Missing block paint texture source" + source + " for slice " + slice + ".");
        GraphicsFormat sourceFormat = GraphicsFormatUtility.GetLinearFormat(texture.graphicsFormat);
        bool compatible = sourceFormat == GraphicsFormatUtility.GetLinearFormat(destination.graphicsFormat);
        if (convertNormal && destination.format == TextureFormat.BC5 &&
            SystemInfo.IsFormatSupported(sourceFormat, FormatUsage.Sample))
            compatible = true;
        if (offset < 0 || offset >= texture.mipmapCount ||
            (texture is Texture2DArray array && (sourceSlice < 0 || sourceSlice >= array.depth)) ||
            (!(texture is Texture2DArray) && (!(texture is Texture2D) || sourceSlice != 0)) || !compatible)
            throw new InvalidOperationException("Invalid or incompatible block paint texture source" + source + " for slice " + slice + ".");
        for (int mip = 0; mip < destination.mipmapCount; mip++)
        {
            int sourceMip = Math.Min(offset + mip, texture.mipmapCount - 1);
            if (Math.Max(1, texture.width >> sourceMip) != Math.Max(1, destination.width >> mip) ||
                Math.Max(1, texture.height >> sourceMip) != Math.Max(1, destination.height >> mip))
                throw new InvalidOperationException("Source dimensions do not match block paint texture slice " + slice + source + ".");
        }
    }

    // Copy `src` into `dst[idx]`, assuming that
    // `src` is full 2k texture into array that is
    // quality constrained (e.g. 1024 for half).
    // Thus we copy the appropriate mipmaps only!
    // E.g. for 2k into 1k we skip one mipmap level
    public static void PatchTexture(
        CommandBuffer cmds,
        Texture dst, int dstidx,
        Texture src, int srcidx = 0, int mipOffset = -1)
    {
        if (dst == null || src == null)
        {
            Log.Error("[OcbCustomTextures] Can't patch texture: destination or source is missing");
            return;
        }
        if (dstidx < 0)
        {
            Log.Error("[OcbCustomTextures] Can't patch texture: invalid destination index {0}", dstidx);
            return;
        }
        if (src is Texture2DArray srcArray &&
            (srcidx < 0 || srcidx >= srcArray.depth))
        {
            Log.Error("[OcbCustomTextures] Can't patch texture: invalid source array index {0}", srcidx);
            return;
        }
        var offset = mipOffset >= 0 ? mipOffset : GetMipMapOffset();
        // Copy all mips individually, could optimize ideal case
        // Given that we don't do this often, not much to gain
        if (offset >= src.mipmapCount)
        {
            Log.Error("[OcbCustomTextures] Texture quality mipmap offset {0} exceeds source mipmaps {1}",
                offset, src.mipmapCount);
            return;
        }
        for (int m = 0; m < dst.mipmapCount; m++)
        {
            int sourceMip = Math.Min(offset + m, src.mipmapCount - 1);
            cmds.CopyTexture(src, srcidx, sourceMip, dst, dstidx, m);
        }
    }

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
