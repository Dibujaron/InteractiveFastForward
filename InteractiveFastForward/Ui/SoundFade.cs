using System.Reflection;
using Audio;
using HarmonyLib;
using UnityEngine;

namespace InteractiveFastForward.Ui
{
    /// <summary>
    /// Silences the game during fast forward. The game keeps playing whatever is around the 3D camera, which is off and out
    /// of sight behind the map. This scales the listener volume on top of the game's own pause and loading fades
    /// (<see cref="ListenerVolume"/>), so the player's sound settings are never touched.
    /// </summary>
    internal static class SoundFade
    {
        private static readonly FieldInfo Pause = AccessTools.Field(typeof(ListenerVolume), "_pause");

        private static float _level = 1f;

        /// <summary>1 is the game's normal volume, 0 is silent.</summary>
        public static float Level => _level;

        /// <summary>
        /// Call every frame, after the game's Updates: the game writes the volume itself when it pauses or loads, which
        /// would undo ours. At level 1 the volume is written once more and then left to the game.
        /// </summary>
        public static void Apply(float level)
        {
            if (level >= 1f && _level >= 1f) return;
            _level = level;
            float pause = Pause?.GetValue(null) is float p ? p : 1f;
            AudioListener.volume = pause * ListenerVolume.Loading * level;
        }
    }
}
