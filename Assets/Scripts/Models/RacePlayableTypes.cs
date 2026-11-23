namespace Racing.Playables
{
    public enum RacePhase : byte
    {
        None = 0,
        Scheduled = 1,
        PreRace = 2,
        AcceptingContestants = 3,
        Countdown = 4,
        InProgress = 5,
        Finished = 6
    }

    public enum RaceDynamicEventType : byte
    {
        None = 0,
        TrackIntro = 1,
        LapCross = 2,
        OffTrack = 3,
        Penalty = 4
    }
}