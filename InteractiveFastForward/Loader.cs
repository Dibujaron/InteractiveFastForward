using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Railroader.Modding;

namespace InteractiveFastForward
{
    /// <summary>
    /// Entry point. No Harmony types appear here: the game reads this class (GetExportedTypes) before any of
    /// our code runs, so a Harmony reference it can't resolve would stop the mod loading (and, if it throws
    /// past the game's handler, every mod after it). Harmony lives in <see cref="Patching"/>, which is touched
    /// only after the resolver is in place.
    /// </summary>
    public class Loader : IModEntryPoint
    {
        internal static IModContext Context { get; private set; }

        public void OnModLoad(IModContext modContext)
        {
            Context = modContext;
            HarmonyResolver.Install();
            try
            {
                ApplyPatches(modContext);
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
            Patching.Remove(Context?.ModIdentifier);
        }

        // Its own method so the JIT doesn't load Patching (and its Harmony field) while compiling OnModLoad,
        // which would fail before HarmonyResolver is installed.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyPatches(IModContext modContext) => Patching.Apply(modContext);

        internal static void Log(string message) => Context?.Log.Info($"[InteractiveFastForward] {message}");
        internal static void LogError(string message) => Context?.Log.Error($"[InteractiveFastForward] {message}");
    }

    /// <summary>
    /// The game does not ship Harmony. (A 0Harmony.dll in Railroader_Data/Managed was put there by Railloader
    /// or another mod manager, and most players don't have one.) Every Harmony mod ships its own copy beside
    /// its DLL, and the first one loaded is the one every mod gets, so which copy that is, and whether there is
    /// one at all by the time we need it, depends on load order and can change from one launch to the next.
    /// We ship our own 0Harmony.dll too, and build against an old Harmony 2.x so any newer copy satisfies the
    /// reference. Before Patching is touched we make sure a Harmony 2.x is loaded: the newest one already in
    /// the domain, or else ours. The resolve handler stays in place for any later request.
    /// </summary>
    internal static class HarmonyResolver
    {
        private static bool installed;

        internal static void Install()
        {
            if (installed) return;
            installed = true;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            if (Loaded() == null)
            {
                Assembly own = LoadOwn();
                if (own != null) Loader.Log($"Loaded the bundled 0Harmony {own.GetName().Version}");
            }
        }

        private static Assembly Loaded() => AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name == "0Harmony" && a.GetName().Version.Major == 2)
            .OrderByDescending(a => a.GetName().Version)
            .FirstOrDefault();

        private static Assembly LoadOwn()
        {
            try
            {
                string dir = Path.GetDirectoryName(typeof(HarmonyResolver).Assembly.Location);
                string path = string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "0Harmony.dll");
                if (path == null || !File.Exists(path))
                {
                    Loader.LogError("No Harmony is loaded and 0Harmony.dll is missing beside the mod's DLL: reinstall the mod");
                    return null;
                }
                return Assembly.LoadFrom(path);
            }
            catch (Exception ex)
            {
                Loader.LogError($"Could not load the bundled 0Harmony.dll: {ex.Message}");
                return null;
            }
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            AssemblyName wanted;
            try { wanted = new AssemblyName(args.Name); }
            catch { return null; }
            if (wanted.Name != "0Harmony") return null;
            Assembly found = Loaded() ?? LoadOwn();
            if (found != null)
                Loader.Log($"0Harmony {wanted.Version} requested; using {found.GetName().Version} from {found.Location}");
            return found;
        }
    }

}
