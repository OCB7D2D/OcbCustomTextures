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
    private readonly byte[][] diskData;
    private bool diskCacheRegistered;
    private const long MaximumTextureFileBytes = 64L * 1024 * 1024;
    private const int MinimumOwnerPruneInterval = 256;
    private static long diskCacheBytes;
    private static int nextDiskCachePrune = MinimumOwnerPruneInterval;
    private static readonly System.Collections.Generic.List<WeakReference> DiskCacheOwners
        = new System.Collections.Generic.List<WeakReference>();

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
        diskData = new byte[Assets.Length][];
    }

    private static void PruneDiskCacheOwners()
    {
        diskCacheBytes = 0;
        for (int i = DiskCacheOwners.Count - 1; i >= 0; i--)
        {
            if (!(DiskCacheOwners[i].Target is TextureAssetUrl url))
            {
                DiskCacheOwners.RemoveAt(i);
                continue;
            }
            foreach (byte[] data in url.diskData)
                if (data != null) diskCacheBytes += data.LongLength;
        }
        int count = DiskCacheOwners.Count;
        nextDiskCachePrune = count > int.MaxValue / 2 ? int.MaxValue :
            Math.Max(MinimumOwnerPruneInterval, count * 2);
    }

    internal static void ClearDiskCache()
    {
        foreach (WeakReference owner in DiskCacheOwners)
            if (owner.Target is TextureAssetUrl url)
            {
                for (int i = 0; i < url.diskData.Length; i++) url.diskData[i] = null;
                url.diskCacheRegistered = false;
            }
        DiskCacheOwners.Clear();
        diskCacheBytes = 0;
        nextDiskCachePrune = MinimumOwnerPruneInterval;
    }

    private byte[] GetDiskData(int index, string path)
    {
        if (diskData[index] != null) return diskData[index];
        byte[] data;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > MaximumTextureFileBytes)
                throw new InvalidDataException(
                    $"Texture image '{path}' exceeds the 64 MiB size limit.");
            data = new byte[checked((int)stream.Length)];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read == 0) throw new EndOfStreamException("Texture image changed while being read: " + path);
                offset += read;
            }
        }
        if (diskCacheBytes + data.LongLength > MaximumTextureFileBytes ||
            DiskCacheOwners.Count >= nextDiskCachePrune)
            PruneDiskCacheOwners();
        if (diskCacheBytes + data.LongLength > MaximumTextureFileBytes)
            ClearDiskCache();
        if (data.LongLength <= MaximumTextureFileBytes)
        {
            if (!diskCacheRegistered)
            {
                DiskCacheOwners.Add(new WeakReference(this));
                diskCacheRegistered = true;
            }
            diskData[index] = data;
            diskCacheBytes += data.LongLength;
        }
        return data;
    }

    // ####################################################################
    // ####################################################################

    public Texture2D LoadTexture2D() => LoadTexture2D(false, 0);

    public Texture2D LoadTexture2D(bool linear) => LoadTexture2D(linear, 0);

    public Texture2D LoadTexture2D(bool linear, int index)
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
            byte[] data = GetDiskData(index, file.FullName);
            int maximumTextureDimension = SystemInfo.maxTextureSize;
            if (TryReadImageDimensions(data, out int imageWidth, out int imageHeight) &&
                (imageWidth > maximumTextureDimension || imageHeight > maximumTextureDimension))
                throw new InvalidDataException(
                    $"Texture image '{Assets[index]}' exceeds the {maximumTextureDimension}px dimension limit.");
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear);
            try
            {
                if (!tex.LoadImage(data))
                    throw new InvalidDataException(
                        $"Unable to decode texture image '{Assets[index]}'.");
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
