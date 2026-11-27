using System;

namespace Racing.Playables
{
    public static class PlayableTimeMath
    {
        public const double HardMinPreRaceDurationSeconds = 15.0;
        public const double DefaultMinPreRaceDurationSeconds = 18.0;

        /// <summary>
        /// Clamps a configured Pre-Race floor to at least 15.0 seconds.
        /// </summary>
        public static double ClampPreRaceFloor(double configuredFloorSeconds)
        {
            return Math.Max(HardMinPreRaceDurationSeconds, configuredFloorSeconds);
        }

        /// <summary>
        /// Enforces that Pre-Race duration is never shorter than the configured minimum floor (at least 15.0s).
        /// </summary>
        public static double EnforceMinPreRaceDuration(
            double requestedDurationSeconds,
            double configuredFloorSeconds = DefaultMinPreRaceDurationSeconds)
        {
            double floor = ClampPreRaceFloor(configuredFloorSeconds);
            return Math.Max(floor, requestedDurationSeconds);
        }

        public static double ComputeElapsed(double startTime, double currentClockTime)
        {
            return Math.Max(0.0, currentClockTime - startTime);
        }

        public static bool IsWithinActiveWindow(double startTime, double currentClockTime, double durationSeconds)
        {
            if (durationSeconds <= 0.0) return false;
            double elapsed = ComputeElapsed(startTime, currentClockTime);
            return elapsed >= 0.0 && elapsed < durationSeconds;
        }

        public static double WrapLoopTime(double elapsedSeconds, double clipLengthSeconds)
        {
            if (clipLengthSeconds <= 0.0001) return 0.0;
            return Math.Max(0.0, elapsedSeconds) % clipLengthSeconds;
        }
    }
}