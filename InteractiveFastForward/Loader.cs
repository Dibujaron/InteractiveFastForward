using System;
using System.Reflection;
using HarmonyLib;
using Railroader.Modding;

namespace InteractiveFastForward
{
    public class Loader : IModEntryPoint
    {
        internal static IModContext Context { get; private set; }
        internal static Harmony Harmony { get; private set; }

        public void OnModLoad(IModContext modContext)
        {
            Context = modContext;
            Harmony = new Harmony(modContext.ModIdentifier);
            try
            {
                // Patch each class on its own so one broken patch (e.g. after a game update) doesn't disable the rest.
                foreach (Type type in AccessTools.GetTypesFromAssembly(Assembly.GetExecutingAssembly()))
                {
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
                    try
                    {
                        Harmony.CreateClassProcessor(type).Patch();
                    }
                    catch (Exception ex)
                    {
                        modContext.Log.Error(ex, $"Failed to apply {type.Name}");
                    }
                }
                Log("Loaded");
            }
            catch (Exception ex)
            {
                modContext.Log.Error(ex, $"Failed to load {modContext.ModIdentifier}");
            }
        }

        public void OnModUnload()
        {
            Ui.Overlay.Shutdown();
            Harmony?.UnpatchAll(Context?.ModIdentifier);
        }

        internal static void Log(string message) => Context?.Log.Info($"[InteractiveFastForward] {message}");
        internal static void LogError(string message) => Context?.Log.Error($"[InteractiveFastForward] {message}");
    }
}
