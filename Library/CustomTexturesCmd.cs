using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using static OcbTextureDumper;


public class CustomTexturesCmd : ConsoleCmdAbstract
{

    // ####################################################################
    // ####################################################################

    private static string info = "CustomTextures";
    public override string[] getCommands()
    {
        return new string[2] { info, "ct" };
    }

    public override bool IsExecuteOnClient => true;
    public override bool AllowedInMainMenu => true;

    public override string getDescription() => "Custom Textures";

    public override string getHelp() => "Custom Textures\n  ct dump <mesh> [id] [albedo|normal|moer|aost]\n  ct dump stop\n  ct shader [status|on|off|toggle|reload|load <bundle?asset>]\n  ct load shader [bundle?asset]\n  ct load texture <id> [unload|<albedo|normal|moer> <png>]\n";

    // ####################################################################
    // ####################################################################

    static public MeshDescription GetMesh(string name)
    {
        int index;
        switch (name)
        {
            case "opaque": index = MeshDescription.MESH_OPAQUE; break;
            case "terrain": index = MeshDescription.MESH_TERRAIN; break;
            case "grass": index = MeshDescription.MESH_GRASS; break;
            case "models": index = MeshDescription.MESH_MODELS; break;
            case "transparent": index = MeshDescription.MESH_TRANSPARENT; break;
            case "water": index = MeshDescription.MESH_WATER; break;
            case "decals": index = MeshDescription.MESH_DECALS; break;
            default:
                Log.Warning("[OcbCustomTextures] Invalid mesh {0}", name);
                return null;
        }

        if (MeshDescription.meshes == null ||
            (uint)index >= MeshDescription.meshes.Length)
        {
            Log.Warning("[OcbCustomTextures] Mesh {0} is not available", name);
            return null;
        }

        MeshDescription mesh = MeshDescription.meshes[index];
        if (mesh == null || mesh.textureAtlas == null)
        {
            Log.Warning("[OcbCustomTextures] Mesh atlas {0} is not available", name);
            return null;
        }
        return mesh;
    }

    // ####################################################################
    // ####################################################################

    // Seconds between progress messages
    public const float ProgressInterval = 2;

    static bool DumpRunning;
    static bool CancelDump;
    static bool DumpInvalidated;
    static string DumpName;
    static GameManager DumpOwner;

    internal static void NotifyAtlasChanged(string name)
    {
        if (DumpRunning && DumpName == name) DumpInvalidated = true;
    }

    static bool TextureUnchanged(Texture original, Texture current)
        => ReferenceEquals(original, current) &&
            (ReferenceEquals(original, null) || original != null);

    static Texture2DArray[] CapturePaintBanks(Texture texture, int channel)
    {
        if (!(texture is Texture2DArray array)) return new Texture2DArray[0];
        if (!PaintTextures.Ready || GameManager.Instance == null || GameManager.Instance.World == null)
            return new[] { array };
        Texture2DArray[] banks = PaintTextures.GetChannelBanks(array, channel);
        if (banks == null || banks.Length == 0 || !ReferenceEquals(banks[0], array))
            throw new InvalidOperationException("Block paint texture banks are unavailable.");
        foreach (Texture2DArray bank in banks)
            if (bank == null) throw new InvalidOperationException("A block paint texture bank was destroyed.");
        return banks;
    }

    static bool BanksUnchanged(Texture2DArray[] original, Texture texture, int channel)
    {
        Texture2DArray[] current = CapturePaintBanks(texture, channel);
        if (original.Length != current.Length) return false;
        for (int i = 0; i < original.Length; i++)
            if (!TextureUnchanged(original[i], current[i])) return false;
        return true;
    }

    static bool HasTerrainTexture(Texture texture)
    {
        if (ReferenceEquals(texture, null)) return false;
        if (texture == null)
            throw new InvalidOperationException("A terrain texture was destroyed during the dump.");
        return true;
    }

    public static IEnumerator RunDump(MeshDescription mesh, string name, GameManager owner,
        int id, string channel)
    {
        // Our grass atlases only hold the mips of the current texture quality,
        // so they are built again at full quality for the dump, and back after
        OcbTextureUtils.FullTextureQuality quality = null;
        bool rebuiltGrass = false;
        TextureDumpPipeline dump = null;
        float nextReport = 0;
        try
        {
            // Inside the try, so the finally restores the quality if this throws
            if (QualitySettings.globalTextureMipmapLimit > 0 && GrassTextures.HasCustomAtlas(mesh) && name == "grass")
            {
                quality = new OcbTextureUtils.FullTextureQuality();
                rebuiltGrass = true;
                GrassTextures.Rebuild();
            }
            TextureAtlas atlas = mesh.textureAtlas;
            Texture albedo = atlas.diffuseTexture;
            Texture normal = atlas.normalTexture;
            Texture specular = atlas.specularTexture;
            TextureAtlasTerrain terrain = atlas as TextureAtlasTerrain;
            Texture2D[] terrainAlbedo = terrain?.diffuse;
            Texture2D[] terrainNormal = terrain?.normal;
            Texture2D[] terrainSpecular = terrain?.specular;
            bool paint = name == "opaque";
            string label = paint ? "block paint" : name;
            Texture2DArray[][] banks;
            int bankSize;
            long total = 0;
            bool limited = false;
            try
            {
                banks = paint ? new[] {
                    CapturePaintBanks(albedo, 0), CapturePaintBanks(normal, 1), CapturePaintBanks(specular, 2)
                } : null;
                bankSize = paint && PaintTextures.Ready && PaintTextures.BankSize > 0
                    ? PaintTextures.BankSize : 0;
                var items = CreateDumpItems(mesh, name, banks, bankSize, id, channel);
                foreach (TextureDumpItem item in items)
                {
                    total += item.Outputs.Length;
                    if (OcbTextureUtils.MipLimit(item.Source) > 0) limited = true;
                }
                dump = new TextureDumpPipeline(items);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException)
            {
                Log.Error("[OcbCustomTextures] {0} dump could not start: {1}", name, ex.Message);
                yield break;
            }
            if (paint) Log.Out("[OcbCustomTextures] block paint dump: exporting {0} images", total);
            // Changing the limit reuploads all textures, so only if one misses mips
            if (quality == null && limited) quality = new OcbTextureUtils.FullTextureQuality();
            while (!CancelDump)
            {
                if (!ReferenceEquals(DumpOwner, owner) || owner != GameManager.Instance)
                {
                    Log.Warning("[OcbCustomTextures] Game manager changed; {0} dump stopped after {1} images", name, dump.Written);
                    yield break;
                }
                if (DumpInvalidated)
                {
                    Log.Warning("[OcbCustomTextures] {0} atlas changed; dump stopped after {1} images. Files already written remain.", name, dump.Written);
                    yield break;
                }
                bool banksChanged;
                try
                {
                    banksChanged = paint && (bankSize != (PaintTextures.Ready && PaintTextures.BankSize > 0
                        ? PaintTextures.BankSize : 0) ||
                        !BanksUnchanged(banks[0], atlas.diffuseTexture, 0) ||
                        !BanksUnchanged(banks[1], atlas.normalTexture, 1) ||
                        !BanksUnchanged(banks[2], atlas.specularTexture, 2));
                }
                catch (InvalidOperationException ex)
                {
                    Log.Warning("[OcbCustomTextures] {0} banks changed; dump stopped after {1} images: {2}", name, dump.Written, ex.Message);
                    yield break;
                }
                if (banksChanged || !ReferenceEquals(GetMesh(name), mesh) || !ReferenceEquals(mesh.textureAtlas, atlas) ||
                    !TextureUnchanged(albedo, atlas.diffuseTexture) ||
                    !TextureUnchanged(normal, atlas.normalTexture) ||
                    !TextureUnchanged(specular, atlas.specularTexture) ||
                    (terrain != null && (!ReferenceEquals(terrainAlbedo, terrain.diffuse) ||
                        !ReferenceEquals(terrainNormal, terrain.normal) ||
                        !ReferenceEquals(terrainSpecular, terrain.specular))))
                {
                    Log.Warning("[OcbCustomTextures] {0} atlas changed; dump stopped after {1} images", name, dump.Written);
                    yield break;
                }
                // Read this first, so a late failure cannot pass as completion
                bool finished = dump.Finished;
                if (dump.Error != null)
                {
                    Log.Error("[OcbCustomTextures] {0} dump failed after {1} images: {2}", name, dump.Written, dump.Error);
                    yield break;
                }
                if (finished)
                {
                    Log.Out("[OcbCustomTextures] {0} dump complete: {1}/{2} images written (100%)", label, dump.Written, total);
                    yield break;
                }
                try { dump.Update(); }
                catch (Exception ex)
                {
                    Log.Error("[OcbCustomTextures] {0} dump failed after {1} images: {2}", name, dump.Written, ex);
                    yield break;
                }
                if (Time.realtimeSinceStartup >= nextReport)
                {
                    // The first pass only starts the clock
                    if (nextReport > 0)
                        Log.Out("[OcbCustomTextures] {0} dump: {1}/{2} images written ({3}%)",
                            label, dump.Written, total, 100 * dump.Written / Math.Max(1, total));
                    nextReport = Time.realtimeSinceStartup + ProgressInterval;
                }
                yield return null;
            }
            // Let the workers finish the files they are currently writing
            dump.Stop();
            while (!dump.Idle) yield return null;
            Log.Out("[OcbCustomTextures] {0} dump stopped after {1} images", name, dump.Written);
        }
        finally
        {
            dump?.Stop();
            quality?.Dispose();
            if (rebuiltGrass) GrassTextures.Rebuild();
            if (ReferenceEquals(DumpOwner, owner))
            {
                DumpRunning = false;
                CancelDump = false;
                DumpInvalidated = false;
                DumpName = null;
                DumpOwner = null;
            }
        }
    }

    // Collect all textures to dump; `id` limits block paints to one mosaic
    public static List<TextureDumpItem> CreateDumpItems(MeshDescription mesh, string name,
        Texture2DArray[][] paintBanks, int bankSize, int id, string channel)
    {
        var path = "export/" + name;
        var items = new List<TextureDumpItem>();
        TextureAtlas atlas = mesh.textureAtlas;

        int first = 0, last = int.MaxValue;
        if (id >= 0)
        {
            var uvs = atlas.uvMapping;
            if (id >= uvs.Length || string.IsNullOrEmpty(uvs[id].textureName))
                throw new InvalidOperationException("Unknown texture ID " + id + ", see ct uvs " + name);
            first = uvs[id].index;
            last = first + Math.Max(1, uvs[id].blockW) * Math.Max(1, uvs[id].blockH) - 1;
            // Paints may leave out the block size, only the UV size is reliable
            if (name == "opaque" && PaintTextures.Ready)
            {
                CustomTexturesReload.Mosaic mosaic = CustomTexturesReload.GetMosaic(mesh, id);
                first = mosaic.First;
                last = first + mosaic.Count - 1;
            }
        }

        System.IO.Directory.CreateDirectory(path);

        void Add(Texture source, int slice, bool linear, params TextureDumpOutput[] outputs)
            => items.Add(new TextureDumpItem { Source = source, Slice = slice, Linear = linear, Outputs = outputs });
        TextureDumpOutput Output(string file, Func<Color[], Color[]> converter = null)
            => new TextureDumpOutput(path + "/" + file, converter);
        bool Wanted(string value) => channel == null || channel == value;

        if (atlas is TextureAtlasTerrain terrain)
        {
            if (terrain.diffuse == null || terrain.normal == null || terrain.specular == null)
                throw new InvalidOperationException("Terrain texture lists are unavailable.");
            void AddTerrain(Texture2D[] textures, string kind, bool linear, Func<Color[], Color[]> converter)
            {
                if (!Wanted(kind)) return;
                for (int i = 0; i < textures.Length; i++)
                    if (HasTerrainTexture(textures[i]))
                        Add(textures[i], 0, linear, Output("terrain." + i + "." + kind + ".png", converter));
            }
            AddTerrain(terrain.diffuse, "albedo", false, null);
            AddTerrain(terrain.normal, "normal", true, UnpackNormalPixels);
            AddTerrain(terrain.specular, "specular", true, null);
        }

        // Visit every wanted slice of a texture array channel
        void AddSlices(int index, Texture2DArray array, Action<Texture2DArray, int, int> add)
        {
            Texture2DArray[] banks = paintBanks == null ? new[] { array } : paintBanks[index];
            for (int b = 0; b < banks.Length; b++)
                for (int i = 0; i < banks[b].depth; i++)
                {
                    int slice = bankSize > 0 ? b * bankSize + i : i;
                    if (slice >= first && slice <= last) add(banks[b], i, slice);
                }
        }

        if (!Wanted("albedo")) { }
        else if (atlas.diffuseTexture is Texture2DArray albedo)
        {
            AddSlices(0, albedo, (bank, i, slice) =>
                Add(bank, i, false, Output("array." + slice + ".albedo.png")));
        }
        else if (atlas.diffuseTexture is Texture2D tex2d)
        {
            Add(tex2d, 0, false, Output("atlas.albedo.png"));
        }
        else if (atlas.diffuseTexture != null)
        {
            Log.Warning("[OcbCustomTextures] Albedo texture atlas has unknown type");
        }

        if (!Wanted("normal")) { }
        else if (atlas.normalTexture is Texture2DArray norm)
        {
            PaintNormalRanges ranges = name == "opaque" ? PaintNormalRanges.Get(norm) : null;
            AddSlices(1, norm, (bank, i, slice) =>
            {
                Func<Color[], Color[]> unpack = null;
                if (name == "opaque")
                {
                    Vector4 range = ranges != null ? ranges.Get(slice) : PaintNormalRanges.Identity;
                    unpack = bank.format == TextureFormat.BC5
                        ? new Func<Color[], Color[]>(pixels => UnpackNormalPixelsRG(pixels, range))
                        : UnpackNormalPixels;
                }
                Add(bank, i, true, Output("array." + slice + ".normal.png", unpack));
            });
        }
        else if (atlas.normalTexture is Texture2D tex2d)
        {
            Add(tex2d, 0, true, Output("atlas.normal.png", UnpackNormalPixels));
        }
        else if (atlas.normalTexture != null)
        {
            Log.Warning("[OcbCustomTextures] Normal texture atlas has unknown type");
        }

        if (!Wanted("specular")) { }
        else if (atlas.specularTexture is Texture2DArray spec)
        {
            AddSlices(2, spec, (bank, i, slice) =>
            {
                string file = "array." + slice;
                if (name == "opaque") Add(bank, i, true,
                    Output(file + ".metallic.png", ExtractRedChannel),
                    Output(file + ".occlusion.png", ExtractGreenChannel),
                    Output(file + ".emission.png", ExtractBlueChannel),
                    Output(file + ".roughness.png", ExtractAlphaChannel));
                else Add(bank, i, true, Output(file + ".specular.png"));
            });
        }
        else if (atlas.specularTexture is Texture2D tex2d)
        {
            Add(tex2d, 0, true, Output(name == "grass" ? "atlas.aost.png" : "atlas.specular.png"));
        }
        else if (atlas.specularTexture != null)
        {
            Log.Warning("[OcbCustomTextures] Specular texture atlas has unknown type");
        }

        return items;
    }

    // ####################################################################
    // ####################################################################

    public static Coroutine GrassHelperRunner = null;
    public static GameManager GrassHelperOwner = null;

    public static void StopGrassHelper()
    {
        if (GrassHelperRunner != null && GrassHelperOwner != null)
            GrassHelperOwner.StopCoroutine(GrassHelperRunner);
        GrassHelperRunner = null;
        GrassHelperOwner = null;
        HelperGrassTextures.Stop();
    }

    /// <summary>Stops the grass helper, so its tile is not built into the next world's grass.</summary>
    [HarmonyLib.HarmonyPatch(typeof(GameManager), nameof(GameManager.SaveAndCleanupWorld))]
    static class SaveAndCleanupWorldPatch
    {
        static void Prefix() => StopGrassHelper();
    }

    public static void ExecuteDump(List<string> _params)
    {
        if (DumpRunning && (DumpOwner == null || DumpOwner != GameManager.Instance))
        {
            DumpRunning = false;
            CancelDump = false;
            DumpInvalidated = false;
            DumpName = null;
            DumpOwner = null;
        }
        string name = _params[1];
        if (name == "stop" && _params.Count == 2)
        {
            if (DumpRunning) CancelDump = true;
            else Log.Warning("[OcbCustomTextures] No texture dump is running");
            return;
        }
        if (DumpRunning)
        {
            Log.Warning("[OcbCustomTextures] A texture dump is already running; use ct dump stop to cancel it");
            return;
        }
        int id = -1;
        string channel = null;
        for (int i = 2; i < _params.Count; i++)
        {
            string value = _params[i].ToLowerInvariant();
            value = value == "diffuse" ? "albedo" : value == "moer" || value == "aost" ? "specular" : value;
            if (id < 0 && name == "opaque" && int.TryParse(value,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int number)) id = number;
            else if (channel == null && (value == "albedo" || value == "normal" || value == "specular")) channel = value;
            else
            {
                Log.Warning("[OcbCustomTextures] Use ct dump <mesh> [albedo|normal|moer|aost], a texture ID only with opaque");
                return;
            }
        }
        MeshDescription mesh = GetMesh(name);
        if (mesh == null) return;
        if (GameManager.Instance == null)
        {
            Log.Warning("[OcbCustomTextures] Cannot dump textures without a game manager");
            return;
        }
        DumpOwner = GameManager.Instance;
        DumpName = name;
        DumpInvalidated = false;
        DumpRunning = true;
        Log.Out("[OcbCustomTextures] Starting {0} dump in export/{0}; use ct dump stop to cancel", name);
        try { DumpOwner.StartCoroutine(RunDump(mesh, name, DumpOwner, id, channel)); }
        catch
        {
            DumpRunning = false;
            CancelDump = false;
            DumpInvalidated = false;
            DumpName = null;
            DumpOwner = null;
            throw;
        }
    }

    public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
    {

        if (_params.Count > 0 && _params[0] == "load")
        {
            CustomTexturesReload.Execute(_params);
            return;
        }
        if (_params.Count == 1 && _params[0] == "test")
        {

            // GrassTextures.PostProcessGrass();

        }
        else if (_params.Count >= 2 && _params.Count <= 4 && _params[0] == "dump")
        {
            ExecuteDump(_params);
        }
        else if (_params.Count == 1 && _params[0] == "shader")
        {
            PaintShader.ExecuteCommand("status");
        }
        else if (_params.Count == 2)
        {
            switch (_params[0])
            {
                case "shader":
                    PaintShader.ExecuteCommand(_params[1]);
                    break;
                case "uvs":
                    MeshDescription uvMesh = GetMesh(_params[1]);
                    if (uvMesh == null) break;
                    var uvs = uvMesh.textureAtlas.uvMapping;
                    for (var i = 0; i < uvs.Length; i++)
                    {
                        if (string.IsNullOrEmpty(uvs[i].textureName)) continue;
                        Log.Out("{0}: {1} {2}", i, uvs[i].textureName, uvs[i].ToString());
                    }
                    Log.Out("With maximum size of {0}", uvs.Length);
                    break;
                default:
                    Log.Warning("Unknown command " + _params[0]);
                    break;
            }
        }
        else if (_params.Count == 3 && _params[0] == "shader" &&
            _params[1] == "load")
        {
            PaintShader.ExecuteCommand("load", _params[2]);
        }
        else if (_params.Count == 4)
        {
            switch (_params[0])
            {
                // Use `ct dump grass` to check the generate atlas
                // Then see which index in the "grid" you want to patch
                // Use `ct dump grass` again to see if you got it right

                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower01 5 3
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower02 5 4
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower03 5 5
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower04 5 6
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower05 6 0
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower06 6 1
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower07 6 2
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower08 6 3
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Flowers/flower09 6 4

                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/tomato.grown 6 5
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/tomato.small 6 6
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/wheat.grown 7 0
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/wheat.small 7 1
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/onion.grown 7 2
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/onion.small 7 3
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/cabbage.grown 7 4
                // ct grasshelper Mods/OcbCustomTexturesPlants/UnityPlants/Assets/Plants/cabbage.small 7 5

                case "grasshelper":
                    GameManager grassOwner = GameManager.Instance;
                    if (GrassHelperRunner != null && !ReferenceEquals(grassOwner, GrassHelperOwner))
                        StopGrassHelper();
                    if (grassOwner == null)
                    {
                        Log.Warning("[OcbCustomTextures] Cannot run grass helper without a game manager");
                        break;
                    }
                    if (GrassHelperRunner == null)
                    {
                        Log.Out("Start Develop Watcher");
                        if (!int.TryParse(_params[2], System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out int first) ||
                            !int.TryParse(_params[3], System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out int second))
                        {
                            Log.Error("[OcbCustomTextures] Grass helper coordinates must be integers.");
                            break;
                        }
                        GrassHelperOwner = grassOwner;
                        GrassHelperRunner = grassOwner.StartCoroutine(HelperGrassTextures
                            .StartGrassHelper(_params[1], first, second));
                    }
                    else
                    {
                        Log.Out("Stop Develop Watcher");
                        Log.Out("Execute again to start");
                        StopGrassHelper();
                    }
                    break;
                default:
                    Log.Warning("Unknown command " + _params[0]);
                    break;
            }
        }

        else
        {
            Log.Warning("Invalid `ct` command");
        }

    }

    // ####################################################################
    // ####################################################################

}
