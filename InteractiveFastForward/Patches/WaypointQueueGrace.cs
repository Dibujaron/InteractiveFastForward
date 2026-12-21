using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Game.FastForward;
using Game.Messages;
using HarmonyLib;
using Model;
using Model.AI;
using UI;
using UnityEngine;

namespace InteractiveFastForward.Patches
{
    /// <summary>
    /// Read-only access to Waypoint Queue's state, by reflection, so WPQ stays optional. Everything returns "nothing queued"
    /// when WPQ isn't installed or its internals have changed.
    /// </summary>
    internal static class Wpq
    {
        private static bool _resolved;
        private static PropertyInfo _shared;      // ModStateManager.Shared
        private static PropertyInfo _states;      // ModStateManager.LocoWaypointStates
        private static PropertyInfo _waypoints;   // LocoWaypointState.Waypoints
        private static PropertyInfo _unresolved;  // LocoWaypointState.UnresolvedWaypoint

        public static bool Installed => _shared != null;

        /// <summary>Looks WPQ up. Called at the start of each session, so it's found even if WPQ loaded after us.</summary>
        public static void Resolve()
        {
            if (_resolved) return;
            try
            {
                Type manager = AccessTools.TypeByName("WaypointQueue.State.ModStateManager");
                Type state = AccessTools.TypeByName("WaypointQueue.LocoWaypointState");
                if (manager == null || state == null) return;
                _shared = AccessTools.Property(manager, "Shared");
                _states = AccessTools.Property(manager, "LocoWaypointStates");
                _waypoints = AccessTools.Property(state, "Waypoints");
                _unresolved = AccessTools.Property(state, "UnresolvedWaypoint");
                if (_shared == null || _states == null || _waypoints == null || _unresolved == null)
                {
                    _shared = null;
                    Loader.LogError("Waypoint Queue found but its state API has changed; fast forward won't wait for queued waypoints");
                }
                else
                {
                    Loader.Log("Waypoint Queue detected; fast forward will keep running between queued waypoints");
                }
                _resolved = true;
            }
            catch (Exception ex)
            {
                _shared = null;
                _resolved = true;
                Loader.LogError($"Waypoint Queue lookup failed: {ex.Message}");
            }
        }

        /// <summary>
        /// How many waypoints WPQ still holds for this loco (the one it's running to counts), and whether WPQ is still
        /// working on one it already sent (arrival actions, coupling, waiting...).
        /// </summary>
        public static bool TryGetQueue(BaseLocomotive loco, out int count, out bool resolving)
        {
            count = 0;
            resolving = false;
            if (_shared == null || loco == null) return false;
            try
            {
                object manager = _shared.GetValue(null);
                if (manager == null) return false;
                if (!(_states.GetValue(manager) is IDictionary states)) return false;
                object state = states.Contains(loco.id) ? states[loco.id] : null;
                if (state == null) return false;
                count = (_waypoints.GetValue(state) as ICollection)?.Count ?? 0;
                resolving = _unresolved.GetValue(state) != null;
                return count > 0 || resolving;
            }
            catch
            {
                return false;
            }
        }

        public static bool HasPendingWork(BaseLocomotive loco) => TryGetQueue(loco, out _, out _);

        /// <summary>True when the loco has another queued waypoint after the one it is running to now.</summary>
        public static bool HasNextWaypoint(BaseLocomotive loco) => TryGetQueue(loco, out int count, out _) && count > 1;
    }

    /// <summary>
    /// The stock fast forward ends the moment no loco has an active waypoint, and slows down then stops ~3 s before any loco
    /// reaches its waypoint. With Waypoint Queue that ends fast forward at every stop in a queue: WPQ clears the AE
    /// waypoint while it handles the arrival (couple, uncouple, wait...) and only then sends the next one.
    ///
    /// While a fast-forward session runs, and only for the session's own eligibility checks, this adjusts the result:
    ///   - "no waypoint engines" is ignored while WPQ still has work queued for one of the session's locos (capped by
    ///     <see cref="MaxHoldRealSeconds"/>), plus a short <see cref="SettleRealSeconds"/> grace after that.
    ///   - arrival at a waypoint that has another queued after it doesn't stop fast forward. The speed still ramps down to
    ///     the minimum on approach, so the arrival itself runs at normal fast-forward fidelity.
    /// Without WPQ nothing changes.
    /// </summary>
    [HarmonyPatch(typeof(FastForwardEligibility), nameof(FastForwardEligibility.Evaluate))]
    internal static class WaypointQueueGrace
    {
        /// <summary>Keep going this long (real seconds) after the last sign of queued work, so WPQ's next tick can land.</summary>
        private const float SettleRealSeconds = 2f;

        /// <summary>Safety cap: give up if no loco has had an active waypoint for this long (real seconds), queue or not.</summary>
        private const float MaxHoldRealSeconds = 60f;

        /// <summary>The game stops at fewer seconds to arrival than this; reported for locos whose waypoint isn't the last.</summary>
        private const float NotArrivingSeconds = 3.01f;

        private static readonly AccessTools.FieldRef<FastForwardSession, List<BaseLocomotive>> SessionLocos =
            AccessTools.FieldRefAccess<FastForwardSession, List<BaseLocomotive>>("_waypointLocomotives");

        private static readonly ConstructorInfo Ctor = AccessTools.Constructor(typeof(FastForwardEligibility),
            new[] { typeof(int), typeof(IReadOnlyList<BaseLocomotive>), typeof(float?) });

        private static FastForwardSession _session;
        private static readonly HashSet<BaseLocomotive> _seen = new HashSet<BaseLocomotive>();
        private static float _lastActive;   // last real time a loco had an active waypoint
        private static float _lastPending;  // last real time WPQ had work queued for a session loco

        public static void Begin(FastForwardSession session)
        {
            Wpq.Resolve();
            _session = session;
            _seen.Clear();
            _lastActive = _lastPending = Time.unscaledTime;
        }

        public static void End()
        {
            _session = null;
            _seen.Clear();
        }

        /// <summary>Session locos that aren't currently listed by the game but are only paused between queued waypoints.</summary>
        public static IEnumerable<BaseLocomotive> HeldLocos(List<BaseLocomotive> listed)
        {
            if (_session == null || !Wpq.Installed) yield break;
            foreach (BaseLocomotive loco in _seen)
            {
                if (loco != null && !listed.Contains(loco) && IsQueued(loco)) yield return loco;
            }
        }

        private static void Postfix(List<BaseLocomotive> waypointLocomotives, ref FastForwardEligibility __result)
        {
            try
            {
                if (_session == null || !Wpq.Installed || waypointLocomotives == null) return;
                if (!_session.IsFastForwarding || !ReferenceEquals(waypointLocomotives, SessionLocos(_session))) return;

                float now = Time.unscaledTime;
                foreach (BaseLocomotive loco in waypointLocomotives) _seen.Add(loco);

                int engines = __result.WaypointEngines;
                float? minSeconds = __result.MinSecondsToArrival;
                bool changed = false;

                if (engines > 0)
                {
                    _lastActive = now;
                    _lastPending = now;
                }
                else
                {
                    foreach (BaseLocomotive loco in _seen)
                    {
                        if (IsQueued(loco))
                        {
                            _lastPending = now;
                            break;
                        }
                    }
                    if (now - _lastPending < SettleRealSeconds && now - _lastActive < MaxHoldRealSeconds)
                    {
                        engines = 1;   // pretend one is still running so the session's loop keeps going
                        changed = true;
                    }
                }

                if (minSeconds.HasValue && minSeconds.Value < NotArrivingSeconds)
                {
                    float? recomputed = null;
                    foreach (BaseLocomotive loco in waypointLocomotives)
                    {
                        float? remaining = loco.AutoEngineerPlanner?.RemainingWaypointDistance;
                        float speed = Mathf.Abs(loco.velocity);
                        if (!remaining.HasValue || speed <= 0.1f) continue;
                        float seconds = remaining.Value / speed;
                        if (seconds < NotArrivingSeconds && Wpq.HasNextWaypoint(loco)) seconds = NotArrivingSeconds;
                        if (!recomputed.HasValue || seconds < recomputed.Value) recomputed = seconds;
                    }
                    if (recomputed != minSeconds)
                    {
                        minSeconds = recomputed;
                        changed = true;
                    }
                }

                if (changed && Ctor != null)
                {
                    __result = (FastForwardEligibility)Ctor.Invoke(new object[] { engines, __result.BlockingLocomotives, minSeconds });
                }
            }
            catch (Exception ex)
            {
                Loader.LogError($"WaypointQueueGrace failed: {ex.Message}");
            }
        }

        /// <summary>WPQ still has work for this loco, and it's still under waypoint AE (so WPQ will act on it).</summary>
        private static bool IsQueued(BaseLocomotive loco)
        {
            if (loco == null || loco.IsInBardo) return false;
            if (new AutoEngineerPersistence(loco.KeyValueObject).Orders.Mode != AutoEngineerMode.Waypoint) return false;
            return Wpq.HasPendingWork(loco);
        }
    }
}
