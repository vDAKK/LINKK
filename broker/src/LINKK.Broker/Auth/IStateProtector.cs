namespace LINKK.Broker.Auth;

public interface IStateProtector
{
    string Protect(ConsentState state);
    bool TryUnprotect(string token, TimeSpan maxAge, long nowUnix, out ConsentState? state);
}
