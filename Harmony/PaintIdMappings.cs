using HarmonyLib;
using System;
using System.IO;

internal static class PaintIdMappings
{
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

        string path = Block.nameIdMapping == null ? null :
            Path.Combine(GameIO.GetSaveGameDir(), MappingFileName);
        if (mapping != null && string.Equals(path, mappingPath,
            StringComparison.Ordinal)) return;

        mappingPath = path;
        mapping = new NameIdMapping(path, ExtendedPaintIds.PaintIdCapacity);
        if (path != null && SdFile.Exists(path) && !mapping.LoadFromFile())
            throw new InvalidOperationException(
                "Could not load paint ID mappings from " + path + ".");
    }

    internal static bool IsReserved(int paintId)
        => mapping != null && mapping.GetNameForId(paintId) != null;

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

    internal static string GetNameForId(int paintId)
        => mapping == null ? null : mapping.GetNameForId(paintId);

    internal static bool IsCustomPaintName(string name)
        => name != null && name.StartsWith(PaintNamePrefix, StringComparison.Ordinal);

    internal static void Save()
    {
        if (mapping == null || string.IsNullOrEmpty(mappingPath) ||
            receivedFromServer || IsClient) return;
        mapping.SaveIfDirty(false);
    }

    static void SendToClient(ClientInfo client)
    {
        if (client == null || mapping == null) return;
        client.SendPackage((NetPackage)NetPackageManager.GetPackage<NetPackageIdMapping>()
            .Setup("paints", mapping.SaveToArray()));
    }

    static void ReceiveFromServer(byte[] data)
    {
        NameIdMapping serverMapping = new NameIdMapping(null,
            ExtendedPaintIds.PaintIdCapacity);
        if (!serverMapping.LoadFromArray(data))
            throw new InvalidOperationException(
                "Could not load paint ID mapping received from the server.");
        mapping = serverMapping;
        mappingPath = null;
        receivedFromServer = true;
    }

    [HarmonyPatch(typeof(WorldStaticData), "SendXmlsToClient")]
    static class SendXmlsToClientPatch
    {
        static void Prefix(ClientInfo _cInfo) => SendToClient(_cInfo);
    }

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
