using System;

namespace User.ActiveBeltTensioner
{
    /// <summary>Tracks the recent peak of a non-negative signal with time-based exponential decay and a floor (adaptive normalization, from the old fork's 'Auto-Calibrate v2')</summary>
    /// <remarks>The old fork decayed by 0.995 per ~60 Hz frame (half-life about 2.3 s); this version decays by elapsed time so the result does not depend on the control loop rate</remarks>
    public sealed class AdaptivePeak
    {
        private double _peak = double.NaN;

        public double Peak
        {
            get { return double.IsNaN(_peak) ? 0.0 : _peak; }
        }

        /// <summary>Forgets the tracked peak; the next update starts from the given initial value (or the floor)</summary>
        public void Reset()
        {
            _peak = double.NaN;
        }

        /// <summary>Feeds one sample and returns the peak to normalise by</summary>
        /// <param name="value">The magnitude in this direction (negative values count as zero)</param>
        /// <param name="elapsedMilliseconds">Time since the previous sample</param>
        /// <param name="halfLifeSeconds">Time for the peak to decay to half</param>
        /// <param name="floor">The smallest peak returned</param>
        /// <param name="initial">The starting peak after a reset (usually the static limit)</param>
        public double Update(double value, double elapsedMilliseconds, double halfLifeSeconds, double floor, double initial)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                value = 0.0;
            }

            value = Math.Max(0.0, value);
            floor = Math.Max(0.001, floor);

            if (double.IsNaN(_peak))
            {
                _peak = Math.Max(floor, Math.Abs(initial));
            }

            double elapsed = Math.Max(0.0, Math.Min(elapsedMilliseconds, 1000.0));
            double decay = Math.Pow(0.5, elapsed / (Math.Max(0.1, halfLifeSeconds) * 1000.0));

            _peak = Math.Max(floor, Math.Max(value, _peak * decay));

            return _peak;
        }
    }
}
