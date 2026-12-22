using System;
using System.Threading;

namespace Rev.EngineCore
{
    public enum Route6IntervalAction : byte { Unchanged = 0, Boosted = 1, Throttled = 2 }

    public enum Route6CubicRejectReason : byte
    {
        None = 0, InvalidInput = 1, OutOfRangeDt = 2, Teleport = 3, ImpactDiscontinuity = 4, Overshoot = 5
    }

    public struct Route6TelemetrySnapshot
    {
        public bool ServerPatchActive;
        public bool CubicPatchActive;
        public bool PlayoutPatchActive;
        public bool ServerPriorityEnabled;
        public bool CubicSyncEnabled;
        public bool AdaptivePlayoutEnabled;
        public long ServerEvaluated;
        public long ServerBoosted;
        public long ServerThrottled;
        public long ServerUnchanged;
        public long ServerLinkedBypassed;
        public long ServerControlledBypassed;
        public long CubicEvaluated;
        public long CubicApplied;
        public long CubicFallback;
        public long CubicRejectedImpact;
        public long CubicRejectedOvershoot;
        public long PlayoutSamples;
        public double CurrentPlayoutDelayMs;
    }

    public static class Route6ReplicationPolicy
    {
        public const int MinIntervalTicks = 1;
        // Nominal policy ceiling (60 ticks); Keen's Next(1, interval*2) jitter draw peaks at 119 ticks.
        public const int MaxSilenceIntervalTicks = 60;
        public const double FastSpeedMps = 50.0;
        public const double ClosingBoostSpeedMps = 25.0;
        public const double DistantThrottleMeters = 2000.0;
        public const double ThrottleMaxClosingMps = 5.0;
        public const double ThrottleMaxAccelMps2 = 1.0;

        public static int ComputeAdjustedInterval(int vanillaInterval, bool isControlledOrCharacter, bool isLinkedOrParented,
            bool hasObserverPos, double distMeters, double speedMps, double radialClosingMps, double accelMps2,
            out Route6IntervalAction action)
        {
            action = Route6IntervalAction.Unchanged;
            if (vanillaInterval <= MinIntervalTicks || isControlledOrCharacter || isLinkedOrParented || !hasObserverPos
                || !Route6Numbers.IsFinite(distMeters) || !Route6Numbers.IsFinite(speedMps)
                || !Route6Numbers.IsFinite(radialClosingMps) || !Route6Numbers.IsFinite(accelMps2)
                || distMeters < 0 || speedMps < 0 || accelMps2 < 0)
                return vanillaInterval;

            if (radialClosingMps >= ClosingBoostSpeedMps || (speedMps >= FastSpeedMps && distMeters <= 3000.0))
            {
                action = Route6IntervalAction.Boosted;
                return radialClosingMps >= 50.0 && distMeters <= 1000.0
                    ? MinIntervalTicks : Math.Max(MinIntervalTicks, vanillaInterval >> 2);
            }

            // Never reduce a vanilla interval through the throttle arm, and only double below the cap.
            if (vanillaInterval < MaxSilenceIntervalTicks && distMeters >= DistantThrottleMeters
                && radialClosingMps <= ThrottleMaxClosingMps && accelMps2 <= ThrottleMaxAccelMps2 && speedMps < FastSpeedMps)
            {
                action = Route6IntervalAction.Throttled;
                return Math.Min(MaxSilenceIntervalTicks, vanillaInterval * 2);
            }

            return vanillaInterval;
        }
    }

    public static class Route6CubicHermiteCore
    {
        public static bool TryEvaluateCubicPosition(double p0x, double p0y, double p0z, double v0x, double v0y, double v0z,
            double p1x, double p1y, double p1z, double v1x, double v1y, double v1z, double dtSeconds, double t,
            out double rx, out double ry, out double rz, out Route6CubicRejectReason reason)
        {
            rx = ry = rz = 0.0;
            reason = Route6CubicRejectReason.InvalidInput;
            if (!Route6Numbers.IsFinite(p0x, p0y, p0z) || !Route6Numbers.IsFinite(p1x, p1y, p1z)
                || !Route6Numbers.IsFinite(v0x, v0y, v0z) || !Route6Numbers.IsFinite(v1x, v1y, v1z)
                || !Route6Numbers.IsFinite(dtSeconds) || !Route6Numbers.IsFinite(t) || t <= 0.0 || t >= 1.0)
                return false;

            reason = Route6CubicRejectReason.OutOfRangeDt;
            if (dtSeconds < 0.005 || dtSeconds > 0.5)
                return false;

            double dx = p1x - p0x, dy = p1y - p0y, dz = p1z - p0z;
            double chordLen = Math.Sqrt(LengthSquared(dx, dy, dz));
            double avgSpeed = chordLen / dtSeconds;
            reason = Route6CubicRejectReason.Teleport;
            if (avgSpeed > 600.0)
                return false;
            double v0Mag = Math.Sqrt(LengthSquared(v0x, v0y, v0z));
            double v1Mag = Math.Sqrt(LengthSquared(v1x, v1y, v1z));
            if (avgSpeed > 3.0 * Math.Max(v0Mag, v1Mag) + 25.0)
                return false;

            reason = Route6CubicRejectReason.ImpactDiscontinuity;
            if (LengthSquared(v1x - v0x, v1y - v0y, v1z - v0z) > 35.0 * 35.0)
                return false;
            if (chordLen > 0.25 && v0Mag > 2.0 && v1Mag > 2.0
                && ((v0x * dx + v0y * dy + v0z * dz) / chordLen < -2.0
                    || v0x * v1x + v0y * v1y + v0z * v1z < -0.25 * v0Mag * v1Mag))
                return false;

            double t2 = t * t, t3 = t2 * t;
            double h00 = 2 * t3 - 3 * t2 + 1;
            double h10 = t3 - 2 * t2 + t;
            double h01 = -2 * t3 + 3 * t2;
            double h11 = t3 - t2;
            double x = h00 * p0x + h10 * (v0x * dtSeconds) + h01 * p1x + h11 * (v1x * dtSeconds);
            double y = h00 * p0y + h10 * (v0y * dtSeconds) + h01 * p1y + h11 * (v1y * dtSeconds);
            double z = h00 * p0z + h10 * (v0z * dtSeconds) + h01 * p1z + h11 * (v1z * dtSeconds);
            double maxDeviation = Math.Min(0.35 * chordLen + 0.5, 15.0);
            double deviationSquared = LengthSquared(x - (p0x + t * dx), y - (p0y + t * dy), z - (p0z + t * dz));
            reason = Route6CubicRejectReason.Overshoot;
            // Also rejects NaN and infinite results/deltas.
            if (!(deviationSquared <= maxDeviation * maxDeviation))
                return false;

            rx = x;
            ry = y;
            rz = z;
            reason = Route6CubicRejectReason.None;
            return true;
        }

        private static double LengthSquared(double x, double y, double z) => x * x + y * y + z * z;
    }

    public sealed class Route6PlayoutDelayEstimator
    {
        public const double BaseDelayMs = 64.0;
        public const double MinDelayMs = 48.0;
        public const double MaxDelayMs = 160.0;
        private const double MinClockRateRatio = 0.5;
        private const double MaxClockRateRatio = 4.0;
        private const double MaxSlewFractionOfAdvance = 0.25;

        private readonly object _sync = new object();
        private bool _hasAnchor;
        private double _previousReceiveMs;
        private double _previousServerMs;
        private double _clockRateRatio = 1.0;
        private double _jitterMs;
        private double _targetDelayMs = BaseDelayMs;
        private double _appliedDelayMs = BaseDelayMs;

        public double CurrentDelayMs { get { lock (_sync) return _appliedDelayMs; } }
        public double TargetDelayMs { get { lock (_sync) return _targetDelayMs; } }
        public double CurrentDeltaMs => CurrentDelayMs - BaseDelayMs;
        public double ClockRateRatio { get { lock (_sync) return _clockRateRatio; } }

        /// <summary>
        /// Feeds one non-streaming state-sync packet arrival pair (wall-clock receive ms, server sim ms).
        /// Normalizes wall-vs-sim clock rate so steady server slowdown (e.g. 0.5x sim speed) is not
        /// mistaken for network jitter. Updates TargetDelayMs only; call StepAppliedDelay once per
        /// simulation tick to advance CurrentDelayMs monotonically.
        /// </summary>
        public double RecordSample(double receiveTimeMs, double serverTimeMs)
        {
            lock (_sync)
            {
                if (!Route6Numbers.IsFinite(receiveTimeMs) || !Route6Numbers.IsFinite(serverTimeMs))
                {
                    _hasAnchor = false;
                    _jitterMs = 0.0;
                    return _targetDelayMs;
                }

                double deltaReceive = receiveTimeMs - _previousReceiveMs;
                double deltaServer = serverTimeMs - _previousServerMs;
                bool hadAnchor = _hasAnchor;
                _hasAnchor = true;
                _previousReceiveMs = receiveTimeMs;
                _previousServerMs = serverTimeMs;
                if (!hadAnchor)
                    return _targetDelayMs;

                if (deltaServer <= 0.0 || deltaServer > 2000.0 || deltaReceive < 0.0 || deltaReceive > 5000.0)
                {
                    _jitterMs = 0.0;
                    _clockRateRatio = 1.0;
                    return _targetDelayMs;
                }

                // Estimate wall-to-sim rate ratio first so steady sub-1.0 sim speed produces ~0 residual jitter.
                double instantRatio = deltaReceive / deltaServer;
                if (Route6Numbers.IsFinite(instantRatio) && instantRatio >= MinClockRateRatio && instantRatio <= MaxClockRateRatio)
                    _clockRateRatio += (instantRatio - _clockRateRatio) / 8.0;

                double expectedDeltaReceive = deltaServer * _clockRateRatio;
                double transitVariation = Math.Abs(deltaReceive - expectedDeltaReceive);
                _jitterMs += (transitVariation - _jitterMs) / 16.0;
                _targetDelayMs = Math.Max(MinDelayMs, Math.Min(MaxDelayMs, BaseDelayMs + 2.5 * _jitterMs));
                return _targetDelayMs;
            }
        }

        /// <summary>
        /// Slews AppliedDelayMs toward TargetDelayMs bounded by the actual replication clock advance
        /// (at most 25% of clockAdvanceMs and capped at +4.0 ms up / -0.5 ms down per step).
        /// Guarantees playout time never steps backward during packet bursts or held simulation ticks.
        /// </summary>
        public double StepAppliedDelay(double clockAdvanceMs)
        {
            lock (_sync)
            {
                if (!Route6Numbers.IsFinite(clockAdvanceMs) || clockAdvanceMs <= 0.0)
                    return _appliedDelayMs;

                double budget = clockAdvanceMs * MaxSlewFractionOfAdvance;
                double maxUp = Math.Min(4.0, budget);
                double maxDown = Math.Min(0.5, budget);
                double diff = _targetDelayMs - _appliedDelayMs;
                if (diff > maxUp)
                    _appliedDelayMs += maxUp;
                else if (diff < -maxDown)
                    _appliedDelayMs -= maxDown;
                else
                    _appliedDelayMs = _targetDelayMs;

                _appliedDelayMs = Math.Max(MinDelayMs, Math.Min(MaxDelayMs, _appliedDelayMs));
                return _appliedDelayMs;
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                _hasAnchor = false;
                _previousReceiveMs = _previousServerMs = _jitterMs = 0.0;
                _clockRateRatio = 1.0;
                _targetDelayMs = _appliedDelayMs = BaseDelayMs;
            }
        }
    }

    /// <summary>AppDomain-wide DBG-05 telemetry. Snapshots and resets are atomic per field.</summary>
    public static class Route6TelemetryBus
    {
        private const string AppDomainKey = "Rev.EngineCore.Route6.v1";
        private static readonly long[] Bank = GetOrCreateBank();

        private enum Slot
        {
            ServerPatch, CubicPatch, PlayoutPatch, ServerEnabled, CubicEnabled, PlayoutEnabled,
            ServerEvaluated, ServerBoosted, ServerThrottled, ServerUnchanged, LinkedBypass, ControlledBypass,
            CubicEvaluated, CubicApplied, CubicFallback, CubicImpact, CubicOvershoot, PlayoutSamples, PlayoutDelay, Count
        }

        public static bool IsServerPriorityEnabled => Read(Slot.ServerEnabled) != 0;
        public static bool IsCubicSyncEnabled => Read(Slot.CubicEnabled) != 0;
        public static bool IsAdaptivePlayoutEnabled => Read(Slot.PlayoutEnabled) != 0;
        public static bool IsServerPatchActive => Read(Slot.ServerPatch) != 0;
        public static bool IsCubicPatchActive => Read(Slot.CubicPatch) != 0;
        public static bool IsPlayoutPatchActive => Read(Slot.PlayoutPatch) != 0;

        public static void SetServerPriorityEnabled(bool enabled) => Write(Slot.ServerEnabled, enabled ? 1L : 0L);
        public static void SetCubicSyncEnabled(bool enabled) => Write(Slot.CubicEnabled, enabled ? 1L : 0L);
        public static void SetAdaptivePlayoutEnabled(bool enabled) => Write(Slot.PlayoutEnabled, enabled ? 1L : 0L);
        public static void SetServerPatchActive(bool active) => Write(Slot.ServerPatch, active ? 1L : 0L);
        public static void SetCubicPatchActive(bool active) => Write(Slot.CubicPatch, active ? 1L : 0L);
        public static void SetPlayoutPatchActive(bool active) => Write(Slot.PlayoutPatch, active ? 1L : 0L);

        public static void RecordServerDecision(Route6IntervalAction action, bool linkedBypassed, bool controlledBypassed)
        {
            Increment(Slot.ServerEvaluated);
            Increment(action == Route6IntervalAction.Boosted ? Slot.ServerBoosted
                : action == Route6IntervalAction.Throttled ? Slot.ServerThrottled : Slot.ServerUnchanged);
            if (linkedBypassed)
                Increment(Slot.LinkedBypass);
            if (controlledBypassed)
                Increment(Slot.ControlledBypass);
        }

        public static void RecordCubicDecision(bool applied, Route6CubicRejectReason rejectReason)
        {
            Increment(Slot.CubicEvaluated);
            Increment(applied ? Slot.CubicApplied : Slot.CubicFallback);
            if (!applied)
            {
                if (rejectReason == Route6CubicRejectReason.ImpactDiscontinuity)
                    Increment(Slot.CubicImpact);
                else if (rejectReason == Route6CubicRejectReason.Overshoot)
                    Increment(Slot.CubicOvershoot);
            }
        }

        public static void RecordPlayoutDelay(double delayMs)
        {
            Write(Slot.PlayoutDelay, BitConverter.DoubleToInt64Bits(delayMs));
            Increment(Slot.PlayoutSamples);
        }

        public static void SetPlayoutDelayGauge(double delayMs)
        {
            Write(Slot.PlayoutDelay, BitConverter.DoubleToInt64Bits(delayMs));
        }

        public static void ResetCounters()
        {
            for (int i = (int)Slot.ServerEvaluated; i < (int)Slot.PlayoutDelay; i++)
                Interlocked.Exchange(ref Bank[i], 0);
            Write(Slot.PlayoutDelay, BitConverter.DoubleToInt64Bits(Route6PlayoutDelayEstimator.BaseDelayMs));
        }

        public static void ResetPatchState()
        {
            SetServerPatchActive(false);
            SetCubicPatchActive(false);
            SetPlayoutPatchActive(false);
        }

        public static Route6TelemetrySnapshot GetSnapshot()
        {
            return new Route6TelemetrySnapshot
            {
                ServerPatchActive = IsServerPatchActive,
                CubicPatchActive = IsCubicPatchActive,
                PlayoutPatchActive = IsPlayoutPatchActive,
                ServerPriorityEnabled = IsServerPriorityEnabled,
                CubicSyncEnabled = IsCubicSyncEnabled,
                AdaptivePlayoutEnabled = IsAdaptivePlayoutEnabled,
                ServerEvaluated = Read(Slot.ServerEvaluated),
                ServerBoosted = Read(Slot.ServerBoosted),
                ServerThrottled = Read(Slot.ServerThrottled),
                ServerUnchanged = Read(Slot.ServerUnchanged),
                ServerLinkedBypassed = Read(Slot.LinkedBypass),
                ServerControlledBypassed = Read(Slot.ControlledBypass),
                CubicEvaluated = Read(Slot.CubicEvaluated),
                CubicApplied = Read(Slot.CubicApplied),
                CubicFallback = Read(Slot.CubicFallback),
                CubicRejectedImpact = Read(Slot.CubicImpact),
                CubicRejectedOvershoot = Read(Slot.CubicOvershoot),
                PlayoutSamples = Read(Slot.PlayoutSamples),
                CurrentPlayoutDelayMs = BitConverter.Int64BitsToDouble(Read(Slot.PlayoutDelay))
            };
        }

        private static long Read(Slot slot) => Interlocked.Read(ref Bank[(int)slot]);
        private static void Write(Slot slot, long value) => Interlocked.Exchange(ref Bank[(int)slot], value);
        private static void Increment(Slot slot) => Interlocked.Increment(ref Bank[(int)slot]);

        private static long[] GetOrCreateBank()
        {
            lock (string.Intern(AppDomainKey))
            {
                var domain = AppDomain.CurrentDomain;
                var bank = (long[])domain.GetData(AppDomainKey);
                if (bank != null)
                    return bank;

                bank = new long[(int)Slot.Count];
                bank[(int)Slot.ServerEnabled] = bank[(int)Slot.CubicEnabled] = bank[(int)Slot.PlayoutEnabled] = 1;
                bank[(int)Slot.PlayoutDelay] = BitConverter.DoubleToInt64Bits(Route6PlayoutDelayEstimator.BaseDelayMs);
                domain.SetData(AppDomainKey, bank);
                return bank;
            }
        }
    }

    internal static class Route6Numbers
    {
        internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        internal static bool IsFinite(double x, double y, double z) => IsFinite(x) && IsFinite(y) && IsFinite(z);
    }
}
