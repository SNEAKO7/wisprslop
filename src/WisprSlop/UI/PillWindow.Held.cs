using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WisprSlop.UI;

/// <summary>
/// The held-words bubble: with no text box to type into, the pill grows into a glass card and types the words into itself,
/// with Copy and Insert. While you go and find a box it shrinks to a short line so it covers nothing; clicking that opens
/// the card again. The words stay until <see cref="DissolveHeld"/>: a dictation, a message or the voice only covers them
/// for a while.
/// </summary>
public partial class PillWindow
{
    private const double HeldWidth = 320;
    private const double HeldTextMax = 180;  // nine lines; more scrolls
    private const double HeldChrome = 67;    // the card without its text: margins and the row of buttons
    private const int CardGoneMs = 45;       // the card's words and buttons fade this fast when the glass shrinks
    private const int TypeMsMax = 700;       // the longest the words take to type themselves in

    private static readonly Duration Dissolve = new(TimeSpan.FromMilliseconds(380));

    // The whole text is laid out from the start, the part not typed yet unseen, so words never jump between lines.
    private readonly Run _typed = new(), _untyped = new() { Foreground = Brushes.Transparent };
    private readonly DispatcherTimer _typing = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private DateTime _typingSince;
    private int _typedFrom;
    private string? _held;
    private string? _heldNote; // the short line shown instead of the card

    public event Action? HeldCopyClicked;
    public event Action? HeldInsertClicked;
    public event Action? HeldCloseClicked;

    /// <summary>The short line was clicked: the card is open again.</summary>
    public event Action? HeldOpened;

    private void InitHeld()
    {
        Held.Width = HeldWidth - 2; // inside the 1 px hairline on each side
        HeldWords.Foreground = _ink;
        HeldWords.Inlines.Add(_typed);
        HeldWords.Inlines.Add(_untyped);
        HeldCloseGlyph.Stroke = _ink;
        HeldCopy.Foreground = _ink;
        HeldInsert.Foreground = _ink;
        HeldCopy.Click += (_, _) => HeldCopyClicked?.Invoke();
        HeldInsert.Click += (_, _) => HeldInsertClicked?.Invoke();
        HeldClose.Click += (_, _) => HeldCloseClicked?.Invoke();
        _typing.Tick += (_, _) => TypeOn();
    }

    /// <summary>Opens the bubble and types <paramref name="text"/> into it; words it already held stay put.</summary>
    public void ShowHeld(string text)
    {
        _typedFrom = _held is { } old && text.StartsWith(old, StringComparison.Ordinal) ? old.Length : 0;
        _held = text;
        _heldNote = null;
        _typingSince = DateTime.UtcNow;
        ShowTyped(SystemParameters.ClientAreaAnimation ? _typedFrom : text.Length);
        EnterHeld();
        if (_untyped.Text.Length > 0) _typing.Start();
    }

    /// <summary>Shrinks the bubble to one short line, out of the way of the box you are looking for.</summary>
    public void ShrinkHeld(string note)
    {
        if (_held is null) return;
        _heldNote = note;
        EnterHeldSmall();
    }

    /// <summary>The words are where they belong (or thrown away): the bubble dissolves back into the pill.</summary>
    public void DissolveHeld()
    {
        if (_held is null) return;
        _held = _heldNote = null;
        if (_state is not (State.Held or State.HeldSmall)) return; // covered by something else, which goes on
        GoIdle(Dissolve);
    }

    private void ReturnToHeld()
    {
        if (_heldNote is null) EnterHeld(); else EnterHeldSmall();
    }

    private void OpenHeld()
    {
        _heldNote = null;
        EnterHeld();
        HeldOpened?.Invoke();
    }

    private void EnterHeld()
    {
        CoverWith(State.Held);
        Fade(Label, 0);
        HeldWords.Measure(new Size(Held.Width - 36, double.PositiveInfinity)); // 18 px each side
        var height = Math.Min(HeldWords.DesiredSize.Height, HeldTextMax) + HeldChrome;
        Held.Height = height;
        Held.Visibility = Visibility.Visible;
        Held.IsHitTestVisible = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FollowTyping);
        Resize(HeldWidth, height + 2, 1);
        EnsureOnTop();
    }

    /// <summary>Shows the card's words and buttons once the glass is nearly big enough, so they are never seen cut off.</summary>
    private void RevealHeld() => Fade(Held, 1, Pill.ActualWidth < HeldWidth - 20 ? 110 : 0);

    /// <summary>Keeps the last typed line in view when the text is longer than the card.</summary>
    private void FollowTyping()
    {
        if (_untyped.Text.Length == 0)
        {
            HeldScroll.ScrollToEnd();
            return;
        }
        var at = _untyped.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        if (!at.IsEmpty) HeldScroll.ScrollToVerticalOffset(Math.Max(0, at.Bottom - HeldScroll.ViewportHeight));
    }

    /// <summary>What comes after the open card waits until its buttons are gone.</summary>
    private int AfterCardMs => Held.Visibility == Visibility.Visible ? CardGoneMs + 15 : 0;

    private void EnterHeldSmall()
    {
        CoverWith(State.HeldSmall);
        HideHeld();
        Label.Text = _heldNote;
        Label.Foreground = _ink;
        Fade(Label, 1, AfterCardMs);
        Resize(Math.Clamp(MeasureText(_heldNote!) + 32, 120, 360), 34, 1);
        EnsureOnTop();
    }

    private void CoverWith(State state)
    {
        _messageTimer.Stop();
        _state = state;
        SetLive(false);
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Fade(Live, 0);
        Fade(Talk, 0);
    }

    /// <summary>Fades the card's content out, and out of the way of clicks at once.</summary>
    private void HideHeld()
    {
        if (Held.Visibility != Visibility.Visible) return;
        _typing.Stop();
        if (_held is { } text) ShowTyped(text.Length); // the rest is there when the card comes back
        Held.IsHitTestVisible = false;
        var fade = Paced(new DoubleAnimation(0, new Duration(TimeSpan.FromMilliseconds(CardGoneMs)))); // before the glass closes in on it
        fade.Completed += (_, _) =>
        {
            if (_state != State.Held) Held.Visibility = Visibility.Collapsed;
        };
        Held.BeginAnimation(OpacityProperty, fade);
    }

    private void TypeOn()
    {
        if (_held is not { } text || _state != State.Held)
        {
            _typing.Stop();
            return;
        }
        if (Pill.ActualHeight < 40) _typingSince = DateTime.UtcNow; // the slime is still landing: wait for the card
        var fresh = text.Length - _typedFrom;
        var ms = Math.Min(TypeMsMax, fresh * 14.0);
        var share = Math.Min(1, (DateTime.UtcNow - _typingSince).TotalMilliseconds / Math.Max(1, ms));
        ShowTyped(_typedFrom + (int)(fresh * share));
        FollowTyping();
        if (share >= 1) _typing.Stop();
    }

    private void ShowTyped(int count)
    {
        _typed.Text = _held![..count];
        _untyped.Text = _held[count..];
    }
}
