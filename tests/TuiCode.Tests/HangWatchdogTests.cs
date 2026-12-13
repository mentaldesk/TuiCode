namespace TuiCode.Tests;

public sealed class HangWatchdogTests : StaticConfigurationTest
{
    private readonly bool _armedDuringFieldInitializers = HangWatchdog.IsArmed;

    [Fact]
    public void IsArmed_while_a_test_class_field_initializers_run() =>
        Assert.True(_armedDuringFieldInitializers);
}
