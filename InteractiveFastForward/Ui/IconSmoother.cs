using System.Collections.Generic;
using Model;
using UI.Map;
using UnityEngine;

namespace InteractiveFastForward.Ui
{
    /// <summary>
    /// Smooths map icon motion during fast forward by dead reckoning. The game moves a car's icon only when it moves the car,
    /// which during fast forward can be less often than frames are drawn. Each icon's velocity is estimated from its last two
    /// real positions, and the icon keeps moving along that line until the next real position arrives. Any prediction error
    /// is blended away quickly instead of snapping. When updates stop (the car stopped), the icon eases back onto its real position.
    /// </summary>
    internal static class IconSmoother
    {
        private const float ErrorHalfLife = 0.06f;
        private const float HorizonFactor = 1.6f;   // keep predicting up to this many typical update intervals
        private const float MaxHorizon = 1.0f;      // seconds
        private const float SnapDistance = 3000f;   // a jump this large is a teleport, not motion

        private class Track
        {
            public Transform Icon;
            public Vector3 Real;          // latest position the game gave the icon
            public bool RealChanged;
            public Vector3 Sample;        // last real position we consumed
            public float SampleTime;
            public Vector3 Velocity;      // world units per unscaled second
            public float Interval = 0.1f; // EMA of seconds between real updates
            public Vector3 Error;         // displayed - predicted, decays to zero
            public bool Initialized;
        }

        private static readonly Dictionary<Car, Track> Tracks = new Dictionary<Car, Track>();
        private static bool _active;

        // Diagnostics
        private static int _frames;
        private static float _windowStart;
        private static int _realUpdates;
        private static int _movingTrackFrames;

        public static void Begin()
        {
            Tracks.Clear();
            _active = true;
            _frames = 0;
            _realUpdates = 0;
            _movingTrackFrames = 0;
            _windowStart = Time.unscaledTime;
        }

        public static void End()
        {
            if (!_active) return;
            _active = false;
            foreach (Track t in Tracks.Values)
            {
                if (t.Icon != null && t.Initialized) t.Icon.position = t.Real;
            }
            Tracks.Clear();
        }

        /// <summary>From the Car.UpdateMapIconPosition postfix: the game just placed the icon at its real position.</summary>
        public static void OnGameSetIcon(Car car, MapIcon icon)
        {
            if (!_active || icon == null) return;
            if (!Tracks.TryGetValue(car, out Track t))
            {
                t = new Track { Icon = icon.transform };
                Tracks[car] = t;
            }
            t.Icon = icon.transform;
            t.Real = icon.transform.position;
            t.RealChanged = true;
        }

        /// <summary>From the Car.OffsetMapIconPosition postfix: the world origin moved; shift everything we remember with it.</summary>
        public static void OnGameOffsetIcon(Car car, Vector3 offset)
        {
            if (!_active || !Tracks.TryGetValue(car, out Track t)) return;
            t.Real += offset;
            t.Sample += offset;
        }

        /// <summary>Runs in LateUpdate, after the game has moved cars this frame.</summary>
        public static void Tick()
        {
            if (!_active) return;
            float now = Time.unscaledTime;
            float dt = Time.unscaledDeltaTime;
            float decay = Mathf.Exp(-Mathf.Log(2f) / ErrorHalfLife * dt);
            _frames++;

            List<Car> dead = null;
            foreach (KeyValuePair<Car, Track> pair in Tracks)
            {
                Track t = pair.Value;
                if (pair.Key == null || t.Icon == null)
                {
                    (dead ??= new List<Car>()).Add(pair.Key);
                    continue;
                }

                if (!t.Initialized)
                {
                    t.Sample = t.Real;
                    t.SampleTime = now;
                    t.Velocity = Vector3.zero;
                    t.Error = Vector3.zero;
                    t.Initialized = true;
                    t.RealChanged = false;
                    t.Icon.position = t.Real;
                    continue;
                }

                Vector3 predictedOld = Predict(t, now);
                Vector3 shown = predictedOld + t.Error;

                if (t.RealChanged && (t.Real - t.Sample).sqrMagnitude > 1e-6f)
                {
                    t.RealChanged = false;
                    _realUpdates++;
                    float elapsed = Mathf.Max(1e-3f, now - t.SampleTime);
                    if ((t.Real - t.Sample).magnitude > SnapDistance)
                    {
                        t.Velocity = Vector3.zero;
                        t.Error = Vector3.zero;
                        shown = t.Real;
                    }
                    else
                    {
                        t.Velocity = (t.Real - t.Sample) / elapsed;
                        t.Interval = Mathf.Lerp(t.Interval, elapsed, 0.3f);
                    }
                    t.Sample = t.Real;
                    t.SampleTime = now;
                    // Re-anchor on the new real position, carrying the visual offset so nothing jumps.
                    t.Error = shown - Predict(t, now);
                }
                else
                {
                    t.RealChanged = false;
                }

                t.Error *= decay;
                Vector3 display = Predict(t, now) + t.Error;
                if (t.Velocity.sqrMagnitude > 1e-4f) _movingTrackFrames++;
                t.Icon.position = display;
            }
            if (dead != null) foreach (Car c in dead) Tracks.Remove(c);

            if (now - _windowStart >= 5f)
            {
                float secs = now - _windowStart;
                float fps = _frames / secs;
                float framesPerUpdate = _realUpdates > 0 ? (float)_movingTrackFrames / _realUpdates : 0f;
                Loader.Log($"Smoothing: {fps:F1} fps at x{Time.timeScale:F0}; moving icons got a real update every {framesPerUpdate:F1} frames ({_realUpdates} updates)");
                _windowStart = now;
                _frames = 0;
                _realUpdates = 0;
                _movingTrackFrames = 0;
            }
        }

        private static Vector3 Predict(Track t, float now)
        {
            float horizon = Mathf.Min(MaxHorizon, t.Interval * HorizonFactor);
            float age = now - t.SampleTime;
            if (age > horizon)
            {
                // No update for a while: the car has probably stopped. Stop extrapolating; the error term eases it back.
                if (t.Velocity != Vector3.zero)
                {
                    Vector3 overshoot = t.Sample + t.Velocity * horizon;
                    t.Error += overshoot - t.Sample;
                    t.Velocity = Vector3.zero;
                }
                return t.Sample;
            }
            return t.Sample + t.Velocity * age;
        }
    }
}
