using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Pooling;
using Xunit;

namespace PPDS.Auth.Tests.Pooling;

public sealed class ConnectionAttemptTests
{
    [Fact]
    public void PromptExtendsDeadlineThenRestoresRemainingConnectionTime()
    {
        var budget = TimeSpan.FromSeconds(60);
        var timer = new Mock<ITimer>();
        var clock = new Mock<TimeProvider>();
        clock.SetupGet(c => c.TimestampFrequency).Returns(TimeSpan.TicksPerSecond);
        clock.SetupSequence(c => c.GetTimestamp()).Returns(0).Returns(TimeSpan.FromSeconds(17).Ticks);
        clock.Setup(c => c.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), budget, Timeout.InfiniteTimeSpan))
            .Returns(timer.Object);

        using var deadline = new CancellationTokenSource(budget, clock.Object);
        using var connection = new ConnectionAttempt(deadline, budget, clock.Object);
        using (ConnectionAttempt.BeginPrompt())
        {
            timer.Verify(t => t.Change(TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan), Times.Once);
        }
        timer.Verify(t => t.Change(TimeSpan.FromSeconds(43), Timeout.InfiniteTimeSpan), Times.Once);
    }

    [Fact]
    public void OnlyOnePromptIsAllowedUntilTheAttemptEnds()
    {
        using var deadline = new CancellationTokenSource();
        using (var connection = new ConnectionAttempt(deadline, TimeSpan.FromMinutes(1)))
        {
            ConnectionAttempt.BeginPrompt()!.Dispose();
            Assert.Throws<AuthenticationException>(() => ConnectionAttempt.BeginPrompt());
        }
        Assert.Null(ConnectionAttempt.BeginPrompt());
        Assert.Null(ConnectionAttempt.BeginPrompt());
    }
}
