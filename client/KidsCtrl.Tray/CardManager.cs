using KidsCtrl.Shared;

namespace KidsCtrl.Tray;

/// <summary>
/// Keeps the cards at the bottom right: the downtime card at the bottom, the block cards above it. Repeated blocks of one
/// program update one card, and at most three cards show at once (the oldest closes). The same program closed again
/// within <see cref="Quiet"/> after its card went gets no new card. An answer to a request whose card the child closed
/// opens a new card, so the answer is never missed.
/// </summary>
sealed class CardManager(TrayPipeClient client)
{
    static readonly TimeSpan Quiet = TimeSpan.FromMinutes(1);
    const int Max = 3;
    const int Margin = 12;
    const int Gap = 10;
    readonly List<BlockCard> _cards = new();
    readonly Dictionary<string, DateTime> _closed = new(StringComparer.OrdinalIgnoreCase); // program -> when its card went
    DowntimeCard? _downtime;

    /// <summary>Replaces the one before.</summary>
    public void ShowDowntime(DowntimeCard card)
    {
        var old = _downtime;
        _downtime = card;
        old?.Close();
        card.Closed += () => { if (_downtime == card) _downtime = null; Reflow(); };
        card.SizeChanged += Reflow;
        Reflow();
        card.Show(activate: false);
    }

    public void OnBlocked(BlockNotice notice)
    {
        var existing = _cards.FirstOrDefault(c => !c.IsDisposed && c.Path.Equals(notice.Path, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Update(notice);
            existing.Raise();
            return;
        }
        var now = DateTime.UtcNow;
        foreach (var path in _closed.Where(c => now - c.Value >= Quiet).Select(c => c.Key).ToList()) _closed.Remove(path);
        if (_closed.ContainsKey(notice.Path)) return;
        Add(new BlockCard(client, notice));
    }

    public void OnRequestUpdated(RequestUpdate update)
    {
        var cards = _cards.Where(c => !c.IsDisposed &&
            (c.BlockId == update.BlockId || c.Path.Equals(update.Path, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var card in cards) card.ShowRequest(update);
        if (cards.Count == 0 && update.State is LocalRequestState.Approved or LocalRequestState.Denied or LocalRequestState.Failed)
            Add(BlockCard.ForAnswer(client, update));
    }

    public void OnAllowResult(string blockId, bool ok, string message, DateTimeOffset? until)
    {
        foreach (var card in _cards.Where(c => !c.IsDisposed && c.BlockId == blockId)) card.ShowAllowResult(ok, message, until);
    }

    public void OnError(string? blockId, string message)
    {
        if (blockId is null) return;
        foreach (var card in _cards.Where(c => !c.IsDisposed && c.BlockId == blockId)) card.ShowError(message);
    }

    void Add(BlockCard card)
    {
        card.Closed += () => { _cards.Remove(card); _closed[card.Path] = DateTime.UtcNow; Reflow(); };
        card.SizeChanged += Reflow; // a card grows or shrinks with its text
        _cards.Add(card);
        while (_cards.Count > Max)
        {
            var oldest = _cards[0];
            _cards.RemoveAt(0);
            oldest.Close();
        }
        Reflow();
        card.Show(activate: false);
    }

    void Reflow()
    {
        var area = Ui.Primary.WorkArea;
        int y = area.Bottom - Ui.Hidden.Scale(Margin);
        if (_downtime is { IsDisposed: false } dt)
        {
            var size = dt.Bounds.Size;
            y -= size.Height;
            dt.MoveTo(area.Right - size.Width - dt.Scale(Margin), y);
            y -= dt.Scale(Gap);
            dt.Raise();
        }
        // Newest at the bottom.
        for (int i = _cards.Count - 1; i >= 0; i--)
        {
            var card = _cards[i];
            if (card.IsDisposed) continue;
            var size = card.Bounds.Size;
            y -= size.Height;
            card.MoveTo(area.Right - size.Width - card.Scale(Margin), y);
            y -= card.Scale(Gap);
            card.Raise();
        }
    }
}
