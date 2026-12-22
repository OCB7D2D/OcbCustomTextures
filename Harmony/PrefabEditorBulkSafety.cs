using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

/// <summary>
/// Keeps prefab browsers and bulk tools away from recovery files and unsaved
/// editor state, preventing incomplete saves from being loaded or overwritten.
/// </summary>
internal static class PrefabEditorBulkSafety
{
    /// <summary>Hides temporary recovery directories from the normal prefab browser listing.</summary>
    [HarmonyPatch(typeof(PathAbstractions.SearchPath), "getAvailablePathsSingleBase")]
    static class PrefabListRecoveryPatch
    {
        static bool Prefix(PathAbstractions.SearchPath __instance, string _basePath)
            => !ReferenceEquals(__instance.Owner, PathAbstractions.PrefabsSearchPaths) ||
                !PrefabEditorSafety.IsRecoveryDirectory(_basePath);
    }

    /// <summary>Prevents direct prefab searches from resolving a temporary recovery directory as a user prefab.</summary>
    [HarmonyPatch(typeof(PathAbstractions.SearchPath), "getLocationSingleBase")]
    static class PrefabSearchRecoveryPatch
    {
        static bool Prefix(PathAbstractions.SearchPath __instance, string _basePath,
            ref PathAbstractions.AbstractedLocation __result)
        {
            if (!ReferenceEquals(__instance.Owner, PathAbstractions.PrefabsSearchPaths) ||
                !PrefabEditorSafety.IsRecoveryDirectory(_basePath)) return true;
            __result = PathAbstractions.AbstractedLocation.None;
            return false;
        }
    }

    /// <summary>Ignores recovery-file events and refuses external XML reloads that would overwrite unsaved prefab edits.</summary>
    [HarmonyPatch(typeof(PrefabEditModeManager), "OnXmlFileChanged")]
    static class PrefabRecoveryWatcherPatch
    {
        static bool Prefix(PrefabEditModeManager __instance, FileSystemEventArgs _e)
        {
            if (PrefabEditorSafety.IsRecoveryPath(_e.FullPath)) return false;
            if (_e.ChangeType == WatcherChangeTypes.Deleted || __instance.VoxelPrefab == null ||
                !__instance.NeedsSaving) return true;
            var location = new PathAbstractions.AbstractedLocation(
                PathAbstractions.EAbstractedLocationType.GameData, Path.GetFileNameWithoutExtension(_e.Name),
                Path.ChangeExtension(_e.FullPath, ".tts"), null, false);
            if (__instance.VoxelPrefab.location != location) return true;
            Log.Warning("[OcbCustomTextures] Ignoring prefab XML change while the loaded prefab has unsaved edits: {0}", location);
            return false;
        }
    }

    /// <summary>Checks selected prefab paths before browser load, clipboard, placement, or replacement actions.</summary>
    [HarmonyPatch]
    static class PrefabBrowserRecoveryPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            string[] names = { "BtnLoad_OnPressed", "BtnLoadIntoPrefabOnOnPressed",
                "BtnLoadIntoClipboardOnOnPressed", "BtnWorldPlacePrefabOnPressed",
                "BtnWorldReplacePrefabOnPressed" };
            foreach (string name in names)
            {
                MethodInfo method = AccessTools.Method(typeof(XUiC_PrefabList), name);
                if (method == null) throw new InvalidOperationException("Prefab browser action not found: " + name);
                yield return method;
            }
        }

        static bool Prefix(XUiC_PrefabList __instance)
        {
            var selected = __instance.fileList.SelectedEntryData;
            if (selected == null || PrefabEditorSafety.CanLoadPrefab(selected.location)) return true;
            GameManager.ShowTooltip(__instance.xui.playerUI.entityPlayer,
                "Prefab could not be loaded; see the log for details.");
            return false;
        }
    }

    /// <summary>Uses the guarded XML save path for property edits and keeps the editor open when saving fails.</summary>
    [HarmonyPatch(typeof(XUiC_PrefabPropertiesEditor), "BtnSave_OnPressed")]
    static class PrefabPropertiesSavePatch
    {
        static bool Prefix(XUiC_PrefabPropertiesEditor __instance)
        {
            if (__instance.propertiesFrom != XUiC_PrefabPropertiesEditor.EPropertiesFrom.FileBrowserSelection)
                return true;
            Prefab prefab = __instance.prefab;
            if (!prefab.SaveXMLData(prefab.location))
            {
                GameManager.ShowTooltip(__instance.xui.playerUI.entityPlayer,
                    Localization.Get("xuiPrefabsPrefabSavingError"));
                return false;
            }
            PrefabEditModeManager.Instance.LoadXml(prefab.location);
            __instance.xui.playerUI.windowManager.Close(__instance.windowGroup);
            return false;
        }
    }

    /// <summary>Propagates prefab XML save failures so the stats operation cannot continue with stale metadata.</summary>
    static bool SaveStatsXml(Prefab prefab, PathAbstractions.AbstractedLocation location)
    {
        if (prefab.SaveXMLData(location)) return true;
        throw new IOException("[OcbCustomTextures] Prefab stats stopped because XML saving failed: " + location);
    }

    /// <summary>Turns a failed XML save during statistics generation into an explicit stop instead of reporting success.</summary>
    [HarmonyPatch(typeof(ConsoleCmdPrefab), "getPrefabStats")]
    static class PrefabStatsSavePatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var original = AccessTools.Method(typeof(Prefab), nameof(Prefab.SaveXMLData));
            var replacement = AccessTools.Method(typeof(PrefabEditorBulkSafety), nameof(SaveStatsXml));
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
                throw new InvalidOperationException("Expected one prefab XML save in prefab stats.");
            return code;
        }
    }

    /// <summary>Stops bulk conversion before it replaces a loaded prefab with unsaved changes.</summary>
    [HarmonyPatch(typeof(ConsoleCmdPrefab), "convertBulk")]
    static class PrefabBulkConvertPatch
    {
        static bool Prefix(ConsoleCmdPrefab __instance)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager.VoxelPrefab != null && manager.NeedsSaving)
            {
                Log.Warning("[OcbCustomTextures] Prefab bulk conversion stopped because the current prefab has unsaved changes.");
                PrefabHelpers.Cleanup();
                return false;
            }
            while (ConsoleCmdPrefab.prefabsToConvert.Count > 0 &&
                ConsoleCmdPrefab.processedCount < ConsoleCmdPrefab.stopCount)
            {
                PathAbstractions.AbstractedLocation location = ConsoleCmdPrefab.prefabsToConvert[0];
                ConsoleCmdPrefab.prefabsToConvert.RemoveAt(0);
                if (!manager.LoadVoxelPrefab(location, true)) continue;
                ConsoleCmdPrefab.processedCount++;
                Log.Out("[OcbCustomTextures] Prefab #{0}, {1}", ConsoleCmdPrefab.processedCount, location);
                PrefabHelpers.convert(new Action(__instance.convertBulk));
                return false;
            }
            PrefabHelpers.Cleanup();
            Log.Out("[OcbCustomTextures] Prefab bulk {0}, done in {1}!", ConsoleCmdPrefab.processedCount,
                (float)(ConsoleCmdPrefab.processedSW.ElapsedMilliseconds * (1.0 / 1000.0)));
            return false;
        }
    }

    /// <summary>Continues inside/outside bulk processing only for prefabs that can be safely loaded.</summary>
    [HarmonyPatch(typeof(ConsoleCmdPrefab), "convertBulkInsideOutside")]
    static class PrefabBulkInsidePatch
    {
        static bool Prefix(ConsoleCmdPrefab __instance)
        {
            while (ConsoleCmdPrefab.prefabsToConvert.Count > 0)
            {
                PathAbstractions.AbstractedLocation location = ConsoleCmdPrefab.prefabsToConvert[0];
                ConsoleCmdPrefab.prefabsToConvert.RemoveAt(0);
                if (!PrefabEditModeManager.Instance.LoadVoxelPrefab(location, true) ||
                    PrefabEditModeManager.Instance.VoxelPrefab.bExcludePOICulling)
                    continue;
                Log.Out("[OcbCustomTextures] Processing " + location);
                PrefabHelpers.convertInsideOutside(new Action(__instance.convertBulkInsideOutside));
                return false;
            }
            PrefabHelpers.Cleanup();
            return false;
        }
    }

    /// <summary>Prevents bulk thumbnail generation from discarding the current prefab's unsaved edits.</summary>
    [HarmonyPatch(typeof(ConsoleCmdPrefab), "thumbnailBulk")]
    static class PrefabBulkThumbnailPatch
    {
        static bool Prefix(ConsoleCmdPrefab __instance)
        {
            PrefabEditModeManager manager = PrefabEditModeManager.Instance;
            if (manager.VoxelPrefab != null && manager.NeedsSaving)
            {
                Log.Warning("[OcbCustomTextures] Prefab thumbnail processing stopped because the current prefab has unsaved changes.");
                return false;
            }
            while (ConsoleCmdPrefab.prefabsToThumbnail.Count > 0)
            {
                PathAbstractions.AbstractedLocation location = ConsoleCmdPrefab.prefabsToThumbnail[0];
                ConsoleCmdPrefab.prefabsToThumbnail.RemoveAt(0);
                if (!manager.LoadVoxelPrefab(location, true, true)) continue;
                Vector3i size = manager.VoxelPrefab.size;
                GameManager.Instance.World.GetLocalPlayers()[0].SetPosition(
                    new Vector3(0f, size.y * 2f / 3f, -size.z), true);
                ThreadManager.StartCoroutine(__instance.thumbnailWaitForAllChunksBuilt(location));
                return false;
            }
            return false;
        }
    }
}
