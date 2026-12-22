using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Stores per-slice BC5 decode ranges and the GPU lookup texture consumed by the
/// custom shader; preserving this metadata keeps remapped normals decodable.
/// </summary>
internal sealed class PaintNormalRanges : IDisposable
{
    internal static readonly Vector4 Identity = new Vector4(0, 0, 1, 1);
    private static readonly Dictionary<Texture2DArray, PaintNormalRanges> Lookups =
        new Dictionary<Texture2DArray, PaintNormalRanges>();

    private readonly Vector4[] ranges;
    private readonly Color[] pixels;
    private Texture2D staging;
    internal Texture2D Texture { get; private set; }

    private PaintNormalRanges(int count)
    {
        if (count <= 0 || SystemInfo.maxTextureSize <= 0 ||
            !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
            throw new InvalidOperationException("Cannot create the block paint normal range lookup.");
        int width = Math.Min(count, SystemInfo.maxTextureSize);
        int height = (count + width - 1) / width;
        if (height > SystemInfo.maxTextureSize)
            throw new InvalidOperationException("Block paint normal range lookup exceeds the maximum texture size.");
        ranges = new Vector4[count];
        pixels = new Color[width * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color(0, 0, 1, 1);
        for (int i = 0; i < count; i++) ranges[i] = Identity;
        Texture = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
        try
        {
            Texture.name = "ocb_paint_normal_ranges";
            Texture.filterMode = FilterMode.Point;
            Texture.wrapMode = TextureWrapMode.Clamp;
            bool canCopy = (SystemInfo.copyTextureSupport & UnityEngine.Rendering.CopyTextureSupport.Basic) != 0;
            Texture.SetPixels(pixels);
            Texture.Apply(false, canCopy);
            if (canCopy)
                staging = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true);
        }
        catch
        {
            if (staging != null) UnityEngine.Object.Destroy(staging);
            UnityEngine.Object.Destroy(Texture);
            Texture = null;
            throw;
        }
    }

    internal static PaintNormalRanges Create(Texture2DArray bank, int count)
    {
        var expired = new List<Texture2DArray>();
        foreach (var entry in Lookups)
            if (entry.Key == null) expired.Add(entry.Key);
        foreach (Texture2DArray old in expired)
        {
            Lookups[old].Dispose();
            Lookups.Remove(old);
        }
        var result = new PaintNormalRanges(count);
        try { Lookups.Add(bank, result); }
        catch { result.Dispose(); throw; }
        return result;
    }

    internal static PaintNormalRanges Get(Texture texture)
        => texture is Texture2DArray array && Lookups.TryGetValue(array, out var result) ? result : null;

    internal static void Release(Texture2DArray bank)
    {
        if (bank == null || !Lookups.TryGetValue(bank, out PaintNormalRanges ranges)) return;
        Lookups.Remove(bank);
        ranges.Dispose();
    }

    internal Vector4 Get(int slice)
    {
        if (slice < 0 || slice >= ranges.Length) throw new ArgumentOutOfRangeException(nameof(slice));
        return ranges[slice];
    }

    internal void Set(int first, int count, Vector4 value)
    {
        if (first < 0 || count < 0 || first + (long)count > ranges.Length)
            throw new ArgumentOutOfRangeException(nameof(first));
        bool changed = false;
        for (int i = first; i < first + count; i++)
            changed |= !ranges[i].Equals(value);
        if (!changed) return;

        Color color = new Color(value.x, value.y, value.z, value.w);
        if (staging != null)
        {
            staging.SetPixel(0, 0, color);
            staging.Apply(false, false);
            for (int i = first; i < first + count; i++)
                if (!ranges[i].Equals(value))
                    Graphics.CopyTexture(staging, 0, 0, 0, 0, 1, 1,
                        Texture, 0, 0, i % Texture.width, i / Texture.width);
        }
        for (int i = first; i < first + count; i++)
        {
            ranges[i] = value;
            pixels[i] = color;
        }
        if (staging == null)
        {
            Texture.SetPixels(pixels);
            Texture.Apply(false, false);
        }
    }

    internal void Restore(int first, Vector4[] values)
    {
        if (values == null || first < 0 || first + (long)values.Length > ranges.Length)
            throw new ArgumentOutOfRangeException(nameof(first));
        for (int i = 0; i < values.Length;)
        {
            int end = i + 1;
            while (end < values.Length && values[end].Equals(values[i])) end++;
            Set(first + i, end - i, values[i]);
            i = end;
        }
    }

    /// <summary>Re-encodes slices using their previous ranges before resetting metadata to identity values.</summary>
    internal void RestoreIdentity(Texture2DArray[] banks, int first, int count, int bankSize)
    {
        var converted = new Texture2D[count];
        try
        {
            using (new OcbTextureUtils.ResetQualitySettings())
            {
                for (int i = 0; i < count; i++)
                {
                    int slice = first + i;
                    Vector4 range = Get(slice);
                    if (!range.Equals(Identity))
                        converted[i] = PaintNormalBC5.ConvertRangeSlice(banks[slice / bankSize], slice % bankSize, range);
                }
                using (var commands = new UnityEngine.Rendering.CommandBuffer())
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (converted[i] == null) continue;
                        int slice = first + i;
                        Texture2DArray bank = banks[slice / bankSize];
                        for (int mip = 0; mip < bank.mipmapCount; mip++)
                            commands.CopyTexture(converted[i], 0, mip, bank, slice % bankSize, mip);
                    }
                    Graphics.ExecuteCommandBuffer(commands);
                    Set(first, count, Identity);
                }
            }
        }
        finally { foreach (Texture2D texture in converted) if (texture != null) UnityEngine.Object.Destroy(texture); }
    }

    public void Dispose()
    {
        if (staging != null) UnityEngine.Object.Destroy(staging);
        staging = null;
        if (Texture != null) UnityEngine.Object.Destroy(Texture);
        Texture = null;
    }

    internal static void Clear(Texture2DArray retainedBank = null)
    {
        var removed = new List<Texture2DArray>();
        foreach (var entry in Lookups)
        {
            if (retainedBank != null && ReferenceEquals(entry.Key, retainedBank)) continue;
            entry.Value.Dispose();
            removed.Add(entry.Key);
        }
        foreach (Texture2DArray bank in removed) Lookups.Remove(bank);
    }
}
