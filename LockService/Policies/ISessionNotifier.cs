namespace LockService.Policies;

public interface ISessionNotifier
{
    void NotifyTargetSessions(AccountDetails target, IAccountManager accounts, int graceSeconds);
}

public sealed class NullSessionNotifier : ISessionNotifier
{
    public void NotifyTargetSessions(AccountDetails target, IAccountManager accounts, int graceSeconds) { }
}
