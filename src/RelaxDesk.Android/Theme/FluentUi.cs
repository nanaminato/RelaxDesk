using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

/// <summary>Small builders for the Fluent-style surfaces used by the Viewer screens.</summary>
internal static class FluentUi
{
    public static int Dp(Context context, float value) =>
        (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);

    public static TextView Text(Context context, string text, float sizeSp, Color color, bool semibold = false)
    {
        var view = new TextView(context) { Text = text, TextSize = sizeSp };
        view.SetTextColor(color);
        if (semibold) view.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        view.SetIncludeFontPadding(false);
        return view;
    }

    public static TextView SectionLabel(Context context, ThemePalette palette, string text)
    {
        var view = Text(context, text, 13f, palette.SecondaryText, semibold: true);
        view.SetPadding(Dp(context, 4), Dp(context, 12), Dp(context, 4), Dp(context, 6));
        return view;
    }

    public static ImageView Icon(Context context, int resource, Color tint, float sizeDp)
    {
        var view = new ImageView(context);
        view.SetImageResource(resource);
        view.ImageTintList = ColorStateList.ValueOf(tint);
        view.SetScaleType(ImageView.ScaleType.FitCenter);
        view.SetPadding(0, 0, 0, 0);
        view.LayoutParameters = new LinearLayout.LayoutParams(Dp(context, sizeDp), Dp(context, sizeDp));
        return view;
    }

    public static FrameLayout IconTile(Context context, ThemePalette palette, int resource, float tileDp = 40,
        float iconDp = 22, Color? background = null, Color? tint = null)
    {
        var tile = new FrameLayout(context);
        tile.Background = AndroidTheme.MakeRounded(background ?? palette.AccentSubtleBg, Dp(context, tileDp * 0.28f));
        var icon = Icon(context, resource, tint ?? palette.AccentSubtleText, iconDp);
        tile.AddView(icon, new FrameLayout.LayoutParams(Dp(context, iconDp), Dp(context, iconDp))
        {
            Gravity = GravityFlags.Center
        });
        tile.LayoutParameters = new LinearLayout.LayoutParams(Dp(context, tileDp), Dp(context, tileDp));
        return tile;
    }

    public static ImageButton IconButton(Context context, ThemePalette palette, int resource, string contentDescription,
        Color? tint = null, float sizeDp = 44)
    {
        var button = new ImageButton(context);
        button.SetImageResource(resource);
        button.ImageTintList = ColorStateList.ValueOf(tint ?? palette.PrimaryText);
        button.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(context, sizeDp / 2f), palette.RippleColor);
        button.SetPadding(0, 0, 0, 0);
        button.SetScaleType(ImageView.ScaleType.CenterInside);
        button.ContentDescription = contentDescription;
        button.LayoutParameters = new LinearLayout.LayoutParams(Dp(context, sizeDp), Dp(context, sizeDp));
        return button;
    }

    public static Button Button(Context context, ThemePalette palette, string text, bool primary = false,
        bool danger = false, float heightDp = 44, float textSp = 14)
    {
        var button = new Button(context) { Text = text, TextSize = textSp, Gravity = GravityFlags.Center };
        button.SetAllCaps(false);
        button.StateListAnimator = null;
        button.Elevation = 0;
        button.BackgroundTintList = null;
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetMinHeight(0);
        button.SetMinimumHeight(Dp(context, heightDp));
        button.SetPadding(Dp(context, 14), 0, Dp(context, 14), 0);
        if (primary)
        {
            button.Background = AndroidTheme.MakeInteractive(palette.AccentBg, Dp(context, 8),
                Color.ParseColor("#33FFFFFF"));
            button.SetTextColor(palette.AccentText);
            button.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        }
        else if (danger)
        {
            button.Background = AndroidTheme.MakeInteractive(palette.DangerSubtleBg, Dp(context, 8), palette.RippleColor);
            button.SetTextColor(palette.DangerSubtleText);
            button.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        }
        else
        {
            button.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(context, 8),
                palette.RippleColor, palette.CardStroke, Dp(context, 1));
            button.SetTextColor(palette.ButtonNeutralText);
        }
        button.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(context, heightDp));
        return button;
    }

    public static TextView Chip(Context context, string text, Color background, Color foreground)
    {
        var chip = new TextView(context) { Text = text, TextSize = 12f };
        chip.SetTextColor(foreground);
        chip.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        chip.SetIncludeFontPadding(false);
        chip.SetPadding(Dp(context, 10), Dp(context, 4), Dp(context, 10), Dp(context, 4));
        chip.Background = AndroidTheme.MakeRounded(background, Dp(context, 999));
        chip.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent);
        return chip;
    }

    public static LinearLayout Card(Context context, ThemePalette palette, float radiusDp = 12, float padH = 16,
        float padV = 16)
    {
        var card = new LinearLayout(context) { Orientation = Orientation.Vertical };
        card.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(context, radiusDp), palette.CardStroke,
            Dp(context, 1));
        card.Elevation = palette.IsLight ? Dp(context, 1) : 0f;
        card.SetPadding(Dp(context, padH), Dp(context, padV), Dp(context, padH), Dp(context, padV));
        return card;
    }

    public static View Divider(Context context, ThemePalette palette)
    {
        var divider = new View(context);
        divider.SetBackgroundColor(palette.CardStroke);
        return divider;
    }

    public static TextView Notice(Context context, ThemePalette palette, string text = "")
    {
        var view = new TextView(context) { Text = text, TextSize = 13.5f };
        view.SetTextColor(palette.AccentSubtleText);
        view.SetTextIsSelectable(true);
        view.SetPadding(Dp(context, 12), Dp(context, 10), Dp(context, 12), Dp(context, 10));
        view.Background = AndroidTheme.MakeRounded(palette.AccentSubtleBg, Dp(context, 8));
        view.Visibility = string.IsNullOrEmpty(text) ? ViewStates.Gone : ViewStates.Visible;
        return view;
    }

    public static Switch Toggle(Context context, ThemePalette palette, string text, bool isChecked)
    {
        var toggle = new Switch(context) { Text = text, Checked = isChecked, TextSize = 14.5f };
        toggle.SetTextColor(palette.PrimaryText);
        int[][] states = [[global::Android.Resource.Attribute.StateChecked], [-global::Android.Resource.Attribute.StateChecked]];
        toggle.TrackTintList = new ColorStateList(states,
            [palette.AccentBg.ToArgb(), palette.CardStroke.ToArgb()]);
        toggle.ThumbTintList = new ColorStateList(states,
            [palette.AccentText.ToArgb(), palette.SecondaryText.ToArgb()]);
        toggle.SetMinHeight(Dp(context, 44));
        return toggle;
    }
}
