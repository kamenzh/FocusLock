using LockController.ViewModels;
using Shared;
using Xunit;

namespace LockController.Tests;

public sealed class TimeFormattingTests
{
    [Theory]
    [InlineData(-10, "00:00:00")]
    [InlineData(0, "00:00:00")]
    [InlineData(309, "00:05:09")]
    [InlineData(45296, "12:34:56")]
    [InlineData(55800, "15:30:00")] // > 12h (43200s): must NOT clamp!
    [InlineData(86399, "23:59:59")]
    [InlineData(86400, "01:00:00:00")] // >= 24h uses dd:hh:mm:ss
    [InlineData(129909, "01:12:05:09")]
    public void FormatCountdown_FormatsSub24hAndMultiDayCleanlyWithout12hClamp(long seconds, string expected)
    {
        var formatted = TimeFormatting.FormatCountdown(TimeSpan.FromSeconds(seconds));
        Assert.Equal(expected, formatted);
    }

    [Fact]
    public void FormatUnlockTarget_OmitsUsernameInTimerOnlyMode()
    {
        var timerOnly = new LockStatus(true, DateTimeOffset.UtcNow.AddMinutes(30), 1800, "PC-1")
        {
            EnforcementEnabled = false,
            TargetUsername = "FocusTestUser"
        };
        Assert.Equal("the active FocusLock timer", TimeFormatting.FormatUnlockTarget(timerOnly));

        var enforced = timerOnly with { EnforcementEnabled = true };
        Assert.Equal("FocusTestUser", TimeFormatting.FormatUnlockTarget(enforced));
    }
}
