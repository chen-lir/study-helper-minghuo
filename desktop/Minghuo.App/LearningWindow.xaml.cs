using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Minghuo.Desktop.Core;
using Minghuo.Windows;

namespace Minghuo.App;

public partial class LearningWindow : Window
{
    private readonly LocalDocument document;
    private readonly WindowReadingPipeline pipeline;
    private readonly DocumentImportClient client;
    private ReadingLocation? summaryLocation;
    private CancellationTokenSource? summaryRequest;
    private long summaryGeneration;
    private WindowTarget? confirmed;
    private CancellationTokenSource? active;
    private Task? running;
    private bool stopping;
    private bool allowClose;

    internal LearningWindow(LocalDocument document, WindowReadingPipeline pipeline, DocumentImportClient client)
    {
        this.document = document;
        this.pipeline = pipeline;
        this.client = client;
        InitializeComponent();
        DocumentLabel.Text = document.Source.DisplayName;
        var desktop = SystemParameters.WorkArea;
        Left = Math.Max(desktop.Left, desktop.Right - Width - 16);
        Top = desktop.Top + 28;
        WindowChoices.ItemsSource = WindowTarget.List();
        Status.Text = "选择阅读窗口。画面和识别文字仅在本机处理。确认位置后，服务根据已上传原文生成要点。";
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            active?.Cancel();
            pipeline.Pause();
            ClearSummary();
        };
        UpdateActions();
    }

    private async void StartClick(object sender, RoutedEventArgs e)
    {
        if (active is not null || stopping)
            return;
        var target = confirmed ?? WindowChoices.SelectedItem as WindowTarget;
        if (target is null)
            return;
        if (!target.IsCurrent())
        {
            Status.Text = "所选窗口当前不可用，请恢复窗口后重试。";
            return;
        }

        confirmed = target;
        using var session = new CancellationTokenSource();
        active = session;
        Status.Text = "共享中 · 正在确认阅读位置";
        UpdateActions();
        var progress = new Progress<LearningUpdate>(update =>
        {
            if (!ReferenceEquals(active, session) || session.IsCancellationRequested)
                return;
            ShowUpdate(update);
        });
        var learner = new WindowLearningSession(target, pipeline,
            title => WindowDocumentIdentity.Matches(document.Source.DisplayName, document.Source.Format,
                target.ProcessName, title));
        running = learner.RunAsync(progress, session.Token);
        try
        {
            await running;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or
            UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            if (!session.IsCancellationRequested)
                Status.Text = "共享已停止 · 无法读取窗口";
        }
        finally
        {
            ClearSummary();
            var cancelled = session.IsCancellationRequested;
            active = null;
            running = null;
            if (!cancelled)
            {
                confirmed = null;
                WindowChoices.ItemsSource = WindowTarget.List();
                WindowChoices.SelectedIndex = -1;
                if (Status.Text.StartsWith("共享中", StringComparison.Ordinal))
                    Status.Text = "共享已结束 · 阅读窗口已关闭";
            }
            UpdateActions();
        }
    }

    private void ShowUpdate(LearningUpdate update)
    {
        Status.Text = update.State switch
        {
            "matched" when update.Location is { } position => "共享中 · " + PositionText(position.AnchorId),
            "different_document" => "共享中 · 标题与所选资料不匹配",
            "unavailable" => "共享中 · 正等待阅读窗口恢复",
            "capture_failed" => "共享已停止 · 无法采集所选窗口",
            "ended" => "共享已结束 · 阅读窗口已关闭",
            _ => "共享中 · 位置未确认"
        };
        UpdateSummary(update.Location);
    }

    private void UpdateSummary(ReadingLocation? location)
    {
        if ((location is null && summaryLocation is null) || (location is not null && summaryLocation is not null &&
            location.DocumentId == summaryLocation.DocumentId && location.Revision == summaryLocation.Revision &&
            location.AnchorId == summaryLocation.AnchorId))
            return;
        summaryGeneration++;
        summaryLocation = location;
        Summary.Visibility = location is null ? Visibility.Collapsed : Visibility.Visible;
        Summary.Text = location is null ? "" : "正在生成阅读要点…";
        StartLatestSummary();
    }

    private void StartLatestSummary()
    {
        if (summaryRequest is not null || summaryLocation is not ReadingLocation location ||
            active is not { IsCancellationRequested: false } session)
            return;
        summaryRequest = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        _ = LoadSummaryAsync(location, summaryGeneration, summaryRequest);
    }

    private async Task LoadSummaryAsync(ReadingLocation location, long generation, CancellationTokenSource operation)
    {
        try
        {
            var points = await client.GetReadingSummaryAsync(location, Guid.NewGuid(), operation.Token);
            if (generation == summaryGeneration && !operation.IsCancellationRequested)
                Summary.Text = string.Join(Environment.NewLine, points.Select(point => "• " + point));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or
            InvalidDataException or JsonException or OperationCanceledException)
        {
            if (generation == summaryGeneration && !operation.IsCancellationRequested)
                Summary.Text = "阅读要点暂不可用。";
        }
        finally
        {
            summaryRequest = null;
            operation.Dispose();
            if (generation != summaryGeneration)
                StartLatestSummary();
        }
    }

    private void ClearSummary()
    {
        summaryRequest?.Cancel();
        summaryGeneration++;
        summaryLocation = null;
        Summary.Text = "";
        Summary.Visibility = Visibility.Collapsed;
    }

    private static string PositionText(string anchorId)
    {
        if (anchorId.StartsWith("page-", StringComparison.Ordinal))
            return $"文件第 {anchorId[5..]} 页";
        if (anchorId.StartsWith("paragraph-", StringComparison.Ordinal))
            return $"第 {anchorId[10..]} 段";
        return "位置已确认";
    }

    private async void PauseClick(object sender, RoutedEventArgs e) => await StopAsync();
    private void EndClick(object sender, RoutedEventArgs e) => Close();

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose || (active is null && !stopping))
            return;
        e.Cancel = true;
        if (stopping)
            return;
        await StopAsync();
        allowClose = true;
        Close();
    }

    private async Task StopAsync()
    {
        if (stopping)
            return;
        stopping = true;
        var task = running;
        active?.Cancel();
        pipeline.Pause();
        ClearSummary();
        UpdateActions();
        try
        {
            if (task is not null)
                await task;
        }
        catch (Exception error) when (error is IOException or COMException or
            InvalidOperationException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
        }
        finally
        {
            Status.Text = "已暂停 · 当前未共享";
            stopping = false;
            UpdateActions();
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        var runningNow = active is not null;
        StartButton.IsEnabled = !runningNow && !stopping && (confirmed is not null || WindowChoices.SelectedItem is WindowTarget);
        StartButton.Content = confirmed is not null ? "恢复共享" : "确认共享";
        PauseButton.IsEnabled = runningNow && !stopping;
        EndButton.IsEnabled = !stopping;
        WindowChoices.IsEnabled = !runningNow && !stopping && confirmed is null;
    }
}
