using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Glacier.Remote.App.Models;
using Glacier.Remote.App.Views;
using Xunit;

namespace Glacier.Remote.Tests;

public sealed class UiChromeAndMojibakeAuditTests
{
    private static readonly string[] BrokenPlaceholders =
    [
        "TODO",
        "TBD",
        "Placeholder",
        "???"
    ];

    private static readonly string[] MojibakeMarkers =
    [
        "\u00E2\u0161\u00A1",
        "\u00F0\u0178",
        "\u00E2\u20AC\u00A2",
        "\u00E2\u20AC\u201D",
        "\u00E2\u2014",
        "\u00C3\u2014",
        "\uFFFD"
    ];

    private static string FindAppSourceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Glacier.Remote.App");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Glacier.Remote/src/Glacier.Remote.App from AppContext.BaseDirectory.");
    }

    private static void AssertCleanText(string? text, string context)
    {
        if (string.IsNullOrEmpty(text)) return;

        foreach (string placeholder in BrokenPlaceholders)
        {
            if (placeholder == "???")
            {
                Assert.DoesNotContain(placeholder, text, StringComparison.Ordinal);
            }
            else
            {
                Assert.False(
                    Regex.IsMatch(text, $@"\b{Regex.Escape(placeholder)}\b", RegexOptions.IgnoreCase),
                    $"Found placeholder '{placeholder}' in {context}: '{text}'");
            }
        }

        foreach (string marker in MojibakeMarkers)
        {
            Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
        }
    }

    private static void AuditWindowTree(Window window, string windowName)
    {
        AssertCleanText(window.Title, $"{windowName}.Title");
        Assert.False(string.IsNullOrWhiteSpace(window.Title), $"{windowName}.Title must not be empty.");

        foreach (var tb in window.GetVisualDescendants().Concat<object>(window.GetLogicalDescendants()).OfType<TextBlock>().Distinct())
        {
            AssertCleanText(tb.Text, $"{windowName}.TextBlock({tb.Name})");
        }

        foreach (var textBox in window.GetVisualDescendants().Concat<object>(window.GetLogicalDescendants()).OfType<TextBox>().Distinct())
        {
            AssertCleanText(textBox.Watermark, $"{windowName}.TextBox.Watermark({textBox.Name})");
            AssertCleanText(textBox.Text, $"{windowName}.TextBox.Text({textBox.Name})");
            string? tip = ToolTip.GetTip(textBox) as string;
            AssertCleanText(tip, $"{windowName}.TextBox.ToolTip({textBox.Name})");
            Assert.False(
                string.IsNullOrWhiteSpace(AutomationProperties.GetName(textBox)),
                $"TextBox '{textBox.Name}' in {windowName} must set AutomationProperties.Name.");
        }

        foreach (var cb in window.GetLogicalDescendants().OfType<ComboBox>())
        {
            Assert.False(
                string.IsNullOrWhiteSpace(AutomationProperties.GetName(cb)),
                $"ComboBox '{cb.Name}' in {windowName} must set AutomationProperties.Name.");
            foreach (var item in cb.Items.OfType<ComboBoxItem>())
            {
                AssertCleanText(item.Content as string, $"{windowName}.ComboBoxItem");
            }
        }

        foreach (var check in window.GetLogicalDescendants().OfType<CheckBox>())
        {
            AssertCleanText(check.Content as string, $"{windowName}.CheckBox({check.Name})");
            Assert.False(
                string.IsNullOrWhiteSpace(AutomationProperties.GetName(check)),
                $"CheckBox '{check.Name}' in {windowName} must set AutomationProperties.Name.");
        }

        foreach (var btn in window.GetVisualDescendants().Concat<object>(window.GetLogicalDescendants()).OfType<Button>().Distinct())
        {
            string? contentStr = btn.Content as string;
            string? tip = ToolTip.GetTip(btn) as string;
            string? a11yName = AutomationProperties.GetName(btn);
            AssertCleanText(contentStr, $"{windowName}.Button.Content({btn.Name})");
            AssertCleanText(tip, $"{windowName}.Button.ToolTip({btn.Name})");
            AssertCleanText(a11yName, $"{windowName}.Button.AutomationName({btn.Name})");

            // Every button in Glacier.Remote.App must carry an accessible AutomationProperties.Name and tooltip.
            Assert.False(
                string.IsNullOrWhiteSpace(a11yName),
                $"Button '{btn.Name ?? contentStr}' in {windowName} must set AutomationProperties.Name.");
            Assert.False(
                string.IsNullOrWhiteSpace(tip),
                $"Button '{btn.Name ?? contentStr}' in {windowName} must set ToolTip.Tip.");
        }
    }

    [Fact]
    public void SourceFiles_AllAxamlAndAppCs_ZeroPlaceholdersMojibakeOrTailwindBlue()
    {
        string appDir = FindAppSourceDir();
        string[] files = Directory.GetFiles(appDir, "*.axaml", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(appDir, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(files);

        foreach (string file in files)
        {
            string content = File.ReadAllText(file);
            string rel = Path.GetRelativePath(appDir, file);
            AssertCleanText(content, rel);

            // Prevent accidental Tailwind web-blue leaks instead of Glacier Cyan / Matte Obsidian palette
            Assert.DoesNotContain("#3b82f6", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#2563eb", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#60a5fa", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    [AvaloniaFact]
    public void RenderedWindows_AllChromeLabelsTooltipsAndAutomationNames_AreClean()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_audit_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", tempDir);

        try
        {
            Glacier.Remote.App.Services.MachineStore.Save([
                new MachineEntry { Name = "Audit Machine", Host = "192.168.1.90", Port = 47891, Platform = "Linux", Notes = "Clean note" }
            ]);
            var main = new MainWindow();
            main.Show();
            main.HandleDiscoveredHost(new Glacier.Remote.Protocol.Discovery.DiscoveredHost(
                System.Net.IPAddress.Parse("192.168.1.91"), 47891, 47892, 1920, 1080, Glacier.Remote.Protocol.Wire.HostPlatform.Windows, "DISCOVERED-PC"));
            main.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            try
            {
                AuditWindowTree(main, "MainWindow");
            }
            finally
            {
                main.Close();
                Dispatcher.UIThread.RunJobs();
            }

            var dialog = new MachineDialog();
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                AuditWindowTree(dialog, "MachineDialog");
            }
            finally
            {
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
            }

            var viewer = new CrossPlatformViewerWindow(new MachineEntry { Name = "AuditHost", Host = "127.0.0.1", Port = 47891 });
            viewer.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                AuditWindowTree(viewer, "CrossPlatformViewerWindow");
            }
            finally
            {
                viewer.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", TestAppBuilder.TestConfigDirectory);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
