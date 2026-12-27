using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Unity.Collections;
using UnityEngine;

/// <summary>
/// Keeps the finished grass atlases on disk. They only exist on the GPU, so
/// without this every texture quality change would have to build them again.
/// The data is stored as separately LZ4 compressed chunks.
/// </summary>
public static class GrassAtlasCache
{
    public const string Magic = "OCBGRASS2";
    public const int ChunkSize = 1 << 20;
    // Each file is large; keep a few for switching between mod sets
    public const int MaxFiles = 3;

    public static string Folder => Path.Combine(
        GameIO.GetDeviceLocalUserGameDataDir(), "OcbCache", "GrassAtlas");

    // Describes one input file, or returns null if it can't be checked
    public static string Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? path + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks : null;
    }

    public static string Hash(string description)
    {
        using (SHA1 sha = SHA1.Create())
            return BitConverter.ToString(sha.ComputeHash(
                Encoding.UTF8.GetBytes(description))).Replace("-", "");
    }

    // Returns the atlases uploaded and without CPU copy, or null
    public static Texture2D[] Load(string key, bool[] linear)
    {
        string path = Path.Combine(Folder, key + ".bin");
        var atlases = new Texture2D[linear.Length];
        bool loaded = false;
        try
        {
            if (!File.Exists(path)) return null;
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                if (reader.ReadString() != Magic) throw new InvalidDataException("Unknown file format.");
                var chunk = new byte[ChunkSize];
                var packed = new byte[Lz4Block.Bound(ChunkSize)];
                for (int i = 0; i < atlases.Length; i++)
                {
                    int width = reader.ReadInt32(), height = reader.ReadInt32();
                    var format = (TextureFormat)reader.ReadInt32();
                    int length = reader.ReadInt32();
                    atlases[i] = new Texture2D(width, height, format, true, linear[i]);
                    NativeArray<byte> data = atlases[i].GetRawTextureData<byte>();
                    if (data.Length != length) throw new InvalidDataException("Unexpected data size.");
                    for (int offset = 0; offset < length;)
                    {
                        int count = Math.Min(ChunkSize, length - offset);
                        int size = reader.ReadInt32();
                        if (size < 1 || size > packed.Length) throw new InvalidDataException("Unexpected chunk size.");
                        if (reader.Read(packed, 0, size) != size) throw new EndOfStreamException();
                        Lz4Block.Decode(packed, size, chunk, count);
                        NativeArray<byte>.Copy(chunk, 0, data, offset, count);
                        offset += count;
                    }
                    atlases[i].Apply(false, true);
                }
            }
            // Mark as used, so pruning drops other files first
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            loaded = true;
            return atlases;
        }
        catch (Exception ex)
        {
            Log.Warning("[OcbCustomTextures] Ignoring grass atlas cache {0}: {1}", path, ex.Message);
            return null;
        }
        finally
        {
            if (!loaded)
                foreach (Texture2D atlas in atlases)
                    if (atlas != null) UnityEngine.Object.Destroy(atlas);
        }
    }

    // The atlases must still be readable. Failing only costs a rebuild later.
    public static void Store(string key, params Texture2D[] atlases)
    {
        string temporary = null;
        try
        {
            Directory.CreateDirectory(Folder);
            string path = Path.Combine(Folder, key + ".bin");
            temporary = path + ".tmp";
            using (var writer = new BinaryWriter(File.Create(temporary)))
            {
                writer.Write(Magic);
                var chunk = new byte[ChunkSize];
                var packed = new byte[Lz4Block.Bound(ChunkSize)];
                var codec = new Lz4Block();
                foreach (Texture2D atlas in atlases)
                {
                    NativeArray<byte> data = atlas.GetRawTextureData<byte>();
                    writer.Write(atlas.width);
                    writer.Write(atlas.height);
                    writer.Write((int)atlas.format);
                    writer.Write(data.Length);
                    for (int offset = 0; offset < data.Length; offset += ChunkSize)
                    {
                        int count = Math.Min(ChunkSize, data.Length - offset);
                        NativeArray<byte>.Copy(data, offset, chunk, 0, count);
                        int size = codec.Encode(chunk, count, packed);
                        writer.Write(size);
                        writer.Write(packed, 0, size);
                    }
                }
            }
            // Only complete files get the final name
            File.Delete(path);
            File.Move(temporary, path);
            Prune();
        }
        catch (Exception ex)
        {
            Log.Warning("[OcbCustomTextures] Could not cache the grass atlases: {0}", ex.Message);
            try { if (temporary != null) File.Delete(temporary); }
            catch (Exception) { } // The cache is optional, whatever the reason
        }
    }

    public static void Prune()
    {
        IEnumerable<FileInfo> old = new DirectoryInfo(Folder).GetFiles("*.bin")
            .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxFiles);
        foreach (FileInfo file in old) file.Delete();
    }
}
