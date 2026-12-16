namespace TuiCode.Tests;

public sealed class NoRealTerminalTests
{
    [Fact]
    public void Tests_never_see_a_real_terminal() =>
        Assert.False(Driver.IsAttachedToTerminal(out var input, out var output) || input || output);
}
