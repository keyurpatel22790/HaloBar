using HaloBar.Services;
using SkiaSharp;

namespace HaloBar.UI.Panels;

/// <summary>
/// Reminders typed in plain words ("call mum at 6:30pm", "stretch in 45m") on the left,
/// the to-do list on the right.
/// </summary>
internal sealed class RemindersPanel : Panel
{
    private readonly TextField _reminder;
    private readonly TextField _todo;
    private ReminderRepeat _repeat;
    private Spring _scroll = new(0, 300, 1);

    public RemindersPanel(Hub hub) : base(hub)
    {
        _reminder = new TextField("Remind me to… (at 6pm, in 20m, tomorrow 9am)", text =>
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var r = Hub.Reminders.Add(text, _repeat);
            _reminder!.Clear();
            Hub.ShowHud(new Hud(HudIcon.Alarm, r.Text, Detail: When(r.Due)));
        });
        _todo = new TextField("Add a to-do", text =>
        {
            Hub.Reminders.AddTodo(text);
            _todo!.Clear();
        });
    }

    public override string Title => "Reminders";
    public override void Icon(SKCanvas c, float cx, float cy, float size, SKColor color) => Icons.Alarm(c, cx, cy, size, color);
    public override bool Available => Hub.Settings.RemindersPanel;
    public override double FrameInterval => 0.5;

    /// <summary>Focuses the reminder box (the new-reminder hotkey).</summary>
    public TextField ReminderField => _reminder;

    public override IEnumerable<(string Label, Action Click)> Actions =>
        Hub.Reminders.Todos.Any(t => t.Done) ? [("Clear done", Hub.Reminders.ClearDoneTodos)] : [];

    public override void Update(double dt) => _scroll.Step(dt);

    public override bool Wheel(float notches)
    {
        var max = Math.Max(0, Hub.Reminders.Reminders.Count * 26 - 90);
        _scroll.Target = Math.Clamp(_scroll.Target - notches * 26, 0, max);
        return true;
    }

    public override void Draw(Ui ui, SKRect body)
    {
        const float E = 16f;
        var split = body.Left + Math.Min(338f, body.Width * 0.62f);

        // ─────────────── Left column: Reminders ───────────────
        ui.SectionLabel("Reminders", body.Left + E, body.Top + 14);
        ui.Field(_reminder, new SKRect(body.Left + E, body.Top + 22, split - 92, body.Top + 48), 12);
        var repeatLabel = _repeat switch
        {
            ReminderRepeat.Daily => "Daily",
            ReminderRepeat.Weekdays => "Weekdays",
            ReminderRepeat.Weekly => "Weekly",
            _ => "Once",
        };
        ui.Chip(split - 86, body.Top + 35, repeatLabel, () => _repeat = (ReminderRepeat)(((int)_repeat + 1) % 4), _repeat != ReminderRepeat.None, 11f);

        // Quick timers: one tap starts a countdown (shows on the pill, chimes when done).
        var tx = body.Left + E;
        ui.Text("Timer", tx, body.Top + 66, 44, 10.5f, Theme.Weight.SemiBold, Theme.Dim);
        tx += ui.Measure("Timer", 10.5f, Theme.Weight.SemiBold) + 10;
        foreach (var (label, mins) in new[] { ("5m", 5), ("10m", 10), ("15m", 15), ("25m", 25), ("45m", 45) })
        {
            var m = mins;
            tx = ui.Chip(tx, body.Top + 62, label, () =>
            {
                var r = Hub.Reminders.AddIn(TimeSpan.FromMinutes(m), $"{m}-minute timer");
                Hub.ShowHud(new Hud(HudIcon.Timer, r.Text, Detail: When(r.Due)));
            }, size: 10.5f).Right + 6;
        }

        var list = Hub.Reminders.Reminders;
        var area = new SKRect(body.Left + E - 4, body.Top + 82, split - 10, body.Bottom - 6);
        if (list.Count == 0)
        {
            Icons.Alarm(ui.Canvas, area.MidX, area.MidY - 6, 20, Theme.Faint);
            ui.Text("No reminders yet", area.MidX, area.MidY + 18, area.Width, 11.5f, Theme.Weight.Regular, Theme.Faint, SKTextAlign.Center);
        }
        ui.Canvas.Save();
        ui.Canvas.ClipRect(area);
        var y = area.Top + 15 - (float)_scroll.Value;
        foreach (var r in list)
        {
            var repeating = r.Repeat != ReminderRepeat.None;
            var soon = (r.Due - DateTime.Now).TotalMinutes < 60;
            var row = new SKRect(area.Left + 2, y - 14, area.Right - 2, y + 10);
            var hover = ui.Hovering(row);
            if (hover) ui.Fill(row, 9, Theme.Overlay(16));
            Icons.Alarm(ui.Canvas, row.Left + 13, y - 2, 13, repeating || soon ? Theme.Accent : Theme.Dim);
            // "when" as a small pill on the right
            var when = When(r.Due);
            var pw = ui.Measure(when, 10, Theme.Weight.SemiBold) + 16;
            var pill = new SKRect(row.Right - (hover ? 32 : 10) - pw, y - 10, row.Right - (hover ? 32 : 10), y + 8);
            ui.Fill(pill, 9, soon ? Theme.Accent : Theme.Overlay(26));
            ui.Text(when, pill.MidX, y + 3.6f, pw, 10, Theme.Weight.SemiBold, soon ? Theme.OnAccent : Theme.Dim, SKTextAlign.Center);
            ui.Text(r.Text, row.Left + 28, y, pill.Left - (row.Left + 28) - 8, 12.5f, Theme.Weight.Regular, Theme.Text);
            var chosen = r;
            if (hover) ui.IconButton(row.Right - 12, y - 1, 8, Icons.Close, () => Hub.Reminders.Remove(chosen));
            y += 26;
        }
        ui.Canvas.Restore();

        // ─────────────── Divider ───────────────
        using (var line = new SKPaint { Color = Theme.Overlay(20), StrokeWidth = 1 })
            ui.Canvas.DrawLine(split, body.Top + 10, split, body.Bottom - 10, line);

        // ─────────────── Right column: To-do ───────────────
        var todos = Hub.Reminders.Todos;
        var done = todos.Count(t => t.Done);
        ui.SectionLabel("To-do", split + 16, body.Top + 14);
        if (todos.Count > 0)
            ui.Text($"{done}/{todos.Count}", body.Right - E, body.Top + 13, 60, 10.5f, Theme.Weight.SemiBold, done == todos.Count && done > 0 ? new SKColor(0x34, 0xC7, 0x59) : Theme.Dim, SKTextAlign.Right);
        ui.Field(_todo, new SKRect(split + 16, body.Top + 22, body.Right - E, body.Top + 48), 12);

        if (todos.Count == 0)
        {
            Icons.Check(ui.Canvas, (split + body.Right) / 2, body.Top + 92, 18, Theme.Faint);
            ui.Text("All clear", (split + body.Right) / 2, body.Top + 114, body.Right - split, 11.5f, Theme.Weight.Regular, Theme.Faint, SKTextAlign.Center);
        }
        y = body.Top + 68;
        foreach (var item in todos.Take(5))
        {
            var row = new SKRect(split + 12, y - 12, body.Right - E + 2, y + 10);
            if (ui.Hovering(row)) ui.Fill(row, 8, Theme.Overlay(14));
            var cx = split + 24;
            if (item.Done)
            {
                ui.Circle(cx, y - 2, 7, Theme.Accent);
                Icons.Check(ui.Canvas, cx, y - 2, 9, Theme.OnAccent);
            }
            else ui.Ring(cx, y - 2, 6.5f, Theme.Dim, 1.4f);
            ui.Text(item.Text, split + 38, y, body.Right - split - 58, 12, Theme.Weight.Regular, item.Done ? Theme.Faint : Theme.Text);
            var chosen = item;
            ui.Hit(new SKRect(split + 12, y - 12, body.Right - 34, y + 8), () => Hub.Reminders.ToggleTodo(chosen));
            if (ui.Hovering(row)) ui.IconButton(body.Right - E - 2, y - 2, 8, Icons.Close, () => Hub.Reminders.RemoveTodo(chosen));
            y += 23;
        }
        if (todos.Count > 5)
            ui.Text($"+{todos.Count - 5} more", split + 20, y + 2, 120, 10f, Theme.Weight.Regular, Theme.Faint);
    }

    public static string When(DateTime due)
    {
        var now = DateTime.Now;
        var minutes = (due - now).TotalMinutes;
        if (minutes < 60) return $"in {Math.Max(1, Math.Ceiling(minutes))} min";
        if (due.Date == now.Date) return Prefs.Time(due);
        if (due.Date == now.Date.AddDays(1)) return "Tomorrow " + Prefs.Time(due);
        return due.ToString("ddd ") + Prefs.Time(due);
    }
}
