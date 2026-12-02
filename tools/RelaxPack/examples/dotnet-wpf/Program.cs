using System;
using System.Windows;
using System.Windows.Controls;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--smoke"])
            return new Border().Child is null ? 0 : 1;

        return new Application().Run(new Window
        {
            Title = "Hello from WPF",
            Content = new TextBlock { Text = "Example WPF application", Margin = new Thickness(24) },
            SizeToContent = SizeToContent.WidthAndHeight
        });
    }
}
