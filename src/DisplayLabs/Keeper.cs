using System.Windows.Threading;

namespace DisplayLabs;

/// <summary>
/// Remembers where the windows are while the displays are as they normally are, and puts them back when the displays
/// return to normal after something (a game in full screen) changed them.
///
/// Windows moves windows during the resolution change itself, before any program hears of it, so the positions to put
/// back are the ones read just before: the keeper reads them every second and stops as soon as the displays differ.
/// </summary>
public sealed class Keeper
{
    /// <summary>
    /// How long to wait after the displays return before moving anything: Windows and some programs shuffle windows
    /// once more right after the change. ponytail: fixed, from testing on one PC; make it a setting if a machine needs longer.
    /// </summary>
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public Layout Normal { get; private set; } = Layout.Now();
    public Layout Current { get; private set; } = Layout.Now();
    public IReadOnlyList<WindowSpot> Windows { get; private set; } = [];
    public DateTime TakenAt { get; private set; }
    /// <summary>What happened to each window the last time they were put back.</summary>
    public IReadOnlyDictionary<IntPtr, Outcome> LastOutcome { get; private set; } = new Dictionary<IntPtr, Outcome>();
    public bool Restoring { get; private set; }
    public bool Away => Current != Normal;

    public event Action? Changed;
    public event Action<string>? Logged;
    /// <summary>Raised after windows were put back on their own (not from the button), with what happened.</summary>
    public event Action<string>? Restored;

    public void Start()
    {
        timer.Tick += (_, _) => Tick();
        Tick();
        timer.Start();
        Logged?.Invoke($"Started. Normal displays: {Normal.Text}.");
    }

    void Tick()
    {
        if (Restoring) return;
        var now = Layout.Now();
        if (now != Current)
        {
            Current = now;
            if (Away) Logged?.Invoke($"Displays changed to {Current.Text}. Keeping the positions from {TakenAt:HH:mm:ss}.");
            else
            {
                Logged?.Invoke("Displays are back to normal.");
                _ = RestoreAfterSettling();
            }
            Changed?.Invoke();
            return;
        }
        if (Away) return;

        var taken = Desktop.Take();
        // The displays changed while we looked: some of these may already be Windows' rearrangement.
        if (Layout.Now() != now) return;
        TakenAt = DateTime.Now;
        if (taken.SequenceEqual(Windows)) return;
        Windows = taken;
        Changed?.Invoke();
    }

    async Task RestoreAfterSettling()
    {
        Restoring = true;
        Changed?.Invoke();
        await Task.Delay(Settle);
        Restoring = false;
        if (Layout.Now() != Normal) return;   // back in the game already: wait for the next return
        string summary = await Restore();
        Restored?.Invoke(summary);
    }

    /// <summary>Puts every remembered window back and says what happened.</summary>
    public async Task<string> Restore()
    {
        Restoring = true;
        Changed?.Invoke();
        var outcome = Windows.ToDictionary(w => w.Handle, Desktop.Put);
        var moved = Windows.Where(w => outcome[w.Handle] == Outcome.Moved).ToList();
        // A second go a moment later: Windows sometimes moves a window again right after the first, and it tells a
        // window that moved from one that refused (a program running as administrator, which we may not move).
        await Task.Delay(1500);
        foreach (var w in moved.Where(w => !Desktop.InPlace(w))) Desktop.Put(w);
        await Task.Delay(1000);
        foreach (var w in moved.Where(w => !Desktop.InPlace(w))) outcome[w.Handle] = Outcome.Stuck;

        LastOutcome = outcome;
        Restoring = false;
        string summary = Summary(outcome);
        Logged?.Invoke(summary);
        Changed?.Invoke();
        return summary;
    }

    string Summary(Dictionary<IntPtr, Outcome> outcome)
    {
        int Count(Outcome o) => outcome.Values.Count(v => v == o);
        var parts = new List<string> { Count(Outcome.Moved) switch { 0 => "No window needed moving", 1 => "Put back 1 window", var n => $"Put back {n} windows" } };
        if (Count(Outcome.InPlace) is > 0 and var inPlace && Count(Outcome.Moved) > 0) parts.Add($"{inPlace} already in place");
        if (Count(Outcome.Gone) is > 0 and var gone) parts.Add($"{gone} closed or hidden since");
        string text = string.Join(", ", parts) + ".";
        var stuck = Windows.Where(w => outcome[w.Handle] == Outcome.Stuck).Select(w => w.Title).ToList();
        if (stuck.Count > 0) text += $" Couldn't move: {string.Join(", ", stuck)} (programs running as administrator can only be moved by Display Labs running as administrator).";
        return text;
    }

    /// <summary>The displays as they are now become the ones to return to (a monitor added or removed for good).</summary>
    public void UseCurrentAsNormal()
    {
        Normal = Layout.Now();
        Current = Normal;
        Logged?.Invoke($"Normal displays are now {Normal.Text}.");
        Tick();
        Changed?.Invoke();
    }
}
