using System;
using System.Collections.Generic;
using System.Globalization;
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
    // Grid of the tiles in one image that covers the whole paint, otherwise zero
    public int Columns, Rows;
    // Textures created for this source, only valid for the list that owns them
    public Texture[] Loaded;
    public List<Texture> LoadedOwner;
    private const long MaximumTextureFileBytes = 64L * 1024 * 1024;

    // ####################################################################
    // ####################################################################

    public TextureAssetUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("Texture asset URL must not be empty.", nameof(url));

        Path = DataLoader.ParseDataPathIdentifier(url);
        if (string.IsNullOrWhiteSpace(Path.AssetName))
            throw new ArgumentException("Texture asset URL must contain an asset name.", nameof(url));

        // Support different face textures
        if (Path.AssetName.IndexOf(',') < 0)
            Assets = new[] { Path.AssetName };
        else
            Assets = Path.AssetName.Split(',');
        for (int i = 0; i < Assets.Length; i++)
            if (string.IsNullOrWhiteSpace(Assets[i]))
                throw new ArgumentException("Texture asset list contains an empty asset name.", nameof(url));
        if (!Path.IsBundle && Assets.Length > 1) ResolveFiles(url.Split(','));
    }

    // The game only resolves the first `@modfolder` of a list. Files without one
    // are looked up in the mod of the first file, or else in the game folder.
    private void ResolveFiles(string[] files)
    {
        const string reference = "@modfolder(";
        string mod = null;
        foreach (string file in files)
        {
            int start = file.IndexOf(reference, StringComparison.OrdinalIgnoreCase);
            int end = start < 0 ? -1 : file.IndexOf("):", start, StringComparison.Ordinal);
            if (end < 0) continue;
            mod = ModManager.GetMod(file.Substring(start + reference.Length, end - start - reference.Length), true)?.Path;
            break;
        }
        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i].Trim();
            if (file.IndexOf(reference, StringComparison.OrdinalIgnoreCase) >= 0)
                Assets[i] = ModManager.PatchModPathString(file) ?? file;
            else
            {
                Assets[i] = file;
                if (mod == null || PaintSourceCheck.IsGenerated(file) || System.IO.Path.IsPathRooted(file)) continue;
                string path = mod + "/" + file;
                if (File.Exists(path) || !File.Exists(file)) Assets[i] = path;
            }
        }
    }

    /// <summary>
    /// Lets a single entry stand for all tiles of a paint. That is either a color,
    /// a texture array like `lava.png[4]` starting at that slice, or a texture that
    /// turns out to be an array or an image to cut once it is loaded.
    /// </summary>
    public void ExpandTiles(int columns, int rows)
    {
        int count = columns * rows;
        if (count < 2 || Assets.Length != 1) return;
        string name = Assets[0];
        int start = Path.IsBundle && name.EndsWith("]") ? name.LastIndexOf('[') : -1;
        // Invalid slices are reported once the texture is loaded
        int first = 0;
        if (start >= 0 && (!int.TryParse(name.Substring(start + 1, name.Length - start - 2),
            NumberStyles.None, CultureInfo.InvariantCulture, out first) || first > int.MaxValue - count)) return;
        Assets = new string[count];
        for (int i = 0; i < count; i++)
            Assets[i] = start < 0 ? name : name.Substring(0, start) +
                "[" + (first + i).ToString(CultureInfo.InvariantCulture) + "]";
        if (start >= 0 || !Path.IsBundle && PaintSourceCheck.IsGenerated(name)) return;
        Columns = columns;
        Rows = rows;
    }

    // Read every time; keeping the file contents around would only use memory
    public static byte[] ReadImageFile(string path)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > MaximumTextureFileBytes)
                throw new InvalidDataException(
                    $"Texture image '{path}' exceeds the 64 MiB size limit.");
            var data = new byte[checked((int)stream.Length)];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read == 0) throw new EndOfStreamException("Texture image changed while being read: " + path);
                offset += read;
            }
            return data;
        }
    }

    // ####################################################################
    // ####################################################################

    public Texture2D LoadTexture2D() => LoadTexture2D(false, 0);

    public Texture2D LoadTexture2D(bool linear) => LoadTexture2D(linear, 0);

    public Texture2D LoadTexture2D(bool linear, int index)
        => LoadTexture2D(linear, index, true);

    // Without `keepPixels` a loaded image only exists on the GPU. Bundle
    // textures are returned as they are.
    public Texture2D LoadTexture2D(bool linear, int index, bool keepPixels)
    {
        if (index < 0 || index >= Assets.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (Path.IsBundle)
        {
            OcbTextureUtils.LoadBundleOnce(Path.BundlePath);
            return OcbTextureUtils.LoadTexture(
                Path.BundlePath, Assets[index], out int _) as Texture2D;
        }
        else
        {
            // Load texture from image file directly
            // Not recommended at all to do it this way!
            // May or may not work, so beware!
            var file = new FileInfo(Assets[index]);
            if (!file.Exists)
                throw new FileNotFoundException("Unable to find texture image.", Assets[index]);
            if (file.Length > MaximumTextureFileBytes)
                throw new InvalidDataException(
                    $"Texture image '{Assets[index]}' exceeds the 64 MiB size limit.");
            byte[] data = ReadImageFile(file.FullName);
            int maximumTextureDimension = SystemInfo.maxTextureSize;
            if (TryReadImageDimensions(data, out int imageWidth, out int imageHeight) &&
                (imageWidth > maximumTextureDimension || imageHeight > maximumTextureDimension))
                throw new InvalidDataException(
                    $"Texture image '{Assets[index]}' exceeds the {maximumTextureDimension}px dimension limit.");
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear);
            try
            {
                // Decoding resets the exemption from the texture quality, which can
                // only be set again while the texture is readable
                bool limited = QualitySettings.globalTextureMipmapLimit > 0;
                if (!tex.LoadImage(data, !keepPixels && !limited))
                    throw new InvalidDataException("it can't be decoded, the image is damaged or not a PNG or JPG file.");
                if (limited)
                {
                    tex.ignoreMipmapLimit = true;
                    tex.Apply(false, !keepPixels);
                }
                if (tex.width > maximumTextureDimension || tex.height > maximumTextureDimension)
                    throw new InvalidDataException(
                        $"Texture image '{Assets[index]}' exceeds the {maximumTextureDimension}px dimension limit.");
                return tex;
            }
            catch
            {
                UnityEngine.Object.Destroy(tex);
                throw;
            }
        }
    }

    // Only reads the start of the file, so large headers are not recognized
    public static bool TryReadImageDimensions(string path, out int width, out int height)
    {
        width = height = 0;
        try
        {
            using (FileStream file = File.OpenRead(path))
            {
                var data = new byte[Math.Min(file.Length, 1 << 18)];
                return file.Read(data, 0, data.Length) == data.Length &&
                    TryReadImageDimensions(data, out width, out height);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
    }

    private static bool TryReadImageDimensions(byte[] data, out int width, out int height)
    {
        width = height = 0;
        if (data == null || data.Length < 24) return false;
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A &&
            data[8] == 0 && data[9] == 0 && data[10] == 0 && data[11] == 13 &&
            data[12] == 'I' && data[13] == 'H' && data[14] == 'D' && data[15] == 'R')
        {
            uint rawWidth = ((uint)data[16] << 24) | ((uint)data[17] << 16) |
                ((uint)data[18] << 8) | data[19];
            uint rawHeight = ((uint)data[20] << 24) | ((uint)data[21] << 16) |
                ((uint)data[22] << 8) | data[23];
            if (rawWidth > int.MaxValue || rawHeight > int.MaxValue) return false;
            width = (int)rawWidth;
            height = (int)rawHeight;
            return width > 0 && height > 0;
        }
        if (data[0] != 0xFF || data[1] != 0xD8) return false;
        int offset = 2;
        while (offset < data.Length)
        {
            if (data[offset++] != 0xFF) return false;
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset >= data.Length) return false;
            int marker = data[offset++];
            if (marker == 0xD9 || marker == 0xDA) return false;
            if (marker == 0x01 || marker >= 0xD0 && marker <= 0xD8) continue;
            if (offset + 2 > data.Length) return false;
            int segmentLength = (data[offset] << 8) | data[offset + 1];
            if (segmentLength < 2 || segmentLength > data.Length - offset) return false;
            if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2 || marker == 0xC3 ||
                marker == 0xC5 || marker == 0xC6 || marker == 0xC7 || marker == 0xC9 ||
                marker == 0xCA || marker == 0xCB || marker == 0xCD || marker == 0xCE || marker == 0xCF)
            {
                if (segmentLength < 7) return false;
                height = (data[offset + 3] << 8) | data[offset + 4];
                width = (data[offset + 5] << 8) | data[offset + 6];
                return width > 0 && height > 0;
            }
            offset += segmentLength;
        }
        return false;
    }

    // ####################################################################
    // ####################################################################

    public void CopyTo(Texture2D dst, int x, int y)
        => CopyTo(dst, x, y, null);

    public void CopyTo(Texture2D dst, int x, int y, int requiredSize)
        => CopyTo(dst, x, y, requiredSize, 0);

    internal void CopyTo(Texture2D dst, int x, int y, int? requiredSize)
    {
        CopyTo(dst, x, y, requiredSize, 0);
    }

    internal void CopyTo(Texture2D dst, int x, int y, int? requiredSize, int index)
    {
        var texture = LoadTexture2D(false, index);
        if (texture == null)
            throw new InvalidOperationException(
                $"Unable to load source texture '{Assets[index]}'.");
        try
        {
            if (requiredSize.HasValue && (texture.width != requiredSize.Value ||
                texture.height != requiredSize.Value))
                throw new InvalidOperationException(
                    $"Texture '{Assets[index]}' must be {requiredSize.Value}x{requiredSize.Value}; " +
                    $"it is {texture.width}x{texture.height}.");
            dst.SetPixels(x, y, texture.width, texture.height, texture.GetPixels(0));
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
