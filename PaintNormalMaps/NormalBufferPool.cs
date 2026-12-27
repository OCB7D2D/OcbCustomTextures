using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Reuses the per-pixel compute buffers across the mosaics of one processing
/// pass. Each pass owns its pool, so passes spread over frames cannot
/// overwrite each other's data.
/// </summary>
public sealed class PaintNormalBufferPool : IDisposable
{
    public readonly List<ComputeBuffer> buffers = new List<ComputeBuffer>();

    /// <summary>Returns a float2 buffer with room for at least the given pixel count.</summary>
    public ComputeBuffer Get(int slot, int count)
    {
        while (buffers.Count <= slot) buffers.Add(null);
        if (buffers[slot] == null || buffers[slot].count < count)
        {
            buffers[slot]?.Dispose();
            buffers[slot] = null;
            buffers[slot] = new ComputeBuffer(count, 8);
        }
        return buffers[slot];
    }

    public void Dispose()
    {
        foreach (ComputeBuffer buffer in buffers) buffer?.Dispose();
        buffers.Clear();
    }
}
