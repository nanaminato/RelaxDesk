using Android.App;
using Android.Content;
using Android.Text;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using RelaxDesk.Mobile.Media.Input;

namespace RelaxDesk.Mobile;

internal static class KeyboardInputModeDialog
{
    static readonly KeyboardInputMode[] Modes =
        [KeyboardInputMode.Auto, KeyboardInputMode.ScancodePreferred, KeyboardInputMode.TextInput];

    public static string Label(KeyboardInputMode mode, bool hostSupportsPolicy = true) =>
        AndroidStrings.Get(mode switch
        {
            KeyboardInputMode.ScancodePreferred => hostSupportsPolicy
                ? "keyboard_input_mode_scancode" : "keyboard_input_mode_scancode_legacy",
            KeyboardInputMode.TextInput => "keyboard_input_mode_text",
            _ => "keyboard_input_mode_auto"
        });

    static string Description(KeyboardInputMode mode) => AndroidStrings.Get(mode switch
    {
        KeyboardInputMode.ScancodePreferred => "keyboard_input_mode_scancode_hint",
        KeyboardInputMode.TextInput => "keyboard_input_mode_text_hint",
        _ => "keyboard_input_mode_auto_hint"
    });

    public static AlertDialog.Builder Create(Context context, KeyboardInputMode current,
        Action<KeyboardInputMode> select, bool hostSupportsPolicy = true)
    {
        var builder = AndroidTheme.CreateDialogBuilder(context);
        var labels = Modes.Select(mode => Label(mode, hostSupportsPolicy)).ToArray();
        var adapter = new ModeAdapter(builder.Context ?? context, labels, AndroidTheme.GetPalette(context));
        return builder.SetTitle(AndroidStrings.Get("keyboard_input_mode_title"))!
            .SetSingleChoiceItems(adapter, Math.Max(0, Array.IndexOf(Modes, current)), (sender, e) =>
            {
                (sender as Dialog)?.Dismiss();
                select(Modes[e.Which]);
            })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!;
    }

    // Keep the native checked row and let the hint wrap on narrow screens.
    sealed class ModeAdapter(Context context, string[] labels, ThemePalette palette)
        : ArrayAdapter<string>(context, global::Android.Resource.Layout.SimpleListItemSingleChoice, labels)
    {
        public override View GetView(int position, View? convertView, ViewGroup parent)
        {
            var row = (CheckedTextView)base.GetView(position, convertView, parent);
            if (convertView is null)
            {
                row.SetSingleLine(false);
                row.Ellipsize = null;
                if (row.LayoutParameters is { } layout) layout.Height = ViewGroup.LayoutParams.WrapContent;
                int padding = (int)Math.Round(12 * parent.Resources!.DisplayMetrics!.Density);
                row.SetPaddingRelative(row.PaddingStart, padding, row.PaddingEnd, padding);
            }

            string title = GetItem(position)!;
            var text = new SpannableString(title + "\n" + Description(Modes[position]));
            int start = title.Length + 1;
            text.SetSpan(new RelativeSizeSpan(0.85f), start, text.Length(), SpanTypes.ExclusiveExclusive);
            text.SetSpan(new ForegroundColorSpan(palette.SecondaryText), start, text.Length(), SpanTypes.ExclusiveExclusive);
            row.TextFormatted = text;
            return row;
        }
    }
}
