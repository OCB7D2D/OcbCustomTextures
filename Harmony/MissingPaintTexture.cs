using System;
using UnityEngine;

/// <summary>
/// Creates a visible fallback for persisted custom paint IDs whose definitions
/// were removed, keeping old saves from displaying an unrelated atlas slice.
/// </summary>
internal static class MissingPaintTexture
{
    const int TextureSize = 512;
    const int SamplesPerAxis = 4;
    static Texture2D texture;

    internal static bool IsRequired { get; private set; }

    internal static void Require() => IsRequired = true;

    internal static void ClearRequirement()
    {
        IsRequired = false;
        Release();
    }

    /// <summary>Returns the lazily generated missing-paint marker used for reserved but undefined IDs.</summary>
    internal static Texture2D GetTexture()
    {
        if (texture == null)
            texture = CreateTexture();
        return texture;
    }

    internal static void Release()
    {
        if (texture == null) return;
        UnityEngine.Object.Destroy(texture);
        texture = null;
    }

    /// <summary>Draws an antialiased red missing-content marker so stale paint IDs remain visibly identifiable.</summary>
    static Texture2D CreateTexture()
    {
        var generated = new Texture2D(TextureSize, TextureSize,
            TextureFormat.RGB24, true, false);
        try
        {
            var pixels = new Color32[TextureSize * TextureSize];
            Color32 red = new Color32(214, 72, 58, 255);
            for (int y = 0; y < TextureSize; y++)
            {
                for (int x = 0; x < TextureSize; x++)
                {
                    int redSamples = 0;
                    for (int sy = 0; sy < SamplesPerAxis; sy++)
                    {
                        for (int sx = 0; sx < SamplesPerAxis; sx++)
                        {
                            float px = (x + (sx + 0.5f) / SamplesPerAxis) /
                                TextureSize - 0.5f;
                            float py = (y + (sy + 0.5f) / SamplesPerAxis) /
                                TextureSize - 0.5f;
                            float radius = Mathf.Sqrt(px * px + py * py);
                            float ringDistance = Mathf.Abs(radius - 0.35f) - 0.045f;
                            float slashDistance = DistanceToSegment(px, py,
                                -0.28f, 0.28f, 0.28f, -0.28f) - 0.045f;
                            if (Mathf.Min(ringDistance, slashDistance) <= 0f)
                                redSamples++;
                        }
                    }

                    float coverage = redSamples /
                        (float)(SamplesPerAxis * SamplesPerAxis);
                    pixels[y * TextureSize + x] = new Color32(
                        (byte)Mathf.RoundToInt(255f + (red.r - 255f) * coverage),
                        (byte)Mathf.RoundToInt(255f + (red.g - 255f) * coverage),
                        (byte)Mathf.RoundToInt(255f + (red.b - 255f) * coverage),
                        255);
                }
            }

            generated.SetPixels32(pixels);
            generated.Apply(true, false);
            generated.Compress(true);
            generated.Apply(false, true);
            generated.name = "extended_missing_paint";
            return generated;
        }
        catch
        {
            UnityEngine.Object.Destroy(generated);
            throw;
        }
    }

    static float DistanceToSegment(float x, float y,
        float ax, float ay, float bx, float by)
    {
        float dx = bx - ax;
        float dy = by - ay;
        float lengthSquared = dx * dx + dy * dy;
        float projection = ((x - ax) * dx + (y - ay) * dy) / lengthSquared;
        projection = Mathf.Clamp01(projection);
        float offsetX = x - (ax + projection * dx);
        float offsetY = y - (ay + projection * dy);
        return Mathf.Sqrt(offsetX * offsetX + offsetY * offsetY);
    }
}
