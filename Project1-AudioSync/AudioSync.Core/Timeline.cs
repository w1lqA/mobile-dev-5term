namespace AudioSync.Core;

public static class Timeline
{
    public static TimeSpan ToSessionTime(TimeSpan clipTime, TimeSpan offset) => offset + clipTime;
}

