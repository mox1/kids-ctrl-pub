namespace KidsCtrl.Tray;

/// <summary>
/// "Downtime starts in 5 min", "This PC will lock in 4 min": a warning card like the block cards, always on top without
/// taking the keyboard. A persistent card (a coming lock) has no OK: it counts down (<see cref="SetText"/>) and goes when
/// the lock starts or is called off.
/// </summary>
sealed class DowntimeCard : Card
{
    const int ContentWidth = 330; // at 96 DPI
    readonly Label _heading, _body;

    public DowntimeCard(string title, string text, bool persistent = false)
        : base(Color.FromArgb(245, 158, 11), persistent ? new Pad(12, 10, 12, 12) : new Pad(12, 10, 12, 8)) // amber: a heads-up, not a block
    {
        _heading = new Label(title) { Font = BlockCard.Heading, Margin = BlockCard.LineMargin };
        _body = new Label(text) { Fore = BlockCard.Subtle, Margin = BlockCard.LineMargin };
        Root.Width = ContentWidth;
        Root.Add(_heading, _body);
        if (!persistent)
        {
            var ok = BlockCard.StyleButton(new FlatButton(click: Close), "OK", accent: true);
            ok.Align = Align.Right;
            ok.Margin = new Pad(0, 8, 0, 0);
            Root.Add(ok);
        }
        CreateCard();
    }

    /// <summary>Changes nothing when the words are the same.</summary>
    public void SetText(string title, string text)
    {
        _heading.Text = title;
        _body.Text = text;
    }
}
