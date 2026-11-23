using System;

namespace Racing.Playables
{
    public static class PlayableTimeMath
    {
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