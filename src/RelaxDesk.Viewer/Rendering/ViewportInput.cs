using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ViewportOptions _viewport=new(100,0,0);
    private bool _viewportInputReady { get => field && _reconnectCover is null; set; }
    private bool _updatingViewport;
    private int _viewportVideoWidth,_viewportVideoHeight;
    private ViewportOptions CurrentViewport=>Volatile.Read(ref _viewport);

    private void ConfigureViewport()
    {
        videoPanel.SizeChanged+=(_,_)=>ViewportBoundsChanged();DpiChanged+=(_,_)=>ViewportBoundsChanged();
        horizontalPan.ValueChanged+=(_,_)=>PanViewport();verticalPan.ValueChanged+=(_,_)=>PanViewport();
    }

    private void SetViewportZoom(int zoom)
    {
        var next=new ViewportOptions(zoom);if(!next.Valid)return;
        ReleaseHeldInputs();_viewportInputReady=false;Volatile.Write(ref _viewport,next);ApplyViewport();
        _sessionToolbar?.SetViewport(next,SetViewportZoom);RefreshDisplayMenu();
        SavePreferences();
    }

    private void PanViewport()
    {
        if(_updatingViewport)return;var current=CurrentViewport;
        var next=current with{PanX=horizontalPan.Maximum>0?horizontalPan.Value/horizontalPan.Maximum:.5,PanY=verticalPan.Maximum>0?verticalPan.Value/verticalPan.Maximum:.5};
        ReleaseHeldInputs();_viewportInputReady=false;Volatile.Write(ref _viewport,next);ApplyViewport();RefreshDisplayMenu();
    }

    private void ResetViewportPan()
    {_viewportInputReady=false;Volatile.Write(ref _viewport,CurrentViewport with{PanX=0,PanY=0});ApplyViewport();}

    private void ViewportBoundsChanged()
    {
        if(_updatingViewport)return;ReleaseHeldInputs();_viewportInputReady=false;
        Volatile.Write(ref _viewport,CurrentViewport with{});ApplyViewport();RefreshDisplayMenu();
        ScheduleWindowResolution();
    }

    private void SetViewportVideoSize(int width,int height)
    {
        if(_viewportVideoWidth==width&&_viewportVideoHeight==height)return;
        _viewportVideoWidth=width;_viewportVideoHeight=height;ResetViewportPan();
    }

    private bool TryViewportLayout(out ViewportLayout layout)
    {
        layout=default;var dpi=VisualTreeHelper.GetDpi(videoPanel);int width=(int)Math.Round(videoPanel.ActualWidth*dpi.DpiScaleX),height=(int)Math.Round(videoPanel.ActualHeight*dpi.DpiScaleY);
        if(width is <1 or >8192||height is <1 or >8192||_viewportVideoWidth<=0||_viewportVideoHeight<=0)return false;
        layout=VideoViewport.Calculate(width,height,_viewportVideoWidth,_viewportVideoHeight,CurrentViewport);return true;
    }

    private void ApplyViewport()
    {
        if(_updatingViewport)return;_updatingViewport=true;
        try
        {
            if(!TryViewportLayout(out var view))return;
            var dpi=VisualTreeHelper.GetDpi(videoPanel);var options=CurrentViewport;
            bool horizontal=false,vertical=false;
            if(options.Zoom!=0)
                for(int i=0;i<3;i++)
                {
                    horizontal=_viewportVideoWidth*options.Zoom/100d>(renderPanel.ActualWidth-(vertical?verticalPan.Width:0))*dpi.DpiScaleX;
                    vertical=_viewportVideoHeight*options.Zoom/100d>(renderPanel.ActualHeight-(horizontal?horizontalPan.Height:0))*dpi.DpiScaleY;
                }
            horizontalPan.Visibility=horizontal?Visibility.Visible:Visibility.Collapsed;
            verticalPan.Visibility=vertical?Visibility.Visible:Visibility.Collapsed;
            void Bar(ScrollBar bar,int source,int count,int total){bar.Maximum=total-count;bar.ViewportSize=count;bar.SmallChange=1;bar.LargeChange=Math.Max(1,count*.9);bar.Value=source;}
            Bar(horizontalPan,view.SourceX,view.SourceWidth,_viewportVideoWidth);Bar(verticalPan,view.SourceY,view.SourceHeight,_viewportVideoHeight);
            double originX=options.Zoom==100?Math.Round(view.OriginX):view.OriginX;
            double originY=options.Zoom==100?Math.Round(view.OriginY):view.OriginY;
            image.Width=_viewportVideoWidth*view.ScaleX/dpi.DpiScaleX;image.Height=_viewportVideoHeight*view.ScaleY/dpi.DpiScaleY;
            image.RenderTransform=new TranslateTransform(originX/dpi.DpiScaleX,originY/dpi.DpiScaleY);
            image.Clip=new RectangleGeometry(new Rect(view.SourceX*view.ScaleX/dpi.DpiScaleX,view.SourceY*view.ScaleY/dpi.DpiScaleY,view.DestinationWidth/dpi.DpiScaleX,view.DestinationHeight/dpi.DpiScaleY));
            RenderOptions.SetBitmapScalingMode(image, options.Zoom == 100 ? BitmapScalingMode.NearestNeighbor :
                (_sessionVideoPreferences ?? _preferences).ScalingFilter switch
                {
                    VideoScalingFilter.Linear => BitmapScalingMode.Linear,
                    VideoScalingFilter.NearestNeighbor => BitmapScalingMode.NearestNeighbor,
                    _ => BitmapScalingMode.HighQuality
                });
            _nativeView?.SetViewport(options);
            if((_nativeView is null||_nativeView.Visibility!=Visibility.Visible)&&image.Source is System.Windows.Media.Imaging.BitmapSource bitmap&&bitmap.PixelWidth==_viewportVideoWidth&&bitmap.PixelHeight==_viewportVideoHeight)
                _=Dispatcher.BeginInvoke(()=>ViewportDrawn(options),DispatcherPriority.Render);
        }
        finally{_updatingViewport=false;}
    }

    private void ViewportDrawn(ViewportOptions options)
    {
        if(_viewportVideoWidth<=0||_viewportVideoHeight<=0||!ReferenceEquals(CurrentViewport,options))return;
        bool wasReady=_viewportInputReady;
        _viewportInputReady=true;
        if(!wasReady)RefreshDisplayMenu();
    }

    private void EndViewport()
    {
        _viewportInputReady=false;_viewportVideoWidth=_viewportVideoHeight=0;
        _updatingViewport=true;horizontalPan.Visibility=verticalPan.Visibility=Visibility.Collapsed;_updatingViewport=false;
    }
}
