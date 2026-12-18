using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;

/// <summary>
/// Supplies bank-aware texture arrays to block-placement previews. Vanilla
/// preview meshes address one array directly, which fails for higher paint
/// banks and range-remapped normals.
/// </summary>
internal static class BlockPlacementPreview
{
    private static bool UsesTextureArray(string name, string suffix)
    {
        return name.EndsWith(suffix) ||
            (suffix == "_TA" && PaintShader.IsActiveShader(name));
    }

    /// <summary>Routes placement preview creation through bank-aware texture setup and recognizes the custom shader.</summary>
    [HarmonyPatch(typeof(RenderDisplacedCube), "update0")]
    private static class UpdatePreview
    {
        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var original = AccessTools.Method(typeof(string), nameof(string.EndsWith),
                new[] { typeof(string) });
            var replacement = AccessTools.Method(typeof(BlockPlacementPreview),
                nameof(UsesTextureArray));
            int checks = 0;
            for (int i = 1; i < code.Count; i++)
            {
                if (code[i].Calls(original) && code[i - 1].opcode == OpCodes.Ldstr &&
                    Equals(code[i - 1].operand, "_TA"))
                {
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = replacement;
                    checks++;
                }
            }
            if (checks != 1)
                throw new InvalidOperationException(
                    "Expected one texture-array shader check in the block placement preview.");
            return code;
        }
    }
}
