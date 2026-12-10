namespace MongoDB.AgentFramework.Tests.Infrastructure;

public sealed class HangGuardTests
{
    [Fact]
    public async Task AGateThatNeverOpensFailsTheTestNamingTheGate()
    {
        var never = new TaskCompletionSource<bool>();

        Xunit.Sdk.FailException failure = await Assert.ThrowsAsync<Xunit.Sdk.FailException>(() =>
            HangGuard.WaitAsync(never.Task, "call 3 to FindOneAndUpdateAsync", TimeSpan.FromMilliseconds(50)));

        Assert.Contains("call 3 to FindOneAndUpdateAsync", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignalThatFailsRethrowsItsOwnFailure()
    {
        var boom = new InvalidOperationException("boom");

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HangGuard.WaitAsync(Task.FromException(boom), "the signal"));

        Assert.Same(boom, thrown);
    }
}
