using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace TuiCode.Tests;

internal static class NoRealTerminal
{
    // Terminal.Gui's own test switch: drivers skip the console, so no input thread can park in a Windows ReadFile (#729).
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries")]
    internal static void Initialize() => Environment.SetEnvironmentVariable("DisableRealDriverIO", "1");
}
