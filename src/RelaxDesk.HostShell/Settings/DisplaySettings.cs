using RelaxDesk.SharedUI;
using System.Windows.Controls;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Display;
using RelaxDesk.HostShell.Settings;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private ComboBox DisplayChoice => displaySettings.Choice;
    private Button RefreshDisplaysButton => displaySettings.Refresh;
    private TextBlock DisplayHint => displaySettings.Hint;
    private string? SelectedDisplay=>(DisplayChoice.SelectedItem as ComboBoxItem)?.Tag as string;
    private bool _enumeratingDisplays;
    internal bool DisplayConfigurationEnabled=>DisplayChoice.IsEnabled;
    internal int DisplayChoiceCount=>DisplayChoice.Items.Count;
    internal bool DisplayEnumerationFinished=>!_enumeratingDisplays;

    private void ConfigureDisplaySettings()
    {
        DisplayChoice.SelectionChanged += (_, _) =>
        {
            if (DisplayChoice.SelectedItem is ComboBoxItem selected)
                displayOverview.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Content") { Source = selected });
        };
        RefreshDisplaysButton.Click+=async(_,_)=>await RefreshDisplays();Loaded+=async(_,_)=>await RefreshDisplays();
    }

    private async Task RefreshDisplays()
    {
        if(Host.Running||RestartPending||_enumeratingDisplays)return;_enumeratingDisplays=true;RefreshDisplaysButton.IsEnabled=false;
        try
        {
            string? selected = SelectedDisplay;
            var (displays, virtualDisplays) = await Task.Run(() => (WindowsDisplays.Enumerate(), WindowsDisplays.ReadVirtualDisplayIds()));
            if (Host.Running || RestartPending) return;
            DisplayChoice.Items.Clear();DisplayChoice.Items.Add(LocalizedText.Bind(new ComboBoxItem{Tag=null},"Content","Ui.DisplaySettings.Text081"));
            foreach (var display in displays)
                DisplayChoice.Items.Add(LocalizedText.Bind(LocalizedText.Bind(new ComboBoxItem { Tag = display.Id }, "Content",
                    () => virtualDisplays.Contains(display.Id) ? Strings.Format("Host.VirtualDisplayChoice", display) : display.ToString()),
                    "ToolTip", "Ui.DisplaySettings.Text161", display.Bounds.X, display.Bounds.Y, display.Rotation));
            var union = DisplayTopology.Union(displays);
            if (DisplayTopology.FitsFrame(union) || displays.All(display => DisplayTopology.FitsFrame(display.Bounds)))
                DisplayChoice.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = "all" }, "Content", "Ui.DisplaySettings.Text118", union.Width, union.Height));
            DisplayChoice.SelectedItem=DisplayChoice.Items.Cast<ComboBoxItem>().FirstOrDefault(item=>Equals(item.Tag,selected))??DisplayChoice.Items[0];
            LocalizedText.Bind(DisplayHint,"Text","Ui.DisplaySettings.Text229");
        }
        catch(Exception){LocalizedText.Bind(DisplayHint,"Text","Ui.DisplaySettings.Text288");}
        finally{_enumeratingDisplays=false;RefreshDisplaysButton.IsEnabled=!Host.Running&&!RestartPending;}
    }

    private void SetDisplayConfigurationEnabled(bool enabled){DisplayChoice.IsEnabled=enabled;RefreshDisplaysButton.IsEnabled=enabled&&!_enumeratingDisplays;}
}
