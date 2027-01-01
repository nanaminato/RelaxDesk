using Android.Content;
using Android.Runtime;
using Android.Util;
using Android.Views;

namespace RelaxDesk.Mobile;

[Register("com/relaxdesk/viewer/DevicePreview")]
public sealed class DevicePreview(Context context, IAttributeSet attrs) : FrameLayout(context, attrs)
{
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        int width = MeasureSpec.GetSize(widthMeasureSpec);
        int height = (int)Math.Round(width * 9d / 16);
        base.OnMeasure(widthMeasureSpec, MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.Exactly));
    }
}
