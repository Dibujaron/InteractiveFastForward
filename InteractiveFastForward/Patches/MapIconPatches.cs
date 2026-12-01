using HarmonyLib;
using InteractiveFastForward.Ui;
using Model;
using UI.Map;
using UnityEngine;

namespace InteractiveFastForward.Patches
{
    /// <summary>Tells the icon smoother each time the game places a car's map icon at its real position.</summary>
    [HarmonyPatch(typeof(Car), "UpdateMapIconPosition")]
    internal static class MapIconUpdatePatch
    {
        private static void Postfix(Car __instance, MapIcon ___MapIcon) => IconSmoother.OnGameSetIcon(__instance, ___MapIcon);
    }

    /// <summary>Keeps the smoother's remembered positions in step when the world origin shifts.</summary>
    [HarmonyPatch(typeof(Car), "OffsetMapIconPosition")]
    internal static class MapIconOffsetPatch
    {
        private static void Postfix(Car __instance, Vector3 offset) => IconSmoother.OnGameOffsetIcon(__instance, offset);
    }
}
