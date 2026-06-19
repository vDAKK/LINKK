namespace LINKK.Broker;

public interface IClock { long NowUnix { get; } }

public sealed class SystemClock : IClock
{
    public long NowUnix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
