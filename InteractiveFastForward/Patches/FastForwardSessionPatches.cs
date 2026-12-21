using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Game.Messages;
using Game.State;
using InteractiveFastForward.Ui;
using UI;
using UI.Map;

namespace InteractiveFastForward.Patches
{
    /// <summary>
    /// <c>FastForwardSession.ShowStatus</c> posts a <c>FadeOut</c> message every second. <c>FadeOutController</c> handles it by
    /// showing the full-screen progress panel (the gray screen) and turning off <c>Camera.main</c>. The simulation keeps running.
    /// This transpiler sends that one <c>StateManager.ApplyLocal</c> call to us instead, and we drop it while our overlay is up.
    /// ShowStatus still runs its eligibility pass, which keeps the session's waypoint-loco list current.
    /// </summary>
    [HarmonyPatch(typeof(FastForwardSession), "ShowStatus")]
    internal static class ShowStatusPatch
    {
        private static readonly MethodInfo ApplyLocal = AccessTools.Method(typeof(StateManager), nameof(StateManager.ApplyLocal), new[] { typeof(IGameMessage) });
        private static readonly MethodInfo Redirect = AccessTools.Method(typeof(ShowStatusPatch), nameof(Intercept));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = instructions.ToList();
            int replaced = 0;
            foreach (CodeInstruction code in codes)
            {
                if (!code.Calls(ApplyLocal)) continue;
                code.opcode = OpCodes.Call;
                code.operand = Redirect;
                replaced++;
            }
            if (replaced == 0) Loader.LogError("ShowStatus: no StateManager.ApplyLocal call found; the gray screen will still appear");
            return codes;
        }

        private static void Intercept(IGameMessage message)
        {
            // Always drop the fast-forward fade. Start() calls ShowStatus once before our Start postfix brings the overlay
            // up, so checking Overlay.IsActive here would let that first fade through, and its gray screen stays until Stop.
            if (message is FadeOut fade && fade.Text != null) return;
            StateManager.ApplyLocal(message);
        }
    }

    /// <summary>Brings up the overlay once the session is running (ShowStatus has filled the waypoint loco list by then).</summary>
    [HarmonyPatch(typeof(FastForwardSession), nameof(FastForwardSession.Start))]
    internal static class StartPatch
    {
        // Before Start runs: Start evaluates eligibility (ShowStatus, then the loop's first pass) before returning.
        private static void Prefix(FastForwardSession __instance)
        {
            WaypointQueueGrace.Begin(__instance);
        }

        private static void Postfix(FastForwardSession __instance)
        {
            if (__instance.IsFastForwarding) Overlay.Begin(__instance);
        }
    }

    /// <summary>Takes the overlay down when fast forward ends for any reason (Esc, notice, arrival, deadlock...).</summary>
    [HarmonyPatch]
    internal static class StopPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            AccessTools.GetDeclaredMethods(typeof(FastForwardSession)).Where(m => m.Name == "Stop" || m.Name == "Dispose");

        private static void Postfix(FastForwardSession __instance)
        {
            if (__instance.IsFastForwarding) return;
            WaypointQueueGrace.End();
            Overlay.End();
        }
    }

    /// <summary>During fast forward the whole screen is already the map, so the map key does nothing.</summary>
    [HarmonyPatch(typeof(MapWindow), nameof(MapWindow.Toggle))]
    internal static class MapTogglePatch
    {
        private static bool Prefix()
        {
            return !Overlay.IsActive;
        }
    }
}
