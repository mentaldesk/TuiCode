using Microsoft.Diagnostics.NETCore.Client;
using Terminal.Gui.Configuration;

namespace TuiCode.Tests;

// xUnit serialises all classes sharing a collection. This definition is the one
// home for the rule; DisableParallelization keeps the collection from running
// against itself too. See issue #77.
[CollectionDefinition("StaticConfiguration", DisableParallelization = true)]
public sealed class StaticConfigurationCollection : ICollectionFixture<HangWatchdog> { }

/// <summary>
/// Fails the run when the serialised collection stops making progress, so a hung test
/// can't hold it until CI cancels the job (#724). Armed for the collection's whole life,
/// so field initializers and the gaps between tests are covered as well as test bodies.
/// </summary>
public sealed class HangWatchdog : IDisposable
{
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    private static HangWatchdog? _current;
    private readonly Timer _timer;
    private volatile string _doing = "starting the StaticConfiguration collection";

    public HangWatchdog()
    {
        _timer = new Timer(_ => FailHung(_doing), null, Limit, System.Threading.Timeout.InfiniteTimeSpan);
        _current = this;
    }

    internal static bool IsArmed => _current is not null;

    internal static void Rearm(string doing)
    {
        if (_current is not { } watchdog) return;
        watchdog._doing = doing;
        watchdog._timer.Change(Limit, System.Threading.Timeout.InfiniteTimeSpan);
    }

    private static void FailHung(string doing)
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "TestResults")).FullName;
        var dump = Path.Combine(dir, $"{Environment.ProcessId}_hang.dmp");
        new DiagnosticsClient(Environment.ProcessId).WriteDump(DumpType.WithHeap, dump);
        Environment.FailFast($"Hung for {Limit.TotalMinutes} minutes {doing}; dump written to {dump}");
    }

    public void Dispose()
    {
        _current = null;
        _timer.Dispose();
    }
}

/// <summary>
/// Base for any test that boots a Terminal.Gui <c>Application</c> (e.g. news up a
/// <see cref="TuiCode.Workbench.WorkbenchHost"/>) or mutates <c>ThemeManager</c> /
/// <c>TuiConfigurationBuilder</c>. Those are process-global TG statics and TG's render
/// path throws <c>KeyNotFoundException</c> if the theme dictionary is mutated by a
/// parallel test (issue #77).
///
/// Deriving does two things: (a) joins the serialised "StaticConfiguration"
/// collection so these tests never overlap, and (b) snapshot/restores
/// <c>ThemeManager.Theme</c> so a test that changes the theme can't leak into the next.
///
/// Rule of thumb: if your test news up a <c>WorkbenchHost</c>, renders a View, or
/// touches <c>ThemeManager</c>/<c>TuiConfigurationBuilder</c>, derive from this.
/// </summary>
[Collection("StaticConfiguration")]
public abstract class StaticConfigurationTest : IDisposable
{
    // Belt-and-suspenders for the collection wiring: if two serialised tests ever
    // run concurrently (e.g. a renamed collection no longer matches), trip loudly
    // and name the fix instead of failing intermittently somewhere in TG's renderer.
    private static int _live;

    private readonly string _theme;
    private readonly string _test;

    protected StaticConfigurationTest()
    {
        if (Interlocked.Increment(ref _live) > 1)
            throw new InvalidOperationException(
                "Two StaticConfiguration tests ran concurrently — the serialised collection " +
                "is not actually serialising. Check that every Application/ThemeManager test " +
                "derives from StaticConfigurationTest and that the [CollectionDefinition] name " +
                "still matches. See issue #77.");

        _theme = ThemeManager.Theme;
        _test = TestContext.Current.Test?.TestDisplayName ?? GetType().Name;
        HangWatchdog.Rearm($"in {_test}");
    }

    /// <summary>Registers the bundled themes, and only those, until disposed.</summary>
    protected static IDisposable LoadBundledThemes()
    {
        TuiConfigurationBuilder.Shared.RuntimeConfig = TuiCode.Workbench.Themes.BundledThemes.Config;
        TuiConfigurationBuilder.Shared.ApplyToStaticFacades();
        return new BundledThemesLoaded();
    }

    private sealed class BundledThemesLoaded : IDisposable
    {
        public void Dispose()
        {
            ThemeManager.Theme = ThemeManager.DEFAULT_THEME_NAME;
            TuiConfigurationBuilder.Shared.RuntimeConfig = null;
            TuiConfigurationBuilder.Shared.ApplyToStaticFacades();
        }
    }

    public virtual void Dispose()
    {
        ThemeManager.Theme = _theme;
        Interlocked.Decrement(ref _live);
        HangWatchdog.Rearm($"after {_test}, before the next test's constructor finished");
        GC.SuppressFinalize(this);
    }
}
