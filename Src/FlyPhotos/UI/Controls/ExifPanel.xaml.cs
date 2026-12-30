#nullable enable
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ExifReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Localization;
using FlyPhotos.UI.Behaviors;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace FlyPhotos.UI.Controls;

/// <summary>
/// The photo info panel. Open, it follows the photo on screen: it reads a photo's info once that photo has its full
/// image, so it never competes with the decoders, and drops the read when the viewer moves on.
/// </summary>
public sealed partial class ExifPanel : UserControl
{
    private const double FieldFontSize = 12;

    // Longer values start collapsed behind a clickable "…", e.g. ICC tone curves run to 11,000+
    // characters per channel. Copy reads ExifField.Value, so it still gets the full text.
    private const int CollapsedValueLength = 200;

    // A held key moves on every ~33 ms, so the photos it passes are never read or drawn.
    private static readonly TimeSpan RestBeforeReading = TimeSpan.FromMilliseconds(60);

    // How long the last photo's info may stay while the next one loads. Usually the new one is in sooner.
    private static readonly TimeSpan StaleInfoLimit = TimeSpan.FromMilliseconds(100);

    private readonly DispatcherTimer _staleInfoTimer = new() { Interval = StaleInfoLimit };
    private ExifData _data = ExifData.Empty;
    private CancellationTokenSource _reading = new();
    // The photo shown or being read; null while the next one waits for its full image.
    private string? _filePath;

    /// <summary>The panel opened or closed.</summary>
    public event Action? OpenChanged;

    // Kept in volatile app state so the chosen view survives closing/reopening the panel.
    private static bool ShowAll
    {
        get => AppConfig.Volatile.ExifShowAll;
        set => AppConfig.Volatile.ExifShowAll = value;
    }

    public ExifPanel()
    {
        InitializeComponent();
        RtlLayoutBehavior.ApplyFlowDirection(this, AppConfig.Settings.Language);

        var copyTooltip = L.Get("Exif_CopyTooltip");
        ToolTipService.SetToolTip(ButtonCopy, copyTooltip);
        AutomationProperties.SetName(ButtonCopy, copyTooltip);
        _staleInfoTimer.Tick += (_, _) => HideInfo();
    }

    /// <summary>Opens or closes the panel. Open, it stays empty until <see cref="PhotoReady"/>.</summary>
    public void Toggle()
    {
        if (IsOpen) Close();
        else Open();
    }

    /// <summary>Another photo is about to go up: stops reading. Its info waits for <see cref="PhotoReady"/>.</summary>
    public void PhotoChanging()
    {
        if (!IsOpen) return;
        _reading.Cancel();
        _filePath = null;
        // Not restarted per photo, or a held key would keep the first photo's info up.
        if (!_staleInfoTimer.IsEnabled) _staleInfoTimer.Start();
    }

    /// <summary>The photo on screen has its full image, so its info may be read now.</summary>
    public void PhotoReady(string filePath)
    {
        if (IsOpen && filePath != _filePath) _ = LoadAsync(filePath);
    }

    /// <summary>The file name bar changed. Another path without a <see cref="PhotoChanging"/> is a rename.</summary>
    public void PathMayHaveChanged(string filePath)
    {
        if (_filePath != null) PhotoReady(filePath);
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    private void Open()
    {
        Render();
        ShowMode();
        Visibility = Visibility.Visible;
        OpenChanged?.Invoke();
    }

    public void Close()
    {
        _reading.Cancel();
        _staleInfoTimer.Stop();
        _filePath = null;
        _data = ExifData.Empty;
        Visibility = Visibility.Collapsed;
        OpenChanged?.Invoke();
    }

    private async Task LoadAsync(string filePath)
    {
        _filePath = filePath;
        _reading.Cancel();
        _reading = new CancellationTokenSource();
        var cancel = _reading.Token;
        try
        {
            await Task.Delay(RestBeforeReading, cancel);
            var data = await ExifReader.ReadAsync(filePath, cancel);
            if (ShowAll) await FormatAllAsync(data); // before the check: a photo left meanwhile is not drawn
            if (cancel.IsCancellationRequested) return;
            _data = data;
            _staleInfoTimer.Stop();
            await RenderAsync();
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        {
        }
    }

    // The next photo is taking a while. Hidden, not removed: it fades, and the scroll position stays.
    private void HideInfo()
    {
        _staleInfoTimer.Stop();
        _data = ExifData.Empty;
        ShowInfo(false);
    }

    private void ShowInfo(bool show)
    {
        FieldsPanel.Opacity = show ? 1 : 0;
        FieldsPanel.IsHitTestVisible = show;
    }

    private void ButtonClose_Click(object _, RoutedEventArgs _1) => Close();

    private void ButtonCopy_Click(object _, RoutedEventArgs _1)
    {
        var text = BuildClipboardText();
        if (text.Length == 0) return; // between two photos
        var dataPackage = new DataPackage();
        dataPackage.SetText(text);
        Clipboard.SetContent(dataPackage);
    }

    private string BuildClipboardText()
    {
        var sb = new StringBuilder();

        if (ShowAll)
        {
            foreach (var group in _data.All.Value)
            {
                sb.AppendLine(group.Category);
                foreach (var field in group.Fields) sb.AppendLine($"{field.Label}: {field.Value}");
                sb.AppendLine();
            }
        }
        else
        {
            foreach (var field in _data.Summary) sb.AppendLine($"{field.Label}: {field.Value}");
        }

        return sb.ToString().TrimEnd();
    }

    private async void ButtonToggleMode_Click(object _, RoutedEventArgs _1)
    {
        ShowAll = !ShowAll;
        ShowMode();
        if (!ReferenceEquals(_data, ExifData.Empty)) await RenderAsync(); // between two photos, the next one brings it
    }

    private void ShowMode() => ButtonToggleMode.Content = L.Get(ShowAll ? "Exif_ShowSummary" : "Exif_ShowAll");

    private async Task RenderAsync()
    {
        var (data, all) = (_data, ShowAll);
        if (all) await FormatAllAsync(data);
        if (ReferenceEquals(data, _data) && all == ShowAll) Render();
    }

    // Show All formats hundreds of tags: not on the UI thread.
    private static Task FormatAllAsync(ExifData data) =>
        data.All.IsValueCreated ? Task.CompletedTask : Task.Run(() => data.All.Value);

    private void Render()
    {
        FieldsPanel.Children.Clear();
        FieldsPanel.RowDefinitions.Clear();

        if (ShowAll)
        {
            foreach (var group in _data.All.Value)
            {
                AddHeaderRow(group.Category);
                foreach (var field in group.Fields) AddFieldRow(field);
            }
        }
        else
        {
            foreach (var field in _data.Summary) AddFieldRow(field);
        }
        ShowInfo(true);
    }

    private int NextRow()
    {
        var row = FieldsPanel.RowDefinitions.Count;
        FieldsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        return row;
    }

    private void AddHeaderRow(string category)
    {
        var header = new TextBlock
        {
            Text = category,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 2)
        };
        var row = NextRow();
        Grid.SetRow(header, row);
        Grid.SetColumnSpan(header, 2);
        FieldsPanel.Children.Add(header);
    }

    private void AddFieldRow(ExifField field)
    {
        var row = NextRow();

        var label = new TextBlock
        {
            Text = field.Label,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 160,
            Opacity = 0.7,
            FontSize = FieldFontSize
        };
        Grid.SetRow(label, row);
        Grid.SetColumn(label, 0);

        FrameworkElement value = field.LinkUrl != null ? CreateValueLink(field.Value, field.LinkUrl)
            : field.Value.Length > CollapsedValueLength ? CreateCollapsedValue(field.Value)
            : CreateValueText(field.Value);
        Grid.SetRow(value, row);
        Grid.SetColumn(value, 1);

        FieldsPanel.Children.Add(label);
        FieldsPanel.Children.Add(value);
    }

    private static TextBlock CreateValueText(string text) => new TextBlock
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = FieldFontSize
    };

    private static StackPanel CreateCollapsedValue(string text)
    {
        var valueText = CreateValueText(text[..CollapsedValueLength]);
        var expandButton = new HyperlinkButton
        {
            Content = "…",
            AllowFocusOnInteraction = false,
            Padding = new Thickness(0, 0, 16, 0),
            FontSize = FieldFontSize
        };
        var tooltip = L.Get("Exif_ShowMore");
        ToolTipService.SetToolTip(expandButton, tooltip);
        AutomationProperties.SetName(expandButton, tooltip);

        expandButton.Click += (_, _) =>
        {
            valueText.Text = text;
            expandButton.Visibility = Visibility.Collapsed;
        };
        return new StackPanel { Children = { valueText, expandButton } };
    }

    private static HyperlinkButton CreateValueLink(string text, Uri url) => new HyperlinkButton
    {
        Content = text,
        NavigateUri = url,
        AllowFocusOnInteraction = false,
        Padding = new Thickness(0),
        FontSize = FieldFontSize
    };
}
