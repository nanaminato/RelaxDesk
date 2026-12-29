using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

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
        tile.Background = AndroidTheme.MakeRounded(background ?? palette.AccentSubtleBg, Dp(context, 10));
        var icon = Icon(context, resource, tint ?? palette.AccentSubtleText, iconDp);
        tile.AddView(icon, new FrameLayout.LayoutParams(Dp(context, iconDp), Dp(context, iconDp))
        {
            Gravity = GravityFlags.Center
        });
        tile.LayoutParameters = new LinearLayout.LayoutParams(Dp(context, tileDp), Dp(context, tileDp));
        return tile;
    }

    public static ImageButton IconButton(Context context, ThemePalette palette, int resource, string contentDescription,
        Color? tint = null, float sizeDp = 48)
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
        bool danger = false, float heightDp = 48, float textSp = 14)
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

    public static ScrollView CreateScrollView(Context context, bool fillViewport = false,
        int padLeftDp = 0, int padTopDp = 0, int padRightDp = 0, int padBottomDp = 0)
    {
        var scroll = new ScrollView(context)
        {
            FillViewport = fillViewport,
            ScrollBarStyle = ScrollbarStyles.OutsideOverlay
        };
        scroll.SetClipToPadding(false);
        if (padLeftDp > 0 || padTopDp > 0 || padRightDp > 0 || padBottomDp > 0)
            scroll.SetPadding(Dp(context, padLeftDp), Dp(context, padTopDp), Dp(context, padRightDp), Dp(context, padBottomDp));
        return scroll;
    }

    public static Dialog CreateBottomSheet(Activity activity, ThemePalette palette, string title, int bottomInsetPx,
        out LinearLayout body, out LinearLayout sheetCard)
    {
        var sheet = new Dialog(activity);
        sheet.RequestWindowFeature((int)WindowFeatures.NoTitle);

        var outer = new FrameLayout(activity);
        outer.SetPadding(Dp(activity, 8), Dp(activity, 20), Dp(activity, 8), Dp(activity, 8) + bottomInsetPx);

        var card = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        card.Background = AndroidTheme.MakeRounded(palette.CardBackground, Dp(activity, 20), palette.CardStroke, Dp(activity, 1));
        card.Elevation = Dp(activity, 8);
        // Reserve an 18dp right gutter inside the ScrollView so OutsideOverlay scrollbars stay well clear of content.
        card.SetPadding(Dp(activity, 20), Dp(activity, 10), Dp(activity, 6), Dp(activity, 16));

        var handle = new View(activity);
        handle.Background = AndroidTheme.MakeRounded(palette.CardStroke, Dp(activity, 2));
        handle.LayoutParameters = new LinearLayout.LayoutParams(Dp(activity, 36), Dp(activity, 4))
        {
            Gravity = GravityFlags.CenterHorizontal,
            RightMargin = Dp(activity, 14)
        };
        card.AddView(handle);

        var header = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(0, Dp(activity, 6), Dp(activity, 14), Dp(activity, 8));
        header.AddView(Text(activity, title, 19f, palette.PrimaryText, semibold: true),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var close = IconButton(activity, palette, Resource.Drawable.ic_fluent_dismiss_24,
            AndroidStrings.Get("cancel"), palette.SecondaryText, 48);
        close.Click += (_, _) => sheet.Dismiss();
        header.AddView(close, new LinearLayout.LayoutParams(Dp(activity, 48), Dp(activity, 48)));
        card.AddView(header);

        var content = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var scroll = CreateScrollView(activity, padRightDp: 18);
        scroll.AddView(content);
        card.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        outer.AddView(card, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));
        sheet.SetContentView(outer);

        var window = sheet.Window!;
        window.SetGravity(GravityFlags.Bottom | GravityFlags.CenterHorizontal);
        window.SetBackgroundDrawableResource(global::Android.Resource.Color.Transparent);

        body = content;
        sheetCard = card;
        return sheet;
    }

    public static void ShowBottomSheet(Activity activity, Dialog sheet, View sheetCard)
    {
        sheet.Show();
        sheet.Window?.SetLayout(Math.Min(activity.Resources!.DisplayMetrics!.WidthPixels, Dp(activity, 580)),
            ViewGroup.LayoutParams.WrapContent);
        FluentMotion.AnimateSheetIn(sheetCard);
    }

    public static Spinner StyledSpinner(Context context, ThemePalette palette, string[] items)
    {
        var spinner = new Spinner(context);
        spinner.Adapter = new PaletteSpinnerAdapter(context, items, palette.PrimaryText);
        spinner.Background = AndroidTheme.MakeRounded(palette.ButtonNeutralBg, Dp(context, 10), palette.CardStroke, Dp(context, 1));
        spinner.SetPopupBackgroundDrawable(AndroidTheme.MakeRounded(palette.CardBackground, Dp(context, 12), palette.CardStroke, Dp(context, 1)));
        spinner.SetMinimumHeight(Dp(context, 46));
        spinner.SetPadding(Dp(context, 12), Dp(context, 6), Dp(context, 12), Dp(context, 6));
        return spinner;
    }

    public static void ShowChoiceSheet(Activity activity, ThemePalette palette, string title, string[] items,
        int selectedIndex, Action<int> onSelected, int bottomInsetPx = 0)
    {
        var sheet = CreateBottomSheet(activity, palette, title, bottomInsetPx, out var body, out var card);
        for (int i = 0; i < items.Length; i++)
        {
            int idx = i;
            bool selected = idx == selectedIndex;
            var row = new LinearLayout(activity) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(activity, 14), Dp(activity, 12), Dp(activity, 14), Dp(activity, 12));
            row.SetMinimumHeight(Dp(activity, 48));
            row.Background = AndroidTheme.MakeInteractive(
                selected ? palette.AccentSubtleBg : Color.Transparent, Dp(activity, 10), palette.RippleColor);

            var label = Text(activity, items[idx], 15f,
                selected ? palette.AccentSubtleText : palette.PrimaryText, semibold: selected);
            row.AddView(label, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            if (selected)
            {
                row.AddView(Icon(activity, Resource.Drawable.ic_fluent_check_circle_24, palette.AccentSubtleText, 20),
                    new LinearLayout.LayoutParams(Dp(activity, 20), Dp(activity, 20)) { LeftMargin = Dp(activity, 10) });
            }

            row.Click += (_, _) =>
            {
                sheet.Dismiss();
                onSelected(idx);
            };
            body.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = Dp(activity, 4)
            });
        }
        ShowBottomSheet(activity, sheet, card);
    }

    public static LinearLayout SheetActions(Context context, ThemePalette palette, string cancelText, string applyText,
        Action onCancel, Action onApply)
    {
        var row = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);
        row.SetPadding(0, Dp(context, 16), 0, 0);

        var cancel = Button(context, palette, cancelText, heightDp: 48);
        cancel.Click += (_, _) => onCancel();
        var apply = Button(context, palette, applyText, primary: true, heightDp: 48);
        apply.Click += (_, _) => onApply();

        row.AddView(cancel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(context, 48))
        {
            RightMargin = Dp(context, 10)
        });
        row.AddView(apply, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(context, 48)));
        return row;
    }
}
