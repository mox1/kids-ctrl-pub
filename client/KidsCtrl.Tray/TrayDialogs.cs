using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>The tray menu's popups for a parent at the PC: the family's unlock password, then how long.</summary>
static class TrayDialogs
{
    /// <summary>Null when cancelled. <paramref name="error"/>: why the last one was refused.</summary>
    public static string? Password(string title, string? error)
    {
        var dialog = new Dialog();
        var box = new Edit { Password = true, Width = 300 };
        dialog.Root.Add(new Label("Parent password:"), box);
        if (error != null) dialog.Root.Add(new Label(error) { MaxWidth = 320, Fore = Color.Firebrick });
        return dialog.Run(title, box) && box.Text.Length > 0 ? box.Text : null;
    }

    /// <summary>A choice's minutes, or the minutes typed under "Custom". Null when cancelled.</summary>
    public static int? Minutes(string title, string text, (int Minutes, string Label)[] choices, int maxMinutes)
    {
        var dialog = new Dialog();
        var radios = choices.Select((c, i) => new Check(c.Label, i == 0) { Radio = true, Group = i == 0, Tag = c.Minutes, Align = Align.Left }).ToList();
        var custom = new Check("Custom (minutes):", radios.Count == 0) { Radio = true, Group = radios.Count == 0, Align = Align.Left };
        var minutes = new NumberBox(1, maxMinutes, Math.Min(90, maxMinutes)) { Margin = new Pad(22, 0, 0, 0), Align = Align.Left };
        // Typing a number chooses Custom.
        minutes.Focused = () =>
        {
            foreach (var r in radios) r.Checked = false;
            custom.Checked = true;
        };
        dialog.Root.Add(new Label(text) { MaxWidth = 360, Margin = new Pad(0, 0, 0, 8) });
        dialog.Root.Add([.. radios, custom, minutes]);
        if (!dialog.Run(title, radios.Count > 0 ? radios[0] : custom)) return null;
        return custom.Checked ? minutes.Value : (int)radios.First(r => r.Checked).Tag!;
    }

    /// <summary>A small always-on-top dialog with OK and Cancel under its content.</summary>
    sealed class Dialog : Window
    {
        bool _ok;

        public Dialog()
        {
            Font = new FontSpec("Segoe UI", 10f);
            Root.Padding = new Pad(14);
            Accept = () => Finish(true);
            Cancel = () => Finish(false);
        }

        /// <summary>True for OK.</summary>
        public bool Run(string title, Ctl first)
        {
            Root.Add(new Row(new Button("OK", () => Finish(true)) { Default = true }, new Button("Cancel", () => Finish(false)) { Margin = new Pad(6, 0, 0, 0) })
                { Margin = new Pad(0, 12, 0, 0), Align = Align.Left });
            var screen = Ui.AtCursor().WorkArea;
            Create(title, WS_POPUP | WS_CAPTION | WS_SYSMENU, WS_EX_DLGMODALFRAME | WS_EX_TOPMOST, Ui.Hidden.Handle, screen.Location);
            var size = Bounds.Size;
            MoveTo(screen.X + (screen.Width - size.Width) / 2, screen.Y + (screen.Height - size.Height) / 2);
            Show();
            first.Focus();
            Ui.RunModal(this);
            return _ok;
        }

        void Finish(bool ok)
        {
            _ok = ok;
            Close();
        }
    }
}
