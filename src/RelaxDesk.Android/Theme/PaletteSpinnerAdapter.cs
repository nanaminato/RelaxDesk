using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace RelaxDesk.Mobile;

/// <summary>Spinner items use the app palette instead of the platform theme's default text color.</summary>
internal sealed class PaletteSpinnerAdapter : ArrayAdapter<string>
{
    readonly Color textColor;

    public PaletteSpinnerAdapter(Context context, string[] items, Color textColor)
        : base(context, global::Android.Resource.Layout.SimpleSpinnerItem, items)
    {
        this.textColor = textColor;
        SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
    }

    public override View GetView(int position, View? convertView, ViewGroup parent)
    {
        var view = base.GetView(position, convertView, parent);
        if (view is TextView text) text.SetTextColor(textColor);
        return view;
    }

    public override View? GetDropDownView(int position, View? convertView, ViewGroup? parent)
    {
        var view = base.GetDropDownView(position, convertView, parent);
        if (view is TextView text) text.SetTextColor(textColor);
        return view;
    }
}
