using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Emit;
using System.Xml.Linq;
using HarmonyLib;
using UnityEngine;

/// <summary>
/// Stages prefab-editor writes and guards asynchronous editor operations so
/// failed saves remain recoverable and unsaved edits are not silently replaced.
/// </summary>
internal static class PrefabEditorSafety
{
    const string RecoveryPrefix = ".ocb-prefab-save-";
    const string StatusFile = ".ocb-status";

    internal static bool IsRecoveryDirectory(string path)
        => Path.GetFileName(path.TrimEnd('\\', '/')).StartsWith(RecoveryPrefix, StringComparison.Ordinal);

    internal static bool IsRecoveryPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (string part in path.Split('\\', '/'))
            if (part.StartsWith(RecoveryPrefix, StringComparison.Ordinal)) return true;
        return false;
    }

    static void EnsureNoPendingSave(PathAbstractions.AbstractedLocation location)
    {
        if (!SdDirectory.Exists(location.Folder)) return;
        foreach (string directory in SdDirectory.GetDirectories(location.Folder))
        {
            if (!IsRecoveryDirectory(directory)) continue;
            string prefix = Path.Combine(directory, location.FileNameNoExtension);
            if (!SdFile.Exists(prefix + ".ocb-intent") &&
                !SdFile.Exists(prefix + location.Extension) &&
                !SdFile.Exists(prefix + location.Extension + ".ocb-backup") &&
                !SdFile.Exists(prefix + ".xml") &&
                !SdFile.Exists(prefix + ".xml.ocb-backup") &&
                !SdFile.Exists(prefix + ".blocks.nim") &&
                !SdFile.Exists(prefix + ".blocks.nim.ocb-backup") &&
                !SdFile.Exists(prefix + PaintIdMappings.PrefabPaintMappingSuffix) &&
                !SdFile.Exists(prefix + PaintIdMappings.PrefabPaintMappingSuffix + ".ocb-backup") &&
                !SdFile.Exists(prefix + ".ins") &&
                !SdFile.Exists(prefix + ".ins.ocb-backup") &&
                !SdFile.Exists(prefix + "_signs.xml") &&
                !SdFile.Exists(prefix + "_signs.xml.ocb-backup")) continue;
            string status = Path.Combine(directory, StatusFile);
            string value = SdFile.Exists(status) ? SdFile.ReadAllText(status) : null;
            if (value != "committed" && value != "rolled-back")
                throw new IOException("An interrupted prefab save requires recovery: " + directory);
        }
    }

    static void WriteMarker(string path, string value)
    {
        using (Stream stream = SdFile.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(value);
            writer.Flush();
            stream.Flush();
            if (stream is FileStream fileStream) fileStream.Flush(true);
        }
    }

    static void FlushFile(string path)
    {
        using (Stream stream = SdFile.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            stream.Flush();
            if (stream is FileStream fileStream) fileStream.Flush(true);
        }
    }

    /// <summary>Describes one staged prefab file, its final destination, and its rollback backup.</summary>
    sealed class SaveFile
    {
        internal string Source;
        internal string Destination;
        internal string Backup;
        internal bool OriginalExists;
        internal bool Remove;
    }

    /// <summary>Stages related prefab files together and either publishes the complete set or preserves recovery data.</summary>
    sealed class SaveTransaction
    {
        internal readonly string Directory;
        internal readonly PathAbstractions.AbstractedLocation Original;
        internal readonly PathAbstractions.AbstractedLocation Staged;
        internal readonly bool CreateMapping;
        internal bool KeepFiles;

        internal SaveTransaction(PathAbstractions.AbstractedLocation location,
            bool createMapping)
        {
            Original = location;
            CreateMapping = createMapping;
            EnsureNoPendingSave(location);
            Directory = Path.Combine(location.Folder,
                RecoveryPrefix + Guid.NewGuid().ToString("N"));
            SdDirectory.CreateDirectory(Directory);
            WriteMarker(Path.Combine(Directory, location.FileNameNoExtension + ".ocb-intent"), "1");
            Staged = new PathAbstractions.AbstractedLocation(location.Type,
                location.Name, Directory, location.RelativePath,
                location.FileNameNoExtension, location.Extension,
                location.IsFolder, location.ContainingMod);
        }

        SaveFile FileFor(string suffix, bool remove = false)
        {
            string source = Staged.FullPathNoExtension + suffix;
            return new SaveFile
            {
                Source = source,
                Destination = Original.FullPathNoExtension + suffix,
                Backup = source + ".ocb-backup",
                Remove = remove
            };
        }

        /// <summary>Validates staged prefab assets and commits the data files as one recoverable transaction.</summary>
        internal void Commit(Prefab prefab)
        {
            var files = new List<SaveFile> { FileFor(Original.Extension), FileFor(".xml") };
            RequireFile(files[0].Source);
            RequireXml(files[1].Source);
            if (CreateMapping)
            {
                SaveFile mapping = FileFor(".blocks.nim");
                var loaded = new NameIdMapping(mapping.Source, Block.MAX_BLOCKS);
                if (!loaded.LoadFromFile())
                    throw new IOException("The staged prefab block mapping could not be read.");
                for (int x = 0; x < prefab.size.x; x++)
                    for (int z = 0; z < prefab.size.z; z++)
                        for (int y = 0; y < prefab.size.y; y++)
                        {
                            Block block = prefab.GetBlock(x, y, z).Block;
                            if (block == null || loaded.GetNameForId(block.blockID) != block.GetBlockName())
                                throw new IOException("The staged prefab block mapping is incomplete.");
                        }
                files.Add(mapping);

                SaveFile paintMapping = FileFor(PaintIdMappings.PrefabPaintMappingSuffix);
                if (!SdFile.Exists(paintMapping.Source))
                    throw new IOException("The staged prefab paint mapping could not be found.");
                RequireFile(paintMapping.Source);
                files.Add(paintMapping);
            }
            else
            {
                files.Add(FileFor(PaintIdMappings.PrefabPaintMappingSuffix, true));
            }
            SaveFile inside = FileFor(".ins", !prefab.IsCullThisPrefab());
            if (!inside.Remove) RequireInsideData(inside.Source);
            files.Add(inside);
            SaveFile signs = FileFor("_signs.xml");
            if (SdFile.Exists(signs.Source))
            {
                RequireXml(signs.Source);
                files.Add(signs);
            }
            CommitFiles(files);
        }

        /// <summary>Publishes a staged XML-only edit while retaining the same rollback guarantees as a full save.</summary>
        internal void CommitXml()
        {
            SaveFile xml = FileFor(".xml");
            RequireXml(xml.Source);
            CommitFiles(new List<SaveFile> { xml });
        }

        /// <summary>Backs up existing files, publishes staged files, and rolls back partial writes on failure.</summary>
        void CommitFiles(List<SaveFile> files)
        {
            var manifest = new XElement("prefab-save", new XAttribute("version", 1),
                new XAttribute("target", Original.FileNameNoExtension));
            foreach (SaveFile file in files)
            {
                if (!file.Remove) FlushFile(file.Source);
                file.OriginalExists = SdFile.Exists(file.Destination);
                if (file.OriginalExists)
                {
                    SdFile.Copy(file.Destination, file.Backup, false);
                    FlushFile(file.Backup);
                }
                manifest.Add(new XElement("file",
                    new XAttribute("name", Path.GetFileName(file.Destination)),
                    new XAttribute("existed", file.OriginalExists),
                    new XAttribute("remove", file.Remove)));
            }
            using (Stream stream = SdFile.Open(Path.Combine(Directory, ".ocb-manifest"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                new XDocument(manifest).Save(stream);
                stream.Flush();
                if (stream is FileStream fileStream) fileStream.Flush(true);
            }

            var changed = new List<SaveFile>();
            try
            {
                foreach (SaveFile file in files)
                {
                    changed.Add(file);
                    if (file.Remove)
                    {
                        if (file.OriginalExists) SdFile.Delete(file.Destination);
                    }
                    else if (SaveDataUtils.TryGetManagedPath(file.Destination, out SaveDataManagedPath _))
                    {
                        SdFile.Copy(file.Source, file.Destination, true);
                    }
                    else if (file.OriginalExists)
                    {
                        File.Replace(file.Source, file.Destination, null);
                    }
                    else
                    {
                        File.Move(file.Source, file.Destination);
                    }
                }
            }
            catch (Exception commitError)
            {
                KeepFiles = true;
                bool restored = true;
                for (int i = changed.Count - 1; i >= 0; i--)
                {
                    SaveFile file = changed[i];
                    try
                    {
                        if (!file.OriginalExists)
                        {
                            if (SdFile.Exists(file.Destination)) SdFile.Delete(file.Destination);
                        }
                        else if (SaveDataUtils.TryGetManagedPath(file.Destination, out SaveDataManagedPath _))
                        {
                            SdFile.Copy(file.Backup, file.Destination, true);
                        }
                        else
                        {
                            string restore = file.Backup + ".restore";
                            SdFile.Copy(file.Backup, restore, false);
                            if (File.Exists(file.Destination))
                                File.Replace(restore, file.Destination, null);
                            else
                                File.Move(restore, file.Destination);
                        }
                    }
                    catch (Exception restoreError)
                    {
                        restored = false;
                        Log.Error("[OcbCustomTextures] Could not restore prefab file {0}: {1}",
                            file.Destination, restoreError);
                    }
                }
                if (restored)
                {
                    try { WriteMarker(Path.Combine(Directory, StatusFile), "rolled-back"); }
                    catch (Exception statusError)
                    {
                        Log.Error("[OcbCustomTextures] Could not record prefab rollback at {0}: {1}", Directory, statusError);
                    }
                }
                throw new IOException("Prefab save failed; recovery files remain in " + Directory, commitError);
            }

            // A failed status write may still have published "committed"; never roll back afterward.
            try { WriteMarker(Path.Combine(Directory, StatusFile), "committed"); }
            catch (Exception statusError)
            {
                KeepFiles = true;
                throw new IOException("Could not record completed prefab save; recovery files remain in " + Directory, statusError);
            }
        }

        static void RequireFile(string path)
        {
            using (Stream stream = SdFile.OpenRead(path))
                if (stream.Length == 0) throw new IOException("Empty staged prefab file: " + path);
        }

        static void RequireXml(string path)
        {
            using (Stream stream = SdFile.OpenRead(path)) XDocument.Load(stream);
        }

        static void RequireInsideData(string path)
        {
            using (Stream stream = SdFile.OpenRead(path))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadByte() != 2) throw new IOException("Invalid staged prefab inside data: " + path);
                int length = reader.ReadInt32();
                if (length < 0 || stream.Length != 5L + length)
                    throw new IOException("Incomplete staged prefab inside data: " + path);
            }
        }

        internal void Cleanup()
        {
            if (KeepFiles || !SdDirectory.Exists(Directory)) return;
            try
            {
                string status = Path.Combine(Directory, StatusFile);
                foreach (string file in SdDirectory.GetFiles(Directory))
                    if (!string.Equals(Path.GetFileName(file), StatusFile, StringComparison.Ordinal))
                        SdFile.Delete(file);
                if (SdFile.Exists(status)) SdFile.Delete(status);
                SdDirectory.Delete(Directory);
            }
            catch (IOException error)
            {
                Log.Warning("[OcbCustomTextures] Could not remove temporary prefab files at {0}: {1}", Directory, error.Message);
            }
            catch (UnauthorizedAccessException error)
            {
                Log.Warning("[OcbCustomTextures] Could not remove temporary prefab files at {0}: {1}", Directory, error.Message);
            }
            catch (Exception error)
            {
                Log.Warning("[OcbCustomTextures] Could not remove temporary prefab files at {0}: {1}", Directory, error);
            }
        }
    }

    /// <summary>Redirects editor saves to a staging directory and commits the resulting files transactionally.</summary>
    [HarmonyPatch(typeof(Prefab), nameof(Prefab.Save),
        new Type[] { typeof(PathAbstractions.AbstractedLocation), typeof(bool) })]
    static class SavePrefabPatch
    {
        static bool Prefix(Prefab __instance, ref PathAbstractions.AbstractedLocation _location,
            bool _createMapping, ref bool __result, out SaveTransaction __state)
        {
            __state = null;
            if (!PaintIdMappings.CanSavePrefab(__instance, _location))
            {
                __result = false;
                return false;
            }
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager == null || !manager.IsActive() || !ReferenceEquals(manager.VoxelPrefab, __instance)) return true;
            try
            {
                __state = new SaveTransaction(_location, _createMapping);
                _location = __state.Staged;
                return true;
            }
            catch (Exception error)
            {
                Log.Error("[OcbCustomTextures] Could not stage prefab save {0}: {1}", _location, error);
                __result = false;
                return false;
            }
        }

        public static void Postfix(Prefab __instance,
            ref PathAbstractions.AbstractedLocation _location,
            bool _createMapping, ref bool __result,
            SaveTransaction __state)
        {
            if (!__result) return;
            if (__state == null)
            {
                string sidecar = _location.FullPathNoExtension +
                    PaintIdMappings.PrefabPaintMappingSuffix;
                try
                {
                    if (_createMapping)
                        PaintIdMappings.WritePrefabPaintMapping(__instance, sidecar);
                    // An old sidecar would translate the new paint IDs on load
                    else if (SdFile.Exists(sidecar))
                        SdFile.Delete(sidecar);
                }
                catch (Exception error)
                {
                    __result = false;
                    Log.Error("[OcbCustomTextures] Prefab {0} was saved without its custom paint names, so its paints may be wrong. Save it again: {1}",
                        _location, error);
                    // An old sidecar would translate the new IDs to wrong paints,
                    // while without one they are at least right in this world
                    try { if (SdFile.Exists(sidecar)) SdFile.Delete(sidecar); }
                    catch (Exception deleteError)
                    {
                        Log.Error("[OcbCustomTextures] Delete {0} before loading prefab {1} again, or its paints will be wrong: {2}",
                            sidecar, _location, deleteError.Message);
                    }
                }
                return;
            }
            try
            {
                if (_createMapping)
                    PaintIdMappings.WritePrefabPaintMapping(__instance,
                        __state.Staged.FullPathNoExtension + PaintIdMappings.PrefabPaintMappingSuffix);
                __state.Commit(__instance);
            }
            catch (Exception error)
            {
                __result = false;
                Log.Error("[OcbCustomTextures] Could not safely save prefab {0}: {1}", __state.Original, error);
            }
        }

        static Exception Finalizer(SaveTransaction __state, ref bool __result,
            Exception __exception)
        {
            if (__state == null) return __exception;
            __state.Cleanup();
            if (__exception == null) return null;
            Log.Error("[OcbCustomTextures] Could not save prefab {0}: {1}", __state.Original, __exception);
            __result = false;
            return null;
        }
    }

    /// <summary>Stages property-editor XML writes so a failed update cannot truncate the existing prefab metadata.</summary>
    [HarmonyPatch(typeof(Prefab), nameof(Prefab.SaveXMLData))]
    static class SavePrefabXmlPatch
    {
        static bool Prefix(ref PathAbstractions.AbstractedLocation _location,
            ref bool __result, out SaveTransaction __state)
        {
            __state = null;
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager == null || !manager.IsActive() || IsRecoveryPath(_location.Folder)) return true;
            try
            {
                __state = new SaveTransaction(_location, false);
                _location = __state.Staged;
                return true;
            }
            catch (Exception error)
            {
                Log.Error("[OcbCustomTextures] Could not stage prefab XML save {0}: {1}", _location, error);
                __result = false;
                return false;
            }
        }

        static void Postfix(ref bool __result, SaveTransaction __state)
        {
            if (__state == null || !__result) return;
            try { __state.CommitXml(); }
            catch (Exception error)
            {
                __result = false;
                Log.Error("[OcbCustomTextures] Could not safely save prefab XML {0}: {1}", __state.Original, error);
            }
        }

        static Exception Finalizer(SaveTransaction __state, ref bool __result,
            Exception __exception)
        {
            if (__state == null) return __exception;
            __state.Cleanup();
            if (__exception == null) return null;
            Log.Error("[OcbCustomTextures] Could not save prefab XML {0}: {1}", __state.Original, __exception);
            __result = false;
            return null;
        }
    }

    /// <summary>Rejects recovery paths, unfinished saves and damaged paint mappings while logging why a prefab cannot be loaded.</summary>
    internal static bool CanLoadPrefab(PathAbstractions.AbstractedLocation location)
    {
        if (location.Type == PathAbstractions.EAbstractedLocationType.None) return true;
        if (IsRecoveryPath(location.Folder))
        {
            Log.Error("[OcbCustomTextures] Cannot load a prefab from a recovery directory: {0}", location);
            return false;
        }
        try
        {
            EnsureNoPendingSave(location);
            if (PaintIdMappings.CanReadPrefabMapping(location.FullPathNoExtension +
                PaintIdMappings.PrefabPaintMappingSuffix)) return true;
            PaintIdMappings.LogUnreadableMapping(location);
        }
        catch (Exception error)
        {
            Log.Error("[OcbCustomTextures] Cannot load prefab {0}: {1}", location, error);
        }
        return false;
    }

    /// <summary>Rejects recovery folders and unfinished-save markers before the editor loads a prefab.</summary>
    [HarmonyPatch(typeof(PrefabEditModeManager), nameof(PrefabEditModeManager.LoadVoxelPrefab))]
    static class PrefabLoadRecoveryPatch
    {
        static bool Prefix(PathAbstractions.AbstractedLocation _location, ref bool __result)
        {
            if (CanLoadPrefab(_location)) return true;
            __result = false;
            return false;
        }
    }

    static bool IsCurrentEditor(PrefabEditModeManager manager, Prefab prefab,
        PathAbstractions.AbstractedLocation location, ChunkCluster chunks)
        => ReferenceEquals(PrefabEditModeManager.Instance, manager) &&
            ReferenceEquals(manager.VoxelPrefab, prefab) && (prefab == null || prefab.location.Equals(location)) &&
            GameManager.Instance != null && GameManager.Instance.World != null &&
            ReferenceEquals(GameManager.Instance.World.ChunkCache, chunks);

    static bool IsCurrentPrefab(PrefabEditModeManager manager, Prefab prefab,
        PathAbstractions.AbstractedLocation location, ChunkCluster chunks)
        => prefab != null && IsCurrentEditor(manager, prefab, location, chunks);

    static bool IsCurrentSelection(PrefabEditModeManager manager,
        PathAbstractions.AbstractedLocation loaded, GameObject imposter)
        => manager.LoadedPrefab.Equals(loaded) && ReferenceEquals(manager.ImposterPrefab, imposter);

    /// <summary>Saves without losing editor dirty state when the save routine fails or throws.</summary>
    static bool TrySavePrefab(PrefabEditModeManager manager)
    {
        try
        {
            return manager.SaveVoxelPrefab();
        }
        catch (Exception error)
        {
            if (manager.VoxelPrefab != null) manager.NeedsSaving = true;
            Log.Error("[OcbCustomTextures] Prefab save failed: {0}", error);
            return false;
        }
    }

    /// <summary>Guards console commands that replace the loaded prefab and reports save/load failures without clearing edits.</summary>
    [HarmonyPatch(typeof(ConsoleCmdPrefab), nameof(ConsoleCmdPrefab.Execute))]
    static class PrefabConsolePatch
    {
        static bool Prefix(ConsoleCmdPrefab __instance, List<string> _params)
        {
            if (_params.Count == 0 || !GameManager.Instance.IsEditMode()) return true;
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if ((_params[0] == "simplify" || _params[0] == "simplify1") && manager.VoxelPrefab != null)
            {
                manager.NeedsSaving = true;
                SingletonMonoBehaviour<SdtdConsole>.Instance.Output(
                    "Prefab may contain simplified blocks; review it before saving.");
            }
            if (_params[0] == "save")
            {
                if (manager.VoxelPrefab == null)
                    SingletonMonoBehaviour<SdtdConsole>.Instance.Output("No prefab loaded");
                else if (TrySavePrefab(manager))
                    SingletonMonoBehaviour<SdtdConsole>.Instance.Output(string.Format(
                        "Saved prefab {0} with size {1}", manager.VoxelPrefab.location, manager.VoxelPrefab.size));
                else
                    SingletonMonoBehaviour<SdtdConsole>.Instance.Output("Prefab save failed; edits remain unsaved.");
                return false;
            }
            bool replacesPrefab = _params[0] == "clear" || _params[0] == "bulk" ||
                _params[0] == "bulkins" || _params[0] == "stats" ||
                (_params[0] == "load" || _params[0] == "convert" || _params[0] == "thumbnail") && _params.Count >= 2;
            if (replacesPrefab && manager.VoxelPrefab != null && manager.NeedsSaving)
            {
                SingletonMonoBehaviour<SdtdConsole>.Instance.Output("Prefab has unsaved changes; save it before running this command.");
                return false;
            }
            if (_params[0] == "load" && _params.Count >= 2)
            {
                if (!PathAbstractions.PrefabsSearchPaths.GetLocation(_params[1]).Exists())
                {
                    SingletonMonoBehaviour<SdtdConsole>.Instance.Output("Prefab not found: " + _params[1]);
                    return false;
                }
            }
            if (_params[0] == "convert" && _params.Count >= 2)
            {
                var location = PathAbstractions.PrefabsSearchPaths.GetLocation(_params[1]);
                if (manager.LoadVoxelPrefab(location))
                    PrefabHelpers.convert(new Action(PrefabHelpers.Cleanup));
                else
                    SingletonMonoBehaviour<SdtdConsole>.Instance.Output("Prefab could not be loaded: " + _params[1]);
                return false;
            }
            if (_params[0] == "thumbnail" && _params.Count == 2 && _params[1] != "bulk")
            {
                ConsoleCmdPrefab.prefabsToThumbnail.Clear();
                if (manager.VoxelPrefab != null && manager.VoxelPrefab.PrefabName == _params[1]) return false;
                var location = PathAbstractions.PrefabsSearchPaths.GetLocation(_params[1]);
                if (manager.LoadVoxelPrefab(location, true, true))
                    ThreadManager.StartCoroutine(__instance.thumbnailWaitForAllChunksBuilt(manager.VoxelPrefab.location));
                else
                    SingletonMonoBehaviour<SdtdConsole>.Instance.Output("Prefab could not be loaded: " + _params[1]);
                return false;
            }
            return true;
        }
    }

    /// <summary>Marks editor data dirty when density changes, since vanilla's density helper bypasses normal save tracking.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), nameof(PrefabHelpers.DensityChange))]
    static class PrefabDensityChangePatch
    {
        static void SetDensity(Chunk chunk, int x, int y, int z, sbyte density)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager != null && manager.VoxelPrefab != null && !manager.NeedsSaving &&
                chunk.GetDensity(x, y, z) != density && manager.IsActive())
                manager.NeedsSaving = true;
            chunk.SetDensity(x, y, z, density);
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var original = AccessTools.Method(typeof(Chunk), nameof(Chunk.SetDensity));
            var replacement = AccessTools.Method(typeof(PrefabDensityChangePatch), nameof(SetDensity));
            int matches = 0;
            foreach (CodeInstruction instruction in code)
            {
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) ||
                    !Equals(instruction.operand, original)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                matches++;
            }
            if (matches != 1)
                throw new InvalidOperationException("Expected one prefab density write.");
            return code;
        }
    }

    /// <summary>Waits for inside/outside chunk work, then saves before the bulk workflow clears the loaded prefab.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), "convertInsideOutsideWaitForAllChunksBuilt")]
    static class BulkInsideSavePatch
    {
        static bool Prefix(Action _callbackOnDone, ref IEnumerator __result)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            Prefab prefab = manager.VoxelPrefab;
            __result = WaitAndSave(_callbackOnDone, manager, prefab,
                prefab == null ? PathAbstractions.AbstractedLocation.None : prefab.location,
                GameManager.Instance.World.ChunkCache);
            return false;
        }

        static IEnumerator WaitAndSave(Action callback, PrefabEditModeManager manager,
            Prefab prefab, PathAbstractions.AbstractedLocation location, ChunkCluster chunks)
        {
            foreach (Chunk chunk in chunks.GetChunkArrayCopySync())
                if (!chunks.IsOnBorder(chunk) && !chunk.IsEmpty())
                    while (chunk.NeedsRegeneration || chunk.NeedsCopying)
                    {
                        if (!IsCurrentPrefab(manager, prefab, location, chunks) || manager.NeedsSaving)
                        {
                            Log.Error("[OcbCustomTextures] Prefab inside-data bulk processing stopped because the prefab changed or has unsaved edits.");
                            PrefabHelpers.Cleanup();
                            yield break;
                        }
                        yield return new WaitForSeconds(1f);
                    }
            if (!IsCurrentPrefab(manager, prefab, location, chunks) || manager.NeedsSaving)
            {
                Log.Error("[OcbCustomTextures] Prefab inside-data bulk processing stopped because the prefab changed or has unsaved edits.");
                PrefabHelpers.Cleanup();
                yield break;
            }
            if (!TrySavePrefab(manager))
            {
                if (manager.VoxelPrefab != null) manager.NeedsSaving = true;
                Log.Error("[OcbCustomTextures] Prefab inside-data bulk processing stopped because saving failed; the current prefab remains loaded.");
                PrefabHelpers.Cleanup();
                yield break;
            }
            manager.ClearVoxelPrefab();
            callback?.Invoke();
        }
    }

    /// <summary>Cancels delayed last-prefab loading if the editor selection or unsaved state changes mid-coroutine.</summary>
    [HarmonyPatch(typeof(PrefabEditModeManager), "loadLastUsedPrefabLater")]
    static class DelayedPrefabLoadGuardPatch
    {
        static void Postfix(PrefabEditModeManager __instance, ref IEnumerator __result)
        {
            Prefab prefab = __instance.VoxelPrefab;
            __result = GuardLoad(__result, __instance, prefab,
                prefab == null ? PathAbstractions.AbstractedLocation.None : prefab.location,
                GameManager.Instance.World.ChunkCache, GamePrefs.GetString(EnumGamePrefs.LastLoadedPrefab),
                prefab == null && __instance.NeedsSaving, __instance.LoadedPrefab, __instance.ImposterPrefab);
        }

        static IEnumerator GuardLoad(IEnumerator original, PrefabEditModeManager manager,
            Prefab prefab, PathAbstractions.AbstractedLocation location, ChunkCluster chunks, string name,
            bool staleDirty, PathAbstractions.AbstractedLocation loaded, GameObject imposter)
        {
            try
            {
                while (IsCurrentEditor(manager, prefab, location, chunks) &&
                    IsCurrentSelection(manager, loaded, imposter) &&
                    (!manager.NeedsSaving || prefab == null && staleDirty) &&
                    GamePrefs.GetString(EnumGamePrefs.LastLoadedPrefab) == name)
                {
                    if (!manager.NeedsSaving) staleDirty = false;
                    if (!original.MoveNext()) yield break;
                    yield return original.Current;
                }
                Log.Warning("[OcbCustomTextures] Delayed prefab loading stopped because the editor state changed.");
            }
            finally
            {
                (original as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>Stops asynchronous prefab statistics if a different prefab is loaded or edits become unsaved.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), "runBulk")]
    static class PrefabStatsGuardPatch
    {
        static void Postfix(Action<PathAbstractions.AbstractedLocation, Prefab> _onChunksBuilt,
            ref IEnumerator __result)
        {
            if (_onChunksBuilt != (Action<PathAbstractions.AbstractedLocation, Prefab>)ConsoleCmdPrefab.getPrefabStats)
                return;
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            Prefab prefab = manager.VoxelPrefab;
            __result = GuardStats(__result, manager, prefab,
                prefab == null ? PathAbstractions.AbstractedLocation.None : prefab.location,
                GameManager.Instance.World.ChunkCache, prefab == null && manager.NeedsSaving,
                manager.LoadedPrefab, manager.ImposterPrefab);
        }

        static IEnumerator GuardStats(IEnumerator original, PrefabEditModeManager manager,
            Prefab prefab, PathAbstractions.AbstractedLocation location, ChunkCluster chunks, bool staleDirty,
            PathAbstractions.AbstractedLocation loaded, GameObject imposter)
        {
            try
            {
                while (IsCurrentEditor(manager, prefab, location, chunks) &&
                    IsCurrentSelection(manager, loaded, imposter) &&
                    (!manager.NeedsSaving || prefab == null && staleDirty))
                {
                    if (!manager.NeedsSaving) staleDirty = false;
                    if (!original.MoveNext()) yield break;
                    if (!(original.Current is IEnumerator process))
                    {
                        yield return original.Current;
                        continue;
                    }
                    prefab = manager.VoxelPrefab;
                    location = prefab == null ? PathAbstractions.AbstractedLocation.None : prefab.location;
                    loaded = manager.LoadedPrefab;
                    imposter = manager.ImposterPrefab;
                    try
                    {
                        while (IsCurrentEditor(manager, prefab, location, chunks) &&
                            IsCurrentSelection(manager, loaded, imposter) &&
                            (!manager.NeedsSaving || prefab == null && staleDirty))
                        {
                            if (!manager.NeedsSaving) staleDirty = false;
                            if (!process.MoveNext()) break;
                            yield return process.Current;
                        }
                    }
                    finally
                    {
                        (process as IDisposable)?.Dispose();
                    }
                }
                Log.Warning("[OcbCustomTextures] Prefab statistics stopped because the prefab changed or has unsaved edits.");
            }
            finally
            {
                (original as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>Reloads the saved prefab after discard before imposter generation, avoiding conversion of stale editor data.</summary>
    [HarmonyPatch(typeof(XUiC_LevelToolsHelpers), "updateImposter")]
    static class ImposterDiscardPatch
    {
        static bool Prefix(XUiC_SaveDirtyPrefab.ESelectedAction _action)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (_action != XUiC_SaveDirtyPrefab.ESelectedAction.DontSave ||
                manager == null || manager.VoxelPrefab == null || !manager.NeedsSaving)
                return true;
            if (manager.LoadVoxelPrefab(manager.LoadedPrefab)) return true;
            Log.Error("[OcbCustomTextures] Cannot update the imposter because the prefab could not be reloaded after discarding edits.");
            LocalPlayerUI ui = LocalPlayerUI.GetUIForPrimaryPlayer();
            if (ui != null)
                GameManager.ShowTooltip(ui.entityPlayer, "Could not reload the prefab for imposter generation.");
            return false;
        }
    }

    /// <summary>Blocks imposter conversion when the editor contains unsaved edits and restores safe UI state on failure.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), nameof(PrefabHelpers.convert))]
    static class ImposterConvertStartPatch
    {
        static bool Prefix(Action _callbackOnDone)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager == null || manager.VoxelPrefab == null || !manager.NeedsSaving) return true;
            Log.Warning("[OcbCustomTextures] Save or discard prefab edits before generating an imposter.");
            if (_callbackOnDone == (Action)XUiC_LevelToolsHelpers.waitForUpdateImposter)
            {
                LocalPlayerUI ui = LocalPlayerUI.GetUIForPrimaryPlayer();
                if (ui != null)
                {
                    ui.windowManager.ReEnableHUD();
                    GameManager.ShowTooltip(ui.entityPlayer, "Save or discard prefab edits before updating its imposter.");
                }
            }
            return false;
        }

        static Exception Finalizer(Action _callbackOnDone, Exception __exception)
        {
            if (__exception == null) return null;
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager != null && manager.VoxelPrefab != null) manager.NeedsSaving = true;
            Log.Error("[OcbCustomTextures] Prefab imposter conversion failed; the editor may contain simplified blocks. Review it before saving: {0}", __exception);
            PrefabHelpers.Cleanup();
            if (_callbackOnDone == (Action)XUiC_LevelToolsHelpers.waitForUpdateImposter)
            {
                LocalPlayerUI ui = LocalPlayerUI.GetUIForPrimaryPlayer();
                if (ui != null)
                {
                    ui.windowManager.ReEnableHUD();
                    GameManager.ShowTooltip(ui.entityPlayer, "Imposter update failed; review the prefab before saving.");
                }
            }
            return __exception;
        }
    }

    /// <summary>Guards asynchronous imposter conversion and marks possibly simplified editor data dirty if interrupted.</summary>
    [HarmonyPatch(typeof(PrefabHelpers), "convertWaitForAllChunksBuilt")]
    static class ImposterConvertGuardPatch
    {
        static void Postfix(Action _callbackOnDone, ref IEnumerator __result)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            Prefab prefab = manager.VoxelPrefab;
            __result = GuardConversion(__result, _callbackOnDone, manager, prefab,
                prefab == null ? PathAbstractions.AbstractedLocation.None : prefab.location,
                GameManager.Instance.World.ChunkCache);
        }

        static IEnumerator GuardConversion(IEnumerator original, Action callback,
            PrefabEditModeManager manager, Prefab prefab, PathAbstractions.AbstractedLocation location,
            ChunkCluster chunks)
        {
            bool completed = false;
            try
            {
                while (IsCurrentPrefab(manager, prefab, location, chunks) && !manager.NeedsSaving)
                {
                    if (!original.MoveNext())
                    {
                        completed = true;
                        if (IsCurrentPrefab(manager, prefab, location, chunks))
                        {
                            manager.NeedsSaving = true;
                            Log.Warning("[OcbCustomTextures] Imposter conversion left simplified blocks in the editor; review the prefab before saving.");
                        }
                        yield break;
                    }
                    yield return original.Current;
                }
                Log.Error("[OcbCustomTextures] Prefab imposter conversion stopped because the prefab changed or has unsaved edits.");
            }
            finally
            {
                try { (original as IDisposable)?.Dispose(); }
                finally
                {
                    if (!completed)
                    {
                        bool samePrefab = IsCurrentPrefab(manager, prefab, location, chunks);
                        if (samePrefab)
                        {
                            manager.NeedsSaving = true;
                            Log.Warning("[OcbCustomTextures] The prefab may contain simplified blocks after interrupted imposter conversion; review it before saving.");
                        }
                        PrefabHelpers.Cleanup();
                        if (callback == (Action)XUiC_LevelToolsHelpers.waitForUpdateImposter)
                        {
                            LocalPlayerUI ui = LocalPlayerUI.GetUIForPrimaryPlayer();
                            if (ui != null)
                            {
                                ui.windowManager.ReEnableHUD();
                                if (samePrefab)
                                    GameManager.ShowTooltip(ui.entityPlayer, "Imposter update stopped; review the prefab before saving.");
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>Captures thumbnails only while the expected prefab remains loaded and chunk generation is stable.</summary>
    [HarmonyPatch(typeof(ConsoleCmdPrefab), "thumbnailWaitForAllChunksBuilt")]
    static class ThumbnailGuardPatch
    {
        static bool Prefix(ConsoleCmdPrefab __instance, PathAbstractions.AbstractedLocation _location,
            float _delay, ref IEnumerator __result)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            Prefab prefab = manager.VoxelPrefab;
            __result = CaptureThumbnail(__instance, manager, prefab, _location,
                GameManager.Instance.World.ChunkCache, _delay, ConsoleCmdPrefab.prefabsToThumbnail.Count > 0);
            return false;
        }

        static bool CanCapture(PrefabEditModeManager manager, Prefab prefab,
            PathAbstractions.AbstractedLocation location, ChunkCluster chunks, ref bool allowUnsaved)
        {
            if (!IsCurrentPrefab(manager, prefab, location, chunks))
            {
                Log.Warning("[OcbCustomTextures] Prefab thumbnail processing stopped because the loaded prefab changed.");
                return false;
            }
            if (!manager.NeedsSaving) allowUnsaved = false;
            else if (!allowUnsaved)
            {
                Log.Warning("[OcbCustomTextures] Prefab thumbnail processing stopped because the prefab has unsaved edits.");
                return false;
            }
            return true;
        }

        static IEnumerator CaptureThumbnail(ConsoleCmdPrefab command, PrefabEditModeManager manager,
            Prefab prefab, PathAbstractions.AbstractedLocation location, ChunkCluster chunks, float delay,
            bool continueBulk)
        {
            bool allowUnsaved = manager.NeedsSaving;
            if (!CanCapture(manager, prefab, location, chunks, ref allowUnsaved)) yield break;
            if (delay > 0f)
            {
                yield return new WaitForSeconds(delay);
                if (!CanCapture(manager, prefab, location, chunks, ref allowUnsaved)) yield break;
            }
            foreach (Chunk chunk in chunks.GetChunkArrayCopySync())
                if (!chunks.IsOnBorder(chunk) && !chunk.IsEmpty())
                    while (chunk.NeedsRegeneration || chunk.NeedsCopying)
                    {
                        if (!CanCapture(manager, prefab, location, chunks, ref allowUnsaved)) yield break;
                        yield return new WaitForSeconds(1f);
                    }
            if (!CanCapture(manager, prefab, location, chunks, ref allowUnsaved)) yield break;
            IEnumerator screenshot = GameUtils.TakeScreenshotEnum(GameUtils.EScreenshotMode.File,
                location.FullPathNoExtension, 0.1f, true, 280, 210);
            try
            {
                while (CanCapture(manager, prefab, location, chunks, ref allowUnsaved))
                {
                    if (!screenshot.MoveNext())
                    {
                        if (continueBulk && ConsoleCmdPrefab.prefabsToThumbnail.Count > 0) command.thumbnailBulk();
                        yield break;
                    }
                    yield return screenshot.Current;
                }
            }
            finally
            {
                (screenshot as IDisposable)?.Dispose();
            }
        }
    }
}
