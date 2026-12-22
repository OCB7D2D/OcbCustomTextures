using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;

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

    static NameIdMapping mapping;
    static string mappingPath;
    static bool receivedFromServer;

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
        mapping = loaded;
        mappingPath = path;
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
        => mapping != null && mapping.GetNameForId(paintId) != null;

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

    /// <summary>Gets the configured name mapped to a paint ID.</summary>
    /// <param name="paintId">The paint ID to look up.</param>
    /// <returns>The mapped name, or <see langword="null"/> when no mapping exists.</returns>
    internal static string GetNameForId(int paintId)
        => mapping == null ? null : mapping.GetNameForId(paintId);

    internal static bool IsCustomPaintName(string name)
        => name != null && name.StartsWith(PaintNamePrefix, StringComparison.Ordinal);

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
        lock (current)
        {
            EnsureNoPendingSave(path);
            if (!current.isDirty) return;
            bool saved = false;
            try
            {
                byte[] data = current.SaveToArray();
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
                bool exists = SdFile.Exists(path);
                if (exists) SdFile.Copy(path, path + ".bak", true);
                if (SaveDataUtils.TryGetManagedPath(path, out SaveDataManagedPath _))
                {
                    SdFile.Copy(pending, path, true);
                    SdFile.Delete(pending);
                }
                else if (exists)
                    File.Replace(pending, path, null);
                else
                    File.Move(pending, path);
                saved = true;
            }
            finally { if (!saved) current.isDirty = true; }
        }
    }

    static void SendToClient(ClientInfo client)
    {
        NameIdMapping current = mapping;
        if (client == null || current == null) return;
        byte[] data;
        lock (current)
        {
            // The game's SaveToArray clears the mapping's dirty flag.
            bool wasDirty = current.isDirty;
            try { data = current.SaveToArray(); }
            finally { if (wasDirty) current.isDirty = true; }
        }
        client.SendPackage((NetPackage)NetPackageManager.GetPackage<NetPackageIdMapping>()
            .Setup("paints", data));
    }

    static void ReceiveFromServer(byte[] data)
    {
        ValidateMapping(data, "server");
        NameIdMapping serverMapping = new NameIdMapping(null,
            ExtendedPaintIds.PaintIdCapacity);
        if (!serverMapping.LoadFromArray(data))
            throw new InvalidOperationException(
                "Could not load paint ID mapping received from the server.");
        mapping = serverMapping;
        mappingPath = null;
        receivedFromServer = true;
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
