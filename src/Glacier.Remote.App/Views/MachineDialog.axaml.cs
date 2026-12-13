using Avalonia.Controls;
using Avalonia.Input;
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
        ArgumentNullException.ThrowIfNull(entry);
        InitializeComponent();
        _target = entry;

        HeaderText.Text = isEdit ? "Edit Remote Machine" : "Add Remote Machine";
        Title = HeaderText.Text;

        NameBox.Text = entry.Name;
        HostBox.Text = entry.Host;
        PortBox.Text = entry.Port.ToString();
        ViewOnlyCheck.IsChecked = entry.ViewOnly;
        PskBox.Text = entry.Psk;
        NotesBox.Text = entry.Notes;

        PlatformBox.SelectedIndex = string.Equals(entry.Platform, "Windows", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;

        KeyDown += OnDialogKeyDown;
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(null);
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        string host = (HostBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            ShowValidationError("Host / LAN IP address is required.");
            HostBox.Focus();
            return;
        }

        if (host.Any(char.IsWhiteSpace))
        {
            ShowValidationError("Host / LAN IP address cannot contain whitespace.");
            HostBox.Focus();
            return;
        }

        if (!int.TryParse((PortBox.Text ?? "").Trim(), out int port) || port < 1 || port > 65535)
        {
            ShowValidationError("TCP port must be a number between 1 and 65535.");
            PortBox.Focus();
            return;
        }

        ClearValidationError();

        string name = (NameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) name = host;

        _target.Name = name;
        _target.Host = host;
        _target.Port = port;
        _target.Platform = PlatformBox.SelectedIndex == 1 ? "Windows" : "Linux";
        _target.ViewOnly = ViewOnlyCheck.IsChecked == true;
        _target.Psk = (PskBox.Text ?? "").Trim();
        _target.Notes = (NotesBox.Text ?? "").Trim();

        Close(_target);
    }

    private void ShowValidationError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorText.IsVisible = true;
    }

    private void ClearValidationError()
    {
        ValidationErrorText.Text = "";
        ValidationErrorText.IsVisible = false;
    }
}
