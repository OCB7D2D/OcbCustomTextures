using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

/// <summary>
/// Maintains stable custom-paint IDs and synchronizes their mapping with clients.
/// </summary>
internal static class PaintIdMappings
{
    // ####################################################################
    // Load and validate persisted paint-ID mappings
    // ####################################################################

    const string MappingFileName = "paintmappings.nim";
    const string PaintNamePrefix = "OcbCustomTextures:";
    public const string PrefabPaintMappingSuffix = ".paints.nim";

    static NameIdMapping mapping;
    static string mappingPath;
    static bool receivedFromServer;
    // Prefabs are also loaded by the chunk generation thread, so every use of
    // `mapping` takes this lock
    static readonly object AllocationLock = new object();
    // Prefabs that lost custom paints on loading, with the names of those paints
    static readonly ConditionalWeakTable<Prefab, string> LostPaints = new ConditionalWeakTable<Prefab, string>();

    static bool IsClient
    {
        get
        {
            ConnectionManager connection = SingletonMonoBehaviour<ConnectionManager>.Instance;
            return connection != null && connection.IsClient;
        }
    }

    internal static void PrepareForLoad()
    {
        if (IsClient)
        {
            if (!receivedFromServer && mapping == null)
                mapping = new NameIdMapping(null, ExtendedPaintIds.PaintIdCapacity);
            return;
        }

        if (receivedFromServer)
        {
            receivedFromServer = false;
            mapping = null;
            mappingPath = null;
        }

        string world = GamePrefs.GetString(EnumGamePrefs.GameWorld);
        bool editor = world == "Empty" && GamePrefs.GetString(EnumGamePrefs.GameMode) == GameModeEditWorld.TypeName &&
            GamePrefs.GetString(EnumGamePrefs.GameName) == "PrefabEditor";
        string path = editor || world == "Playtesting"
            ? Path.Combine(GameIO.GetSaveGameDir("Empty", "PrefabEditor", Platform.UserDataStorageType.DeviceLocal), MappingFileName)
            : Block.nameIdMapping == null ? null : Path.Combine(GameIO.GetSaveGameDir(), MappingFileName);
        if (path != null) EnsureNoPendingSave(path);
        if (mapping != null && string.Equals(path, mappingPath,
            StringComparison.Ordinal)) return;

        var loaded = new NameIdMapping(path, ExtendedPaintIds.PaintIdCapacity);
        if (path != null && SdFile.Exists(path))
        {
            byte[] data = SdFile.ReadAllBytes(path);
            ValidateMapping(data, path);
            if (!loaded.LoadFromArray(data))
                throw new InvalidOperationException(
                    "Could not load paint ID mappings from " + path + ".");
        }
        lock (AllocationLock)
        {
            mapping = loaded;
            mappingPath = path;
        }
    }

    static void ValidateMapping(byte[] data, string source)
    {
        if (data == null) throw new InvalidDataException("Missing paint ID mapping: " + source);
        try
        {
            using (var stream = new MemoryStream(data, false))
            using (var reader = new BinaryReader(stream))
            {
                int version = reader.ReadInt32();
                int count = reader.ReadInt32();
                if (version != NameIdMapping.FILE_VERSION || count < 0 ||
                    count > ExtendedPaintIds.PaintIdCapacity)
                    throw new InvalidDataException("Invalid paint ID mapping header: " + source);
                var ids = new HashSet<int>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    int id = reader.ReadInt32();
                    string name = reader.ReadString();
                    if (id < 0 || id >= ExtendedPaintIds.PaintIdCapacity ||
                        !ids.Add(id) || !names.Add(name))
                        throw new InvalidDataException("Invalid or duplicate paint ID mapping entry: " + source);
                }
                if (stream.Position != stream.Length)
                    throw new InvalidDataException("Unexpected trailing paint ID mapping data: " + source);
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated paint ID mapping: " + source, ex);
        }
    }

    // ####################################################################
    // Query and allocate stable custom-paint IDs
    // ####################################################################

    internal static bool IsReserved(int paintId)
    {
        lock (AllocationLock) return mapping != null && mapping.GetNameForId(paintId) != null;
    }

    /// <summary>
    /// Returns the stable ID for a configured paint, allocating one when
    /// authoritative.
    /// </summary>
    /// <param name="configId">The custom paint configuration identifier.</param>
    /// <param name="getFreePaintId">Provides an unused ID when the mapping has no entry.</param>
    /// <returns>The stable paint ID assigned to the configuration.</returns>
    /// <exception cref="InvalidOperationException">
    /// The mapping is unavailable or a client lacks the server mapping.
    /// </exception>
    internal static int GetOrAllocatePaintId(string configId,
        Func<int> getFreePaintId)
    {
        lock (AllocationLock)
        {
            if (mapping == null)
                throw new InvalidOperationException("Paint ID mapping is not initialized.");

            string name = PaintNamePrefix + configId;
            int paintId = mapping.GetIdForName(name);
            if (paintId >= 0)
            {
                if (paintId == 0 || paintId >= ExtendedPaintIds.PaintIdCapacity)
                    throw new InvalidOperationException(string.Format(
                        "Custom paint '{0}' has an invalid mapped ID {1}.", configId, paintId));
                return paintId;
            }

            if (receivedFromServer)
                throw new InvalidOperationException(string.Format(
                    "Custom paint '{0}' is missing from the server paint ID mapping.", configId));

            paintId = getFreePaintId();
            mapping.AddMapping(paintId, name);
            return paintId;
        }
    }

    /// <summary>Gets the configured name mapped to a paint ID.</summary>
    /// <param name="paintId">The paint ID to look up.</param>
    /// <returns>The mapped name, or <see langword="null"/> when no mapping exists.</returns>
    internal static string GetNameForId(int paintId)
    {
        lock (AllocationLock) return mapping == null ? null : mapping.GetNameForId(paintId);
    }

    internal static bool IsCustomPaintName(string name)
        => name != null && name.StartsWith(PaintNamePrefix, StringComparison.Ordinal);

    public static int GetFreePrefabPaintId()
    {
        int limit = Math.Min(BlockTextureData.list == null
            ? 0 : BlockTextureData.list.Length,
            ExtendedPaintIds.PaintIdCapacity);
        for (int paintId = 1; paintId < limit; paintId++)
            if (BlockTextureData.list[paintId] == null && !IsReserved(paintId))
                return paintId;
        return -1;
    }

    /// <summary>Finds or reserves the destination ID for a mapped prefab paint name.</summary>
    public static int TryGetOrAllocateMappedName(string name)
    {
        if (mapping == null || !IsCustomPaintName(name)) return -1;
        int paintId = mapping.GetIdForName(name);
        if (paintId >= 0)
        {
            if (paintId == 0 || paintId >= ExtendedPaintIds.PaintIdCapacity)
                throw new InvalidOperationException(string.Format(
                    "Custom paint '{0}' has an invalid mapped ID {1}.", name, paintId));
            return paintId;
        }
        if (receivedFromServer) return -1;

        paintId = GetFreePrefabPaintId();
        if (paintId < 0) return -1;
        mapping.AddMapping(paintId, name);
        return paintId;
    }

    // ####################################################################
    // Export and import prefab paint mappings
    // ####################################################################

    public static void WritePrefabPaintMapping(Prefab prefab, string path)
    {
        if (prefab == null || string.IsNullOrEmpty(path)) return;
        var sidecar = new NameIdMapping(path, ExtendedPaintIds.PaintIdCapacity);
        lock (AllocationLock)
        {
            // Outside a world, prefabs are loaded with their stored IDs, so an
            // existing sidecar still describes them
            if (mapping == null) return;
            for (int x = 0; x < prefab.size.x; x++)
                for (int z = 0; z < prefab.size.z; z++)
                    for (int y = 0; y < prefab.size.y; y++)
                    {
                        TextureFullArray texture = prefab.GetTexture(x, y, z);
                        for (int face = 0; face < 6; face++)
                        {
                            int paintId = ExtendedPaintIds.GetPaintId(texture[0], face);
                            string name = GetNameForId(paintId);
                            if (IsCustomPaintName(name))
                                sidecar.AddMapping(paintId, name);
                        }
                    }
        }

        string directory = Path.GetDirectoryName(path);
        if (!SdDirectory.Exists(directory)) SdDirectory.CreateDirectory(directory);
        byte[] data = sidecar.SaveToArray();
        // Never leave a truncated file behind
        string pending = path + ".tmp";
        try
        {
            using (Stream stream = SdFile.Open(pending, FileMode.Create,
                FileAccess.Write, FileShare.Read))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush();
                if (stream is FileStream fileStream) fileStream.Flush(true);
            }
            ReplaceFile(pending, path);
        }
        finally { if (SdFile.Exists(pending)) SdFile.Delete(pending); }
    }

    /// <summary>Moves a completely written file into place.</summary>
    static void ReplaceFile(string pending, string path)
    {
        if (SaveDataUtils.TryGetManagedPath(path, out SaveDataManagedPath _))
        {
            SdFile.Copy(pending, path, true);
            SdFile.Delete(pending);
        }
        else if (SdFile.Exists(path))
            File.Replace(pending, path, null);
        else
            File.Move(pending, path);
    }

    /// <summary>Whether the paints of a prefab can be translated, if it has a mapping at all.</summary>
    public static bool CanReadPrefabMapping(string path)
        => mapping == null || !SdFile.Exists(path) ||
            new NameIdMapping(path, ExtendedPaintIds.PaintIdCapacity).LoadFromFile();

    public static bool RemapPrefabPaintMapping(Prefab prefab, string path)
    {
        if (prefab == null || string.IsNullOrEmpty(path) ||
            !SdFile.Exists(path)) return true;
        // Nothing to translate to yet, so keep the stored IDs
        if (mapping == null) return true;

        var sidecar = new NameIdMapping(path,
            ExtendedPaintIds.PaintIdCapacity);
        if (!sidecar.LoadFromFile())
        {
            Log.Error("[OcbCustomTextures] Could not read prefab paint mapping {0}, custom paints may be wrong.", path);
            return false;
        }

        var translations = new Dictionary<int, int>();
        bool reserved = false;
        lock (AllocationLock)
        {
            // The world may have closed since the check above
            if (mapping == null) return true;
            var iterator = sidecar.NamesToIdsIterator;
            while (iterator.MoveNext())
            {
                KeyValuePair<string, int> entry = iterator.Current;
                if (entry.Value <= 0 || entry.Value >= ExtendedPaintIds.PaintIdCapacity ||
                    !IsCustomPaintName(entry.Key))
                {
                    Log.Warning("[OcbCustomTextures] Ignoring invalid prefab paint mapping entry '{0}' ({1}).",
                        entry.Key, entry.Value);
                    continue;
                }
                bool known = mapping.GetIdForName(entry.Key) >= 0;
                int targetId = TryGetOrAllocateMappedName(entry.Key);
                if (!known && targetId >= 0) reserved = true;
                translations[entry.Value] = targetId;
            }
            // Must exist before any block can use the new IDs
            if (reserved) PaintTextures.AddLateMissingPaints();
        }
        if (reserved)
        {
            // Saves a file and sends packages
            if (ThreadManager.IsMainThread()) Publish();
            else ThreadManager.AddSingleTaskMainThread("OcbCustomTextures.PublishPaintIds", Publish);
        }
        var lost = new SortedSet<string>(StringComparer.Ordinal);

        for (int x = 0; x < prefab.size.x; x++)
            for (int z = 0; z < prefab.size.z; z++)
                for (int y = 0; y < prefab.size.y; y++)
                {
                    TextureFullArray texture = prefab.GetTexture(x, y, z);
                    long before = texture[0];
                    long after = before;
                    for (int face = 0; face < 6; face++)
                    {
                        int paintId = ExtendedPaintIds.GetPaintId(before, face);
                        if (!translations.TryGetValue(paintId, out int targetId)) continue;
                        if (targetId < 0) lost.Add(sidecar.GetNameForId(paintId).Substring(PaintNamePrefix.Length));
                        after = ExtendedPaintIds.SetPaintId(after,
                            (BlockFace)face, targetId < 0 ? 0 : targetId);
                    }
                    if (after == before) continue;
                    texture[0] = after;
                    prefab.SetTexture(x, y, z, texture);
                }
        if (lost.Count > 0)
        {
            string names = string.Join(", ", lost);
            LostPaints.Remove(prefab);
            LostPaints.Add(prefab, names);
            // The server's world has the right paints, whatever we load here
            if (receivedFromServer)
                Log.Warning("[OcbCustomTextures] The server has no ID for custom paints of prefab {0}: {1}", path, names);
            else Log.Error("[OcbCustomTextures] All {0} paint IDs are in use, so prefab {1} is missing these custom paints: {2}",
                ExtendedPaintIds.PaintIdCapacity - 1, path, names);
        }
        return true;
    }

    /// <summary>Refuses to save a prefab that lost paints on loading, which would erase them for good.</summary>
    public static bool CanSavePrefab(Prefab prefab, PathAbstractions.AbstractedLocation location)
    {
        if (!LostPaints.TryGetValue(prefab, out string names)) return true;
        Log.Error("[OcbCustomTextures] Prefab {0} is not saved, because it would lose these custom paints: {1}", location, names);
        return false;
    }

    public static void LogUnreadableMapping(PathAbstractions.AbstractedLocation location)
        => Log.Error("[OcbCustomTextures] Prefab {0} is not loaded. Restore its {1} file, or delete it to keep the stored paint IDs.",
            location, PrefabPaintMappingSuffix);

    /// <summary>Remaps exported custom paint IDs after a prefab load completes.</summary>
    [HarmonyPatch(typeof(Prefab), nameof(Prefab.Load),
        new Type[] {
            typeof(PathAbstractions.AbstractedLocation), typeof(bool), typeof(bool),
            typeof(bool), typeof(bool)
        })]
    public static class PrefabLoadPaintMappingPatch
    {
        public static void Postfix(Prefab __instance,
            PathAbstractions.AbstractedLocation _location,
            ref bool __result)
        {
            if (!__result || RemapPrefabPaintMapping(__instance,
                _location.FullPathNoExtension + PrefabPaintMappingSuffix)) return;
            // Saving would store the wrong paint names for good. While playing,
            // wrong paints are better than a missing building.
            PrefabEditModeManager editor = PrefabEditModeManager.Instance;
            if (editor == null || !editor.IsActive()) return;
            LogUnreadableMapping(_location);
            __result = false;
        }
    }

    // ####################################################################
    // Persist and synchronize mappings with connected clients
    // ####################################################################

    static void EnsureNoPendingSave(string path)
    {
        string pending = path + ".tmp";
        if (SdFile.Exists(pending))
            throw new InvalidOperationException(
                "An unfinished paint ID mapping save requires recovery: " + pending);
    }

    /// <summary>Persists the dirty mapping on the authoritative server.</summary>
    internal static void Save()
    {
        NameIdMapping current = mapping;
        string path = mappingPath;
        if (current == null || string.IsNullOrEmpty(path) ||
            receivedFromServer || IsClient) return;
        EnsureNoPendingSave(path);
        byte[] data;
        // Only serializing needs the lock, so prefab loads don't wait for the disk
        lock (AllocationLock)
        {
            if (!current.isDirty) return;
            data = current.SaveToArray();
        }
        bool saved = false;
        try
        {
            string directory = Path.GetDirectoryName(path);
            if (!SdDirectory.Exists(directory)) SdDirectory.CreateDirectory(directory);
            string pending = path + ".tmp";
            using (Stream stream = SdFile.Open(pending, FileMode.CreateNew,
                FileAccess.Write, FileShare.Read))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush();
                if (stream is FileStream fileStream) fileStream.Flush(true);
            }
            if (SdFile.Exists(path)) SdFile.Copy(path, path + ".bak", true);
            ReplaceFile(pending, path);
            saved = true;
        }
        finally { if (!saved) lock (AllocationLock) current.isDirty = true; }
    }

    static void SendToClient(ClientInfo client)
    {
        NameIdMapping current = mapping;
        if (client == null || current == null) return;
        byte[] data;
        lock (AllocationLock)
        {
            // The game's SaveToArray clears the mapping's dirty flag.
            bool wasDirty = current.isDirty;
            try { data = current.SaveToArray(); }
            finally { if (wasDirty) current.isDirty = true; }
        }
        client.SendPackage((NetPackage)NetPackageManager.GetPackage<NetPackageIdMapping>()
            .Setup("paints", data));
    }

    /// <summary>
    /// Persists IDs reserved after the world was loaded and sends them to the
    /// connected clients.
    /// </summary>
    static void Publish()
    {
        try
        {
            Save();
        }
        catch (Exception error)
        {
            // The IDs stay dirty, so a later save can still write them
            Log.Error("[OcbCustomTextures] Could not save paint ID mappings: {0}", error);
        }
        ConnectionManager connection = SingletonMonoBehaviour<ConnectionManager>.Instance;
        if (connection == null || !connection.IsServer || connection.Clients == null) return;
        foreach (ClientInfo client in connection.Clients.List)
            if (client.loginDone) SendToClient(client);
    }

    static void ReceiveFromServer(byte[] data)
    {
        ValidateMapping(data, "server");
        NameIdMapping serverMapping = new NameIdMapping(null,
            ExtendedPaintIds.PaintIdCapacity);
        if (!serverMapping.LoadFromArray(data))
            throw new InvalidOperationException(
                "Could not load paint ID mapping received from the server.");
        lock (AllocationLock)
        {
            mapping = serverMapping;
            mappingPath = null;
            receivedFromServer = true;
            // The server also sends IDs it reserved while we are playing
            PaintTextures.AddLateMissingPaints();
        }
    }

    /// <summary>
    /// Forgets the world's mapping, so prefabs loaded outside a world, e.g. by
    /// world generation, keep their IDs instead of reserving them in it.
    /// </summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.SaveAndCleanupWorld))]
    static class SaveAndCleanupWorldPatch
    {
        static void Postfix()
        {
            try { Save(); }
            catch (Exception error)
            {
                Log.Error("[OcbCustomTextures] Could not save paint ID mappings: {0}", error);
            }
            lock (AllocationLock)
            {
                mapping = null;
                mappingPath = null;
                receivedFromServer = false;
            }
        }
    }

    /// <summary>Sends the authoritative stable paint-ID mapping before clients receive world XML that refers to it.</summary>
    [HarmonyPatch(typeof(WorldStaticData), "SendXmlsToClient")]
    static class SendXmlsToClientPatch
    {
        static void Prefix(ClientInfo _cInfo) => SendToClient(_cInfo);
    }

    /// <summary>Consumes the dedicated paint mapping package and installs it before client paint configuration resolves.</summary>
    [HarmonyPatch(typeof(GameManager), "IdMappingReceived")]
    static class IdMappingReceivedPatch
    {
        static bool Prefix(string _name, byte[] _data)
        {
            if (_name != "paints") return true;
            ReceiveFromServer(_data);
            return false;
        }
    }
}
