using System.ComponentModel;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Minghuo.Desktop.Core;
using Minghuo.Windows;

namespace Minghuo.App;

public partial class LearningWindow : Window
{
    private readonly LocalDocument document;
    private readonly WindowReadingPipeline pipeline;
    private readonly DocumentImportClient client;
    private readonly VerifiedDocumentIndex index;
    private readonly HashSet<string> previewAnchors;
    private readonly LocalDocumentStore library;
    private readonly CancellationTokenSource closingChat = new();
    private QuestionAttempt? retryQuestion;
    private CancellationTokenSource? questionOperation;
    private bool hasConversation;
    private const int ChatPageSize = 12;
    private int chatOffset;
    private bool clearing;
    private CancellationTokenSource? detailRequest;
    private ExplanationReference? detailReference;
    private ReadingLocation? summaryLocation;
    private CancellationTokenSource? summaryRequest;
    private Guid summaryId;
    private Guid? failedDetailId;
    private long summaryGeneration;
    private WindowTarget? confirmed;
    private CancellationTokenSource? active;
    private Task? running;
    private bool stopping;
    private TaskCompletionSource? stopCompletion;
    private bool allowClose;
    private bool closed;
    private bool compact;
    private bool dockRight = true;
    private double offsetRatio = 0.15;
    private string? badgeMonitor;
    private bool dragging;
    private double expandedWidth;

    internal LearningWindow(LocalDocument document, WindowReadingPipeline pipeline, DocumentImportClient client, VerifiedDocumentIndex index, LocalDocumentStore library)
    {
        this.document = document;
        this.pipeline = pipeline;
        this.client = client;
        this.index = index;
        previewAnchors = SourcePreviewWindow.Choices(index).Select(choice => choice.Id).ToHashSet(StringComparer.Ordinal);
        this.library = library;
        InitializeComponent();
        DocumentLabel.Text = document.Source.DisplayName;
        var desktop = SystemParameters.WorkArea;
        MaxHeight = desktop.Height;
        if (library.ReadBadgePosition() is { } saved)
            (dockRight, offsetRatio, badgeMonitor) = saved;
        Left = Math.Max(desktop.Left, desktop.Right - Width - 16);
        Top = desktop.Top + 28;
        WindowChoices.ItemsSource = WindowTarget.List();
        Status.Text = "选择阅读窗口。画面和识别文字仅在本机处理。确认位置后，服务根据已上传原文生成要点。";
        RefreshConversation();
        Closing += OnClosing;
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(DisplayChanged);
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(FitWindow);
        SystemParameters.StaticPropertyChanged += WorkAreaChanged;
        SizeChanged += (_, _) => FitWindow();
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= WorkAreaChanged;
            closed = true;
            closingChat.Cancel();
            active?.Cancel();
            pipeline.Pause();
            ClearSummary();
        };
        UpdateActions();
    }

    private void WorkAreaChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea))
            Dispatcher.InvokeAsync(FitWindow);
    }

    private nint DisplayChanged(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int displayChange = 0x007E;
        if (message == displayChange)
            Dispatcher.InvokeAsync(FitWindow);
        return 0;
    }

    private void FitWindow()
    {
        if (closed || !IsLoaded || dragging)
            return;
        var handle = new WindowInteropHelper(this).Handle;
        var display = compact ? MonitorPlacement.Find(badgeMonitor) : MonitorPlacement.Current(handle);
        if (display is null || MonitorPlacement.Bounds(handle) is not Rect bounds)
            return;
        var area = display.WorkArea;
        MaxHeight = area.Height / VisualTreeHelper.GetDpi(this).DpiScaleY;
        var point = compact
            ? MonitorPlacement.Dock(area, bounds.Size, dockRight, offsetRatio)
            : new Point(Math.Clamp(bounds.Left, area.Left, Math.Max(area.Left, area.Right - bounds.Width)),
                Math.Clamp(bounds.Top, area.Top, Math.Max(area.Top, area.Bottom - bounds.Height)));
        if (point != bounds.TopLeft)
            MonitorPlacement.Move(handle, point);
    }

    private void CollapseClick(object sender, RoutedEventArgs e)
    {
        expandedWidth = Width;
        compact = true;
        ReadingPanel.Visibility = Visibility.Collapsed;
        WindowStyle = WindowStyle.None;
        Width = 136;
        Badge.Visibility = Visibility.Visible;
        UpdateLayout();
        FitWindow();
    }

    private void ExpandClick(object sender, RoutedEventArgs e)
    {
        compact = false;
        Badge.Visibility = Visibility.Collapsed;
        WindowStyle = WindowStyle.SingleBorderWindow;
        Width = expandedWidth;
        ReadingPanel.Visibility = Visibility.Visible;
        UpdateLayout();
        FitWindow();
    }

    private void DragBadge(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;
        dragging = true;
        try { DragMove(); }
        finally { dragging = false; }
        if (closed || !compact)
            return;
        var handle = new WindowInteropHelper(this).Handle;
        var display = MonitorPlacement.Current(handle);
        if (display is null || MonitorPlacement.Bounds(handle) is not Rect bounds)
            return;
        badgeMonitor = display.Name;
        var area = display.WorkArea;
        dockRight = bounds.Left + bounds.Width / 2 >= area.Left + area.Width / 2;
        offsetRatio = Math.Clamp((bounds.Top - area.Top) / Math.Max(1, area.Height - bounds.Height), 0, 1);
        FitWindow();
        try
        {
            library.SaveBadgePosition(dockRight, offsetRatio, badgeMonitor);
        }
        catch (SqliteException)
        {
            Badge.ToolTip = "本次停靠位置未能保存。";
        }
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
            Status.Text = "所选窗口不可用，请恢复窗口或重新选择阅读窗口。";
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
            "different_document" => "共享中 · 请切回所选资料，或点击「切换窗口」重新选择。",
            "unavailable" => "共享中 · 正等待阅读窗口恢复",
            "capture_failed" => "共享已停止 · 无法采集所选窗口",
            "ended" => "共享已结束 · 阅读窗口已关闭",
            _ => "共享中 · 位置未确认"
        };
        UpdateSummary(update.Location);
    }

    internal void UpdateSummary(ReadingLocation? location)
    {
        if ((location is null && summaryLocation is null) || (location is not null && summaryLocation is not null &&
            location.DocumentId == summaryLocation.DocumentId && location.Revision == summaryLocation.Revision &&
            location.AnchorId == summaryLocation.AnchorId))
            return;
        ClearDetail();
        summaryGeneration++;
        summaryRequest?.Cancel();
        summaryId = Guid.NewGuid();
        RetrySummaryButton.Visibility = Visibility.Collapsed;
        summaryLocation = location;
        Summary.Visibility = location is null ? Visibility.Collapsed : Visibility.Visible;
        Summary.Text = location is null ? "" : "正在生成阅读要点…";
        StartLatestSummary();
        UpdateActions();
    }

    private void RetrySummaryClick(object sender, RoutedEventArgs e)
    {
        if (RetrySummaryButton.Visibility == Visibility.Visible)
            StartLatestSummary();
    }

    private void StartLatestSummary()
    {
        if (summaryRequest is not null || summaryLocation is not ReadingLocation location ||
            active is not { IsCancellationRequested: false } session)
            return;
        RetrySummaryButton.Visibility = Visibility.Collapsed;
        Summary.Text = "正在生成阅读要点…";
        summaryRequest = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        _ = LoadSummaryAsync(location, summaryGeneration, summaryRequest);
    }

    private async Task LoadSummaryAsync(ReadingLocation location, long generation, CancellationTokenSource operation)
    {
        try
        {
            var points = await client.GetReadingSummaryAsync(location, summaryId, operation.Token);
            if (generation == summaryGeneration && !operation.IsCancellationRequested)
                Summary.Text = string.Join(Environment.NewLine, points.Select(point => "• " + point));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or
            InvalidDataException or JsonException or OperationCanceledException)
        {
            if (generation == summaryGeneration && !operation.IsCancellationRequested)
            {
                Summary.Text = "阅读要点暂不可用。";
                RetrySummaryButton.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            summaryRequest = null;
            operation.Dispose();
            if (generation != summaryGeneration)
                StartLatestSummary();
            UpdateActions();
        }
    }

    private void ClearSummary()
    {
        RetrySummaryButton.Visibility = Visibility.Collapsed;
        summaryRequest?.Cancel();
        ClearDetail();
        summaryGeneration++;
        summaryLocation = null;
        Summary.Text = "";
        Summary.Visibility = Visibility.Collapsed;
    }

    private async void DetailClick(object sender, RoutedEventArgs e)
    {
        if (summaryLocation is not ReadingLocation location || detailRequest is not null ||
            active is not { IsCancellationRequested: false } session)
            return;
        var requestId = failedDetailId ?? Guid.NewGuid();
        ClearDetail();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        detailRequest = operation;
        DetailPanel.Visibility = Visibility.Visible;
        DetailText.Text = "正在生成详细讲解…";
        UpdateActions();
        try
        {
            var value = await client.GetReadingDetailAsync(location, requestId, operation.Token);
            if (!ReferenceEquals(detailRequest, operation) || operation.IsCancellationRequested)
                return;
            DetailText.Text = string.Join(Environment.NewLine + Environment.NewLine,
                value.Sections.Select(section => SectionLabel(section.Label) + Environment.NewLine + section.Text));
            detailReference = value.Reference;
            if (detailReference is not null)
            {
                ReferenceButton.ToolTip = detailReference.Label;
                ReferenceButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or
            InvalidDataException or JsonException or OperationCanceledException)
        {
            if (ReferenceEquals(detailRequest, operation) && !operation.IsCancellationRequested)
            {
                failedDetailId = requestId;
                DetailButton.Content = "重试讲解";
                DetailText.Text = "详细讲解暂不可用，请稍后重试。";
            }
        }
        finally
        {
            if (ReferenceEquals(detailRequest, operation))
                detailRequest = null;
            UpdateActions();
        }
    }

    private async void AskClick(object sender, RoutedEventArgs e) => await SendQuestionAsync(retry: false);

    private async void RetryQuestionClick(object sender, RoutedEventArgs e) => await SendQuestionAsync(retry: true);

    internal async Task SendQuestionAsync(bool retry)
    {
        var attempt = retry ? retryQuestion : null;
        var text = attempt?.Text ?? Question.Text.Trim();
        var location = retry ? attempt?.Location : summaryLocation;
        if (questionOperation is not null || location is null || text.Length == 0 ||
            closingChat.IsCancellationRequested || stopping)
            return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(closingChat.Token);
        questionOperation = operation;
        UpdateActions();
        QuestionStatus.Text = $"正在回答{PositionText(location.AnchorId)}的问题…";
        try
        {
            if (attempt is not null && library.GetChatEpoch(document.Id) != attempt.Epoch)
            {
                retryQuestion = null;
                RefreshConversation();
                QuestionStatus.Text = "原会话已清空，请重新提问。";
                return;
            }
            if (attempt is null)
            {
                retryQuestion = null;
                attempt = new QuestionAttempt(location, Guid.NewGuid(), library.GetChatEpoch(document.Id),
                    text, RecentContext(library.ReadRecentChat(document.Id, 3)));
                retryQuestion = attempt;
            }

            var result = await client.AskReadingQuestionAsync(attempt.Location, attempt.Id, attempt.Epoch,
                attempt.Text, attempt.History, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(questionOperation, operation))
                return;
            var answer = string.Join(Environment.NewLine + Environment.NewLine,
                result.Sections.Select(section => SectionLabel(section.Label) + Environment.NewLine + section.Text));
            var saved = library.SaveChatTurn(document.Id, attempt.Epoch,
                new ReadingChatTurn(attempt.Id, attempt.Location.Revision, attempt.Location.AnchorId, attempt.Text, answer));
            retryQuestion = null;
            if (!saved)
            {
                RefreshConversation();
                QuestionStatus.Text = "问答记录已更新，未重复保存本次回答。";
                return;
            }
            if (Question.Text.Trim() == text)
                Question.Clear();
            RefreshConversation();
            QuestionStatus.Text = "回答已保存在本机。";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            JsonException or OperationCanceledException or SqliteException or CryptographicException)
        {
            if (!operation.IsCancellationRequested && ReferenceEquals(questionOperation, operation))
                QuestionStatus.Text = retryQuestion is null ? "无法读取本机问答，请稍后再试。" : "回答失败，可在原位置重试。";
        }
        finally
        {
            if (ReferenceEquals(questionOperation, operation))
            {
                questionOperation = null;
                if (!closingChat.IsCancellationRequested)
                    UpdateActions();
            }
        }
    }

    private async void ClearChatClick(object sender, RoutedEventArgs e)
    {
        if (clearing || MessageBox.Show(this, "清空当前资料的问答记录？", "清空问答",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            library.ClearChat(document.Id);
        }
        catch (Exception error) when (error is SqliteException or IOException)
        {
            QuestionStatus.Text = "无法清空本机问答，请检查资料库。";
            return;
        }
        questionOperation?.Cancel();
        questionOperation = null;
        retryQuestion = null;
        hasConversation = false;
        chatOffset = 0;
        HistoryActions.Visibility = Visibility.Collapsed;
        Conversation.Inlines.Clear();
        Question.Clear();
        QuestionStatus.Text = "本机问答已清空，正在同步清理云端回执。";
        clearing = true;
        UpdateActions();
        try
        {
            await client.SyncChatClearsAsync(library, closingChat.Token, document.Id);
            if (!closingChat.IsCancellationRequested && questionOperation is null && !hasConversation)
                QuestionStatus.Text = "问答已清空。";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            OperationCanceledException or SqliteException)
        {
            if (!closingChat.IsCancellationRequested && questionOperation is null && !hasConversation)
                QuestionStatus.Text = "本机问答已清空，云端回执将在联网后继续清理。";
        }
        finally
        {
            clearing = false;
            if (!closingChat.IsCancellationRequested)
                UpdateActions();
        }
    }

    private void QuestionChanged(object sender, TextChangedEventArgs e)
    {
        if (AskButton is not null)
            UpdateActions();
    }

    private void BrowseChat(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true })
            return;
        try
        {
            RefreshConversation(chatOffset + (sender == OlderChat ? ChatPageSize : -ChatPageSize));
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException or
            JsonException or CryptographicException)
        {
            QuestionStatus.Text = "无法读取本机历史问答，请稍后重试。";
        }
    }

    private void RefreshConversation(int offset = 0)
    {
        var turns = library.ReadRecentChat(document.Id, ChatPageSize + 1, offset);
        if (offset > 0 && turns.Count == 0)
        {
            RefreshConversation();
            return;
        }
        chatOffset = offset;
        OlderChat.IsEnabled = turns.Count > ChatPageSize;
        NewerChat.IsEnabled = offset > 0;
        HistoryActions.Visibility = OlderChat.IsEnabled || NewerChat.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        hasConversation = turns.Count > 0;
        Conversation.Inlines.Clear();
        foreach (var turn in turns.TakeLast(ChatPageSize))
        {
            if (Conversation.Inlines.Count > 0)
                Conversation.Inlines.Add(new Run(Environment.NewLine + Environment.NewLine));
            var anchor = turn.AnchorId;
            var label = PositionText(anchor);
            if (index.DocumentId == document.Id && turn.Revision == index.Revision && previewAnchors.Contains(anchor))
            {
                var link = new Hyperlink(new Run(label)) { ToolTip = "查看提问时的原文" };
                link.Click += (_, _) => new SourcePreviewWindow(client, index, anchor) { Owner = this }.ShowDialog();
                Conversation.Inlines.Add(link);
            }
            else
                Conversation.Inlines.Add(new Run(label + "（原文不可用）"));
            Conversation.Inlines.Add(new Run(" · 提问" + Environment.NewLine + turn.Question + Environment.NewLine + turn.Answer));
        }
        if (offset == 0)
            ChatScroll.ScrollToEnd();
        else
            ChatScroll.ScrollToTop();
    }

    private static IReadOnlyList<ChatMessage> RecentContext(IReadOnlyList<ReadingChatTurn> turns)
    {
        var result = new List<ChatMessage>();
        var remaining = 6000;
        foreach (var turn in turns.Reverse())
        {
            var question = LimitChatText(turn.Question, 1000);
            var answer = LimitChatText(turn.Answer, 1000);
            if (question.Length + answer.Length > remaining)
                break;
            result.Add(new ChatMessage("assistant", answer));
            result.Add(new ChatMessage("user", question));
            remaining -= question.Length + answer.Length;
        }
        result.Reverse();
        return result;
    }

    private static string LimitChatText(string text, int limit) => text.Length <= limit ? text :
        text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];

    private sealed record QuestionAttempt(ReadingLocation Location, Guid Id, Guid Epoch, string Text,
        IReadOnlyList<ChatMessage> History);

    private void ReferenceClick(object sender, RoutedEventArgs e)
    {
        if (detailReference is { } reference && summaryLocation?.AnchorId == reference.AnchorId)
            new SourcePreviewWindow(client, index, reference.AnchorId) { Owner = this }.ShowDialog();
    }

    private void ClearDetail()
    {
        failedDetailId = null;
        DetailButton.Content = "详细讲解";
        detailRequest?.Cancel();
        detailRequest = null;
        detailReference = null;
        DetailText.Text = "";
        DetailPanel.Visibility = Visibility.Collapsed;
        ReferenceButton.Visibility = Visibility.Collapsed;
    }

    private static string SectionLabel(string label) => label switch
    {
        "sourceExplanation" => "原文讲解",
        "supplement" => "补充解释",
        _ => "待确认"
    };

    private static string PositionText(string anchorId)
    {
        if (anchorId.StartsWith("page-", StringComparison.Ordinal))
            return $"文件第 {anchorId[5..]} 页";
        if (anchorId.StartsWith("paragraph-", StringComparison.Ordinal))
            return $"第 {anchorId[10..]} 段";
        return "位置已确认";
    }

    private async void PauseClick(object sender, RoutedEventArgs e) => await StopAsync();

    private async void SwitchWindowClick(object sender, RoutedEventArgs e)
    {
        if (stopping || closed)
            return;
        if (active is not null || confirmed is not null)
            await StopAsync();
        if (closed || closingChat.IsCancellationRequested)
            return;

        confirmed = null;
        ClearSummary();
        WindowChoices.SelectedIndex = -1;
        WindowChoices.ItemsSource = WindowTarget.List();
        Status.Text = WindowChoices.Items.Count == 0
            ? "当前未共享。请打开阅读窗口，再点击「刷新窗口」。"
            : "当前未共享。请选择阅读窗口，点击「确认共享」后开始。";
        UpdateActions();
    }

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

    internal async Task CloseForRemovalAsync()
    {
        IsEnabled = false;
        closingChat.Cancel();
        await StopAsync();
        if (!closed)
        {
            allowClose = true;
            Close();
        }
    }

    private async Task StopAsync()
    {
        if (stopCompletion is { } pending)
        {
            await pending.Task;
            return;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stopCompletion = completion;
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
            stopCompletion = null;
            completion.SetResult();
            UpdateActions();
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        var runningNow = active is not null;
        ExpandButton.Content = stopping ? "明惑 · 停止中" : runningNow ? "明惑 · 共享中" :
            confirmed is null ? "明惑 · 空闲" : "明惑 · 已暂停";
        StartButton.IsEnabled = !runningNow && !stopping && (confirmed is not null || WindowChoices.SelectedItem is WindowTarget);
        StartButton.Content = confirmed is not null ? "恢复共享" : "确认共享";
        PauseButton.IsEnabled = runningNow && !stopping;
        SwitchWindowButton.Content = confirmed is null ? "刷新窗口" : "切换窗口";
        SwitchWindowButton.IsEnabled = !stopping;
        EndButton.IsEnabled = !stopping;
        DetailButton.IsEnabled = runningNow && !stopping && summaryLocation is not null && detailRequest is null;
        if (AskButton is not null)
        {
            AskButton.Content = retryQuestion is null ? "发送问题" : "在当前位置发送";
            AskButton.IsEnabled = runningNow && !stopping && questionOperation is null && summaryLocation is not null
                && !string.IsNullOrWhiteSpace(Question.Text) &&
                !(retryQuestion?.Location.AnchorId == summaryLocation.AnchorId && retryQuestion?.Text == Question.Text.Trim());
        }
        if (RetryPanel is not null)
        {
            var failed = questionOperation is null ? retryQuestion : null;
            RetryPanel.Visibility = failed is null ? Visibility.Collapsed : Visibility.Visible;
            RetryQuestionButton.IsEnabled = failed is not null && !stopping && !closingChat.IsCancellationRequested;
            RetryLabel.Text = failed is null ? "" : $"{PositionText(failed.Location.AnchorId)} · {failed.Text}";
            RetryLabel.ToolTip = failed?.Text;
        }
        if (ClearChatButton is not null)
            ClearChatButton.IsEnabled = !clearing && (hasConversation || questionOperation is not null || retryQuestion is not null);
        WindowChoices.IsEnabled = !runningNow && !stopping && confirmed is null;
    }
}
