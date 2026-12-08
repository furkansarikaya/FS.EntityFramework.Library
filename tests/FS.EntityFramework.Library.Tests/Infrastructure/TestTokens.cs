namespace FS.EntityFramework.Library.Tests.Infrastructure;

public static class TestTokens
{
    /// <summary>The current test's cancellation token (cancelled when the test run is aborted).</summary>
    public static CancellationToken Ct => TestContext.Current.CancellationToken;
}
