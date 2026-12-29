namespace LockService;

public sealed class TargetDashboardSettings
{
    public const int MinAllowedDurationMinutes = 1;
    public const int MaxAllowedDurationMinutes = 720;
    public const int MinGraceSeconds = 0;
    public const int MaxGraceSeconds = 600;

    public bool Enabled { get; set; } = true;
    public bool AllowSelfLock { get; set; } = true;
    public int SelfLockMinMinutes { get; set; } = 1;
    public int SelfLockMaxMinutes { get; set; } = 480;
    public int SelfLockGraceSeconds { get; set; } = 10;

    public void Validate()
    {
        if (SelfLockMinMinutes is < MinAllowedDurationMinutes or > MaxAllowedDurationMinutes)
            throw new InvalidOperationException(
                $"TargetDashboard:SelfLockMinMinutes must be between {MinAllowedDurationMinutes} and {MaxAllowedDurationMinutes}.");

        if (SelfLockMaxMinutes < SelfLockMinMinutes || SelfLockMaxMinutes > MaxAllowedDurationMinutes)
            throw new InvalidOperationException(
                $"TargetDashboard:SelfLockMaxMinutes must be between SelfLockMinMinutes ({SelfLockMinMinutes}) and {MaxAllowedDurationMinutes}.");

        if (SelfLockGraceSeconds is < MinGraceSeconds or > MaxGraceSeconds)
            throw new InvalidOperationException(
                $"TargetDashboard:SelfLockGraceSeconds must be between {MinGraceSeconds} and {MaxGraceSeconds}.");
    }
}
