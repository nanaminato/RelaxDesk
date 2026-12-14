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
        var sheet = latencySheet = new Dialog(this);
        sheet.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(latencySheet, sheet)) latencySheet = null;
        };
        sheet.RequestWindowFeature((int)WindowFeatures.NoTitle);
        var scroll = new ScrollView(this);
        var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(16), Dp(16), Dp(16), Dp(24));
        body.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(16), palette.CardStroke, Dp(1));
        scroll.AddView(body);
        var path = new TextView(this) { TextSize = 13 };
        path.SetTextColor(palette.PrimaryText);
        body.AddView(path);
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
                cell.SetTextColor(palette.PrimaryText);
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
        var note = new TextView(this) { TextSize = 12, Text = AndroidStrings.Get("Latency.Hint") };
        note.SetTextColor(palette.PrimaryText);
        body.AddView(note);
        var toggle = new Button(this);
        void SetExpanded(bool expanded)
        {
            stages.Visibility = expanded ? ViewStates.Visible : ViewStates.Gone;
            toggle.Text = (expanded ? "▴ " : "▾ ") + AndroidStrings.Get("Latency.Stages");
        }
        SetExpanded(false);
        toggle.Click += (_, _) => SetExpanded(stages.Visibility != ViewStates.Visible);
        body.AddView(toggle);
        body.AddView(stages);
        sheet.SetContentView(scroll);
        var window = sheet.Window!;
        window.SetGravity(GravityFlags.Bottom);
        window.SetBackgroundDrawableResource(global::Android.Resource.Color.Transparent);
        sheet.Show();
        window.SetLayout(Math.Min(Resources!.DisplayMetrics!.WidthPixels, Dp(580)), ViewGroup.LayoutParams.WrapContent);
        void Refresh()
        {
            if (!sheet.IsShowing) return;
            if (!ReferenceEquals(session, active) || IsFinishing || IsDestroyed || !foreground)
            {
                sheet.Dismiss();
                return;
            }
            path.Text = active.VideoSettingsStatus + "\n" + active.SessionPathStatus +
                (active.AudioPathStatus is { } audio ? "\n" + audio : "");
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
