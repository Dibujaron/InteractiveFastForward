using HarmonyLib;
using InteractiveFastForward.Ui;
using Model;
using UI.EngineRoster;

namespace InteractiveFastForward.Patches
{
    /// <summary>
    /// During fast forward the 3D camera is off, so the Engine Roster's follow (eye) button would follow a loco nobody can
    /// see. While the overlay is up, it follows that loco on the map instead.
    /// </summary>
    [HarmonyPatch(typeof(EngineRosterRow), nameof(EngineRosterRow.ActionJumpTo))]
    internal static class EngineRosterFollowPatch
    {
        private static bool Prefix(BaseLocomotive ____engine) => !Overlay.Follow(____engine);
    }
}
