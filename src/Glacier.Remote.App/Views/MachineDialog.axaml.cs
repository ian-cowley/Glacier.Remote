using Avalonia.Controls;
using Avalonia.Interactivity;
using Glacier.Remote.App.Models;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.App.Views;

public sealed partial class MachineDialog : Window
{
    private readonly MachineEntry _target;

    public MachineDialog() : this(new MachineEntry(), isEdit: false)
    {
    }

    public MachineDialog(MachineEntry entry, bool isEdit)
    {
        InitializeComponent();
        _target = entry;

        HeaderText.Text = isEdit ? "Edit Remote Machine" : "Add Remote Machine";
        Title = HeaderText.Text;

        NameBox.Text = entry.Name;
        HostBox.Text = entry.Host;
        PortBox.Text = entry.Port.ToString();
        ViewOnlyCheck.IsChecked = entry.ViewOnly;
        NotesBox.Text = entry.Notes;

        PlatformBox.SelectedIndex = entry.Platform switch
        {
            "Windows" => 1,
            "macOS" => 2,
            _ => 0
        };
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        string host = (HostBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            HostBox.Focus();
            return;
        }

        string name = (NameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) name = host;

        if (!int.TryParse(PortBox.Text, out int port) || port < 1 || port > 65535)
        {
            port = ProtocolConstants.DefaultControlPort;
        }

        _target.Name = name;
        _target.Host = host;
        _target.Port = port;
        _target.Platform = PlatformBox.SelectedIndex switch
        {
            1 => "Windows",
            2 => "macOS",
            _ => "Linux"
        };
        _target.ViewOnly = ViewOnlyCheck.IsChecked == true;
        _target.Notes = (NotesBox.Text ?? "").Trim();

        Close(_target);
    }
}
