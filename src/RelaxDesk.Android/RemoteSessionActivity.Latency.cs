using Android.App;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Media;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    private Dialog? latencySheet;

    private void ShowLatencyDetails(RemoteDesktopSession active)
    {
        ResetTouchInput();
        var palette = AndroidTheme.GetPalette(this);
        latencySheet?.Dismiss();
        var sheet = latencySheet = FluentUi.CreateBottomSheet(this, palette, AndroidStrings.Get("session_latency_details"),
            insetBottom, out var body, out var sheetCard);
        sheet.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(latencySheet, sheet)) latencySheet = null;
        };
        var path = FluentUi.Notice(this, palette);
        path.TextSize = 12.5f;
        body.AddView(path, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(8)
        });
        TextView[] AddRow(LinearLayout parent, bool heading = false)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            parent.AddView(row);
            var cells = new TextView[4];
            for (int i = 0; i < cells.Length; i++)
            {
                var cell = new TextView(this)
                {
                    TextSize = 13, Gravity = i == 0 ? GravityFlags.Start : GravityFlags.End
                };
                cell.SetTextColor(heading ? palette.SecondaryText : palette.PrimaryText);
                cell.SetPadding(0, Dp(6), 0, Dp(6));
                if (heading) cell.SetTypeface(null, global::Android.Graphics.TypefaceStyle.Bold);
                row.AddView(cell, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, i == 0 ? 1.6f : 1f));
                cells[i] = cell;
            }
            return cells;
        }
        var header = AddRow(body, true);
        header[0].Text = AndroidStrings.Get("Latency.Title");
        header[1].Text = AndroidStrings.Get("Latency.Current");
        header[2].Text = AndroidStrings.Get("Latency.Mean");
        header[3].Text = "P95";
        var stages = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        var rows = Enum.GetValues<LatencyStage>().ToDictionary(stage => stage,
            stage => AddRow(stage <= LatencyStage.Skew ? body : stages));
        var note = FluentUi.Text(this, AndroidStrings.Get("Latency.Hint"), 12f, palette.SecondaryText);
        note.SetPadding(0, Dp(6), 0, Dp(10));
        body.AddView(note);
        var toggle = FluentUi.Button(this, palette, "", heightDp: 40, textSp: 13.5f);
        void SetExpanded(bool expanded)
        {
            if (expanded) FluentMotion.AnimateEntrance(stages, offsetDp: 8f, durationMs: FluentMotion.FastMs);
            else stages.Visibility = ViewStates.Gone;
            toggle.Text = (expanded ? "▴ " : "▾ ") + AndroidStrings.Get("Latency.Stages");
        }
        SetExpanded(false);
        toggle.Click += (_, _) => SetExpanded(stages.Visibility != ViewStates.Visible);
        body.AddView(toggle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(40)));
        body.AddView(stages);
        FluentUi.ShowBottomSheet(this, sheet, sheetCard);
        void Refresh()
        {
            if (!sheet.IsShowing) return;
            if (!ReferenceEquals(session, active) || IsFinishing || IsDestroyed || !foreground)
            {
                sheet.Dismiss();
                return;
            }
            var summaryLines = new List<string>(3) { active.VideoSettingsStatus };
            if (!string.IsNullOrEmpty(active.SessionPathStatus))
                summaryLines.Add(active.SessionPathStatus);
            if (active.AudioPathStatus is { Length: > 0 } audio)
                summaryLines.Add(audio);
            path.Text = string.Join("\n", summaryLines);
            path.Visibility = ViewStates.Visible;
            foreach (var (stage, cells) in rows)
            {
                if (stage > LatencyStage.Skew && stages.Visibility != ViewStates.Visible) continue;
                var values = active.Latency.Row(stage, AndroidStrings.Get);
                for (int i = 0; i < cells.Length; i++) cells[i].Text = values[i];
            }
            uiHandler?.PostDelayed(Refresh, 500);
        }
        Refresh();
    }
}
