using TuiCode.Abstractions;

namespace TuiCode.Workbench.Services;

/// <summary>
/// An <see cref="IKeybindingService"/> that doesn't bind anything: every key it sees is routed
/// to <paramref name="onKey"/>. Pushed onto the scope stack while a view wants raw keystrokes
/// rather than command dispatch — the keybindings picker uses it to capture a key combination,
/// and the mnemonic dialog uses it to read the typed mnemonic — so workbench/modal shortcuts
/// don't leak in.
/// </summary>
internal sealed class KeyCaptureScope : IKeybindingService
{
    private readonly Action<Key> _onKey;
    private readonly Func<Key, bool>? _passes;

    /// <param name="passes">Keys it leaves to Terminal.Gui, such as a menu's arrows; every other key is captured.</param>
    public KeyCaptureScope(Action<Key> onKey, Func<Key, bool>? passes = null)
    {
        ArgumentNullException.ThrowIfNull(onKey);
        _onKey = onKey;
        _passes = passes;
    }

    public KeyHandlingResult Handle(Key key)
    {
        if (_passes?.Invoke(key) == true) return KeyHandlingResult.Pass;
        _onKey(key);
        return KeyHandlingResult.Consumed;
    }

    public void Bind(string keySequence, string commandId) { }
    public void Bind(IReadOnlyList<Key> chord, string commandId) { }
    public bool Unbind(string keySequence, CommandScope scope = CommandScope.Global) => false;
    public bool Unbind(IReadOnlyList<Key> chord, CommandScope scope = CommandScope.Global, string? commandId = null) => false;
    public void Reset() { }
    public KeybindingConflict? CheckConflict(string keySequence, CommandScope scope = CommandScope.Global) => null;
    public KeybindingConflict? CheckConflict(IReadOnlyList<Key> chord, CommandScope scope = CommandScope.Global) => null;
    public Func<CommandScope> FocusedScope { get; set; } = () => CommandScope.Global;
    public IEnumerable<KeyBinding> Bindings => Array.Empty<KeyBinding>();
    public string? CurrentChord => null;
    public event EventHandler<string?>? ChordChanged { add { } remove { } }
}
