namespace FolderSync.Core.Tests;

public class RetryPolicyTests
{
    [Fact]
    public void DoublesAndCaps()
    {
        var p = new RetryPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        Assert.Equal(TimeSpan.FromSeconds(30), p.Delay(1));
        Assert.Equal(TimeSpan.FromSeconds(60), p.Delay(2));
        Assert.Equal(TimeSpan.FromSeconds(120), p.Delay(3));
        Assert.Equal(TimeSpan.FromHours(1), p.Delay(10));
        Assert.Equal(TimeSpan.FromHours(1), p.Delay(100));
    }

    [Fact]
    public void RescanIntervalIsAFixedFiveMinutes() => Assert.Equal(TimeSpan.FromMinutes(5), SyncConfig.RescanInterval);
}
