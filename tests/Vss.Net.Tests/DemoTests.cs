namespace Vss.Net.Tests;

public sealed class DemoTests
{
    [Fact]
    public void A_deliberately_failing_test() => Assert.Equal(1, 2);
}
