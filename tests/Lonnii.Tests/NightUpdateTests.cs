using Lonnii.Shared.Security;

namespace Lonnii.Tests;

/// <summary>The automatic install: only at night, with nobody at the computer and no sale under way,
/// once per night.</summary>
public class NightUpdateTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(45);
    private static DateTime At(int hour, int minute = 0) => new(2026, 12, 3, hour, minute, 0);

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(3, 30, true)]
    [InlineData(4, 59, true)]
    [InlineData(0, 59, false)]
    [InlineData(5, 0, false)]
    [InlineData(14, 0, false)]
    [InlineData(23, 0, false)]
    public void Only_between_one_and_five_in_the_morning(int hour, int minute, bool expected) =>
        Assert.Equal(expected, NightUpdate.ShouldInstall(At(hour, minute), Idle, saleInProgress: false, remote: false, lastAttempt: null));

    [Fact]
    public void Never_while_someone_uses_the_computer_or_a_sale_is_open_or_from_afar()
    {
        Assert.False(NightUpdate.ShouldInstall(At(2), TimeSpan.FromMinutes(10), false, false, null));
        Assert.False(NightUpdate.ShouldInstall(At(2), Idle, saleInProgress: true, remote: false, lastAttempt: null));
        Assert.False(NightUpdate.ShouldInstall(At(2), Idle, saleInProgress: false, remote: true, lastAttempt: null));
    }

    [Fact]
    public void A_failed_try_waits_for_the_next_night()
    {
        Assert.False(NightUpdate.ShouldInstall(At(3), Idle, false, false, lastAttempt: At(1, 10)));
        Assert.True(NightUpdate.ShouldInstall(At(3), Idle, false, false, lastAttempt: At(1, 10).AddDays(-1)));
    }
}
