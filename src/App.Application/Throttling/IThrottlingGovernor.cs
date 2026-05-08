namespace LINKK.Application.Throttling;

public interface IThrottlingGovernor
{
    Task WaitForSlotAsync(string tenantKey, CancellationToken cancellationToken);

    void NotifyThrottled(string tenantKey, TimeSpan retryAfter);

    void NotifySuccess(string tenantKey);
}
