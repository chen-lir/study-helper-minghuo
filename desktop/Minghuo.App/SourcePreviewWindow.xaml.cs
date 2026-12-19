using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using Minghuo.Desktop.Core;

namespace Minghuo.App;

public partial class SourcePreviewWindow : Window
{
    private readonly DocumentImportClient client;
    private readonly VerifiedDocumentIndex index;
    private readonly int sourceIndex;
    private readonly CancellationTokenSource closing = new();

    internal SourcePreviewWindow(DocumentImportClient client, VerifiedDocumentIndex index, string? anchorId = null)
    {
        this.client = client;
        this.index = index;
        InitializeComponent();
        var choices = Choices(index).ToArray();
        Anchors.ItemsSource = choices;
        sourceIndex = anchorId is null ? -1 : Array.FindIndex(choices, choice => choice.Id == anchorId);
        Anchors.SelectedIndex = anchorId is null ? 0 : sourceIndex;
        ReturnToSource.Visibility = sourceIndex >= 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sourceIndex >= 0)
            Loaded += async (_, _) => await ShowSelectedAsync();
        Anchors.SelectionChanged += (_, _) => ResetPreview();
        ResetPreview();
        Closed += (_, _) => closing.Cancel();
    }

    private async void ShowSelected(object sender, RoutedEventArgs e) => await ShowSelectedAsync();

    private async void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { IsEnabled: true } || closing.IsCancellationRequested)
            return;
        Anchors.SelectedIndex = sender == ReturnToSource
            ? sourceIndex : Anchors.SelectedIndex + (sender == PreviousAnchor ? -1 : 1);
        await ShowSelectedAsync();
    }

    private void UpdateActions()
    {
        var current = Anchors.SelectedIndex;
        OpenAnchor.IsEnabled = Anchors.IsEnabled && current >= 0;
        PreviousAnchor.IsEnabled = OpenAnchor.IsEnabled && current > 0;
        ReturnToSource.IsEnabled = OpenAnchor.IsEnabled && sourceIndex >= 0 && current != sourceIndex;
        NextAnchor.IsEnabled = OpenAnchor.IsEnabled && current + 1 < Anchors.Items.Count;
    }

    private void ResetPreview()
    {
        OpenAnchor.Content = "查看位置";
        UpdateActions();
        Position.Text = Anchors.SelectedItem is null ? "没有可预览的原文位置。" : "选择要查看的原文位置。";
        PreviewScroll.ScrollToTop();
        Page.Source = null;
        Page.Visibility = Visibility.Collapsed;
        Paragraph.Clear();
        Paragraph.Visibility = Visibility.Collapsed;
    }

    private async Task ShowSelectedAsync()
    {
        if (!OpenAnchor.IsEnabled || closing.IsCancellationRequested || Anchors.SelectedItem is not AnchorChoice selected)
            return;
        Anchors.IsEnabled = false;
        ResetPreview();
        Position.Text = "正在加载原文…";
        try
        {
            var preview = await client.GetPreviewAsync(index.DocumentId, index.Revision, selected.Id, closing.Token);
            if (closing.IsCancellationRequested || !ReferenceEquals(Anchors.SelectedItem, selected))
                return;
            switch (preview)
            {
                case PdfPagePreview pdf:
                    using (var stream = new MemoryStream(pdf.Png, writable: false))
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.StreamSource = stream;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        Page.Source = bitmap;
                    }
                    Page.Visibility = Visibility.Visible;
                    Position.Text = selected.Label;
                    break;
                case ParagraphPreview paragraph:
                    Paragraph.Text = paragraph.Text.Length == 0 ? "该段没有可预览的文本。" : paragraph.Text;
                    Paragraph.Visibility = Visibility.Visible;
                    Position.Text = paragraph.Truncated ? selected.Label + "（仅显示前 8192 字符）" : selected.Label;
                    break;
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException
            or OperationCanceledException or NotSupportedException or InvalidDataException or ArgumentException)
        {
            if (!closing.IsCancellationRequested && ReferenceEquals(Anchors.SelectedItem, selected))
            {
                OpenAnchor.Content = "重试预览";
                Position.Text = $"{selected.Label} 加载失败。可重试预览，若仍失败请刷新文档状态。";
            }
        }
        finally
        {
            if (!closing.IsCancellationRequested)
            {
                Anchors.IsEnabled = true;
                UpdateActions();
            }
        }
    }

    internal static IEnumerable<AnchorChoice> Choices(VerifiedDocumentIndex index) =>
        index.Payload.GetProperty("anchors").EnumerateArray().Select(ToChoice).OfType<AnchorChoice>();

    private static AnchorChoice? ToChoice(JsonElement anchor)
    {
        var id = anchor.GetProperty("id").GetString()!;
        if (anchor.TryGetProperty("filePage", out var page) && page.ValueKind == JsonValueKind.Number &&
            page.TryGetInt32(out var filePage) && filePage > 0)
        {
            var label = $"文件第 {filePage} 页";
            if (anchor.TryGetProperty("printedLabel", out var printed) && printed.ValueKind == JsonValueKind.String)
                label += $"（页标签 {printed.GetString()}）";
            return new AnchorChoice(id, label);
        }
        if (anchor.TryGetProperty("paragraphOrdinal", out var paragraph) && paragraph.ValueKind == JsonValueKind.Number &&
            paragraph.TryGetInt32(out var ordinal) && ordinal > 0)
        {
            var label = $"第 {ordinal} 段";
            if (anchor.TryGetProperty("sectionPath", out var section) && section.ValueKind == JsonValueKind.Array)
            {
                var titles = section.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()).ToArray();
                if (titles.Length > 0)
                    label = string.Join(" / ", titles) + " · " + label;
            }
            return new AnchorChoice(id, label);
        }
        return null;
    }

    internal sealed record AnchorChoice(string Id, string Label);
}
