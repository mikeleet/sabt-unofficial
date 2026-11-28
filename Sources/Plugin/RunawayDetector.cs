using System;

namespace User.ActiveBeltTensioner
{
    /// <summary>Detects a motor that keeps spinning without load, which happens when a belt, clamp or cord fails (upstream issue #105)</summary>
    /// <remarks>
    /// Under normal use a tensioner motor only turns a fraction of a revolution at a time (taking up belt stretch) and
    /// stalls against the belt. Without load it accelerates to free-running speed and keeps turning in one direction.
    /// Two independent conditions trip the detector: the speed staying above <see cref="SpeedThresholdRpm"/> for
    /// <see cref="DurationMilliseconds"/>, or more than <see cref="RevolutionLimit"/> revolutions in one direction without stopping.
    /// </remarks>
    public sealed class RunawayDetector
    {
        /// <summary>Speeds below this are treated as stationary (resets the one-direction travel)</summary>
        public const double StationaryRpm = 15.0;

        /// <summary>Gaps between samples longer than this reset the detector (e.g. effects were paused)</summary>
        public const double MaximumSampleGapMilliseconds = 250.0;

        public double SpeedThresholdRpm { get; set; } = 150.0;
        public double DurationMilliseconds { get; set; } = 1500.0;
        public double RevolutionLimit { get; set; } = 10.0;

        public double FastMilliseconds { get; private set; }
        public double Revolutions { get; private set; }
        public string TripReason { get; private set; }

        private int _direction;

        public void Reset()
        {
            FastMilliseconds = 0.0;
            Revolutions = 0.0;
            TripReason = null;
            _direction = 0;
        }

        /// <summary>Feeds one velocity sample (rpm, signed) and the time since the previous sample</summary>
        /// <returns>Whether the motor is considered to be running away</returns>
        public bool Update(double velocityRpm, double elapsedMilliseconds)
        {
            if (double.IsNaN(velocityRpm) || elapsedMilliseconds < 0.0 || elapsedMilliseconds > MaximumSampleGapMilliseconds)
            {
                Reset();

                return false;
            }

            double speed = Math.Abs(velocityRpm);
            int direction = speed < StationaryRpm ? 0 : Math.Sign(velocityRpm);

            if (direction == 0 || (_direction != 0 && direction != _direction))
            {
                Revolutions = 0.0;
            }

            _direction = direction;

            if (direction != 0)
            {
                Revolutions += speed * elapsedMilliseconds / 60000.0;
            }

            FastMilliseconds = speed >= SpeedThresholdRpm ? FastMilliseconds + elapsedMilliseconds : 0.0;

            if (FastMilliseconds >= DurationMilliseconds)
            {
                TripReason = $"above {SpeedThresholdRpm:0} rpm for {FastMilliseconds:0} ms";

                return true;
            }

            if (Revolutions >= RevolutionLimit)
            {
                TripReason = $"{Revolutions:0.0} revolutions in one direction";

                return true;
            }

            return false;
        }
    }
}
