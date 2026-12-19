using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using Minghuo.Desktop.Core;

namespace Minghuo.App;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly CancellationTokenSource closing = new();
    private LocalDocumentStore? store;
    private LearningWindow? learning;
    private DocumentImportClient? client;
    private bool registered;
    private bool busy;
    private bool refreshing;
    private bool reloadWhenIdle;
    private readonly HashSet<Guid> pendingAtStartup = [];
    private int recoveryAttempts;
    private long nextRecoveryAt;
    private CancellationTokenSource? manualQuery;
    private bool syncingRemovals;
    private CancellationTokenSource? currentUpload;
    private Guid? uploadingDocument;
    private bool removalFailed;
    private int lastPendingRemovals;
    private string serviceOrigin = "";

    private readonly string? configured;
    private readonly string dataRoot;
    private readonly Func<Uri, InstallationIdentity, DocumentImportClient> createClient;

    public MainWindow() : this(Environment.GetEnvironmentVariable("MINGHUO_SERVICE_URL"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Minghuo"))
    {
    }

    internal MainWindow(string? configured, string dataRoot,
        Func<Uri, InstallationIdentity, DocumentImportClient>? createClient = null)
    {
        this.createClient = createClient ?? ((service, identity) => new DocumentImportClient(service, identity));
        this.configured = configured;
        this.dataRoot = dataRoot;
        InitializeComponent();
        Loaded += (_, _) => InitializeLibrary();
        timer.Tick += RefreshTick;
        Closed += CloseLibrary;
    }

    private void InitializeLibrary()
    {
        try
        {

            if (!Uri.TryCreate(configured, UriKind.Absolute, out var service) ||
                service.Scheme != Uri.UriSchemeHttps || service.UserInfo.Length != 0 ||
                service.AbsolutePath != "/" || service.Query.Length != 0 || service.Fragment.Length != 0)
            {
                Message.Text = "请在启动前设置 MINGHUO_SERVICE_URL，填写明惑服务的 HTTPS 地址。";
                return;
            }

            var origin = serviceOrigin = service.GetLeftPart(UriPartial.Authority);
            var profile = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(origin)));
            var directory = Path.Combine(dataRoot, profile);
            store = new LocalDocumentStore(Path.Combine(directory, "library.sqlite3"));
            client = createClient(service,
                InstallationIdentity.LoadOrCreate(Path.Combine(directory, "installation.dpapi")));
            Reload();
            foreach (var row in Documents.Items.OfType<DocumentRow>())
                if (row.Document.State == "awaiting_upload")
                    pendingAtStartup.Add(row.Document.Id);
            ShowRemovalStatus();
            Message.Text = Documents.Items.Count == 0 ? "请选择 PDF 或 DOCX 文件。" : "";
            timer.Start();
        }
        catch (Exception error) when (IsExpected(error))
        {
            Message.Text = "无法打开本机资料库，请检查 Windows 用户或本地存储。";
        }
        finally
        {
            UpdateActions();
        }
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var selection = ChooseDocument();
        if (selection is null)
            return;
        await RunAsync(async token =>
        {
            var source = await DocumentImportClient.InspectAsync(selection, token);
            token.ThrowIfCancellationRequested();
            var choice = MessageBox.Show(this,
                $"将「{source.DisplayName}」的完整原文件发送至 {serviceOrigin} 进行分析？",
                "确认上传", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes)
                return;
            var record = store!.Add(source, "v1");
            await Upload(record, token);
        });
    }

    private async void ResumeClick(object sender, RoutedEventArgs e)
    {
        if (Documents.SelectedItem is not DocumentRow { Document.State: "awaiting_upload" } row)
            return;
        await RunAsync(async token =>
        {
            var record = row.Document;
            try
            {
                await Upload(record, token, resume: true);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or DocumentSourceChangedException)
            {
                var replacement = await ReselectOriginalAsync(store!, record, title => ChooseDocument(title), token);
                if (replacement is null)
                {
                    Message.Text = "已取消选择，原记录已保留。若要上传修改后的文件，请重新导入。";
                    return;
                }
                await Upload(replacement, token, resume: true);
            }
        });
    }

    private async void RetryAnalysisClick(object sender, RoutedEventArgs e)
    {
        if (Documents.SelectedItem is not DocumentRow { Document.State: "failed", Document.Retryable: true } row)
            return;
        await RunAsync(async token =>
        {
            var id = row.Document.Id;
            var request = store!.BeginAnalysisRetry(id);
            if (request is not Guid requestId)
            {
                Reload(id);
                return;
            }
            await EnsureRegistered(token);
            try
            {
                await client!.RetryAnalysisAsync(id, requestId, token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
            {
                // Refresh state when another client has already advanced this document.
            }
            var current = await client!.GetStatusAsync(id, token);
            store.SaveStatus(current);
            Reload(id);
            Message.Text = current.State == "failed" ? "分析仍处于失败状态，请稍后刷新。" : "";
        });
    }

    private async void LearnClick(object sender, RoutedEventArgs e)
    {
        if (learning is not null || Documents.SelectedItem is not DocumentRow { Document.State: "ready" } row)
            return;
        await RunAsync(async token =>
        {
            var document = row.Document;
            var peers = store!.ReadAll().Where(other => other.Id != document.Id &&
                other.State == "ready" && other.Source.Format == document.Source.Format).ToArray();
            if (peers.Any(other => WindowDocumentIdentity.SameName(other.Source.DisplayName, document.Source.DisplayName)))
            {
                Message.Text = "资料库有同名文档，暂时无法确认阅读窗口对应哪一份。";
                return;
            }
            var executable = Environment.GetEnvironmentVariable("MINGHUO_TESSERACT")
                ?? Path.Combine(AppContext.BaseDirectory, "tesseract", "tesseract.exe");
            var tessdata = Environment.GetEnvironmentVariable("MINGHUO_TESSDATA")
                ?? Path.Combine(AppContext.BaseDirectory, "tesseract", "tessdata");
            if (!File.Exists(executable) || !File.Exists(Path.Combine(tessdata, "eng.traineddata")) ||
                !File.Exists(Path.Combine(tessdata, "chi_sim.traineddata")))
            {
                Message.Text = "本机 OCR 不可用，请配置 Tesseract 和中英文语言数据。";
                return;
            }
            if (!Minghuo.Windows.SingleWindowCapture.IsSupported())
            {
                Message.Text = "此桌面会话不支持 Windows 单窗口采集。";
                return;
            }
            Message.Text = "正在加载阅读索引…";
            await EnsureRegistered(token);
            var selected = await client!.GetIndexAsync(document.Id, document.Revision, token);
            var competing = new List<VerifiedDocumentIndex>();
            foreach (var other in peers)
                competing.Add(await client.GetIndexAsync(other.Id, other.Revision, token));
            token.ThrowIfCancellationRequested();

            var locator = await Task.Run(() => new ReadingLocator(selected, competing), token);
            token.ThrowIfCancellationRequested();
            var pipeline = new WindowReadingPipeline(locator, new TesseractWindowOcr(executable, tessdata));
            learning = new LearningWindow(document, pipeline, client!, selected, store!) { Owner = this };
            learning.Closed += (_, _) =>
            {
                learning = null;
                if (!closing.IsCancellationRequested)
                    UpdateActions();
            };
            learning.Show();
            Message.Text = "";
        });
    }

    private async void PreviewClick(object sender, RoutedEventArgs e)
    {
        if (Documents.SelectedItem is not DocumentRow { Document.State: "ready" } row)
            return;
        await RunAsync(async token =>
        {
            await EnsureRegistered(token);
            var index = await client!.GetIndexAsync(row.Document.Id, row.Document.Revision, token);
            token.ThrowIfCancellationRequested();
            new SourcePreviewWindow(client, index) { Owner = this }.ShowDialog();
        });
    }

    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (manualQuery is not null)
        {
            RefreshButton.IsEnabled = false;
            manualQuery.Cancel();
            return;
        }
        await RunAsync(token => RefreshAsync(all: true, token));
    }

    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Documents.SelectedItem is not DocumentRow row)
            return;
        await RunAsync(async token =>
        {
            var decision = MessageBox.Show(this,
                $"移除「{row.Name}」后，明惑将删除本机记录、关联问答、云端原件及分析结果。电脑上保存的原文件会保留。",
                "确认移除资料", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (decision != MessageBoxResult.Yes)
                return;

            // The active locator can also hold indexes for other documents in the library.
            if (learning is not null)
                await learning.CloseForRemovalAsync();
            token.ThrowIfCancellationRequested();
            store!.Remove(row.Document.Id);
            Reload();
            Message.Text = "";
            ShowRemovalStatus();
            await SyncRemovalsAsync(token);
        });
    }

    private async void RetryRemovalClick(object sender, RoutedEventArgs e) =>
        await RunAsync(SyncRemovalsAsync);

    private async Task SyncRemovalsAsync(CancellationToken token)
    {
        if (syncingRemovals || store!.ReadPendingRemovals().Count == 0)
            return;
        syncingRemovals = true;
        UpdateActions();
        try
        {
            await EnsureRegistered(token);
            removalFailed = !await client!.SyncDocumentRemovalsAsync(store, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested && IsExpected(error))
        {
            removalFailed = true;
        }
        finally
        {
            syncingRemovals = false;
            if (!token.IsCancellationRequested)
            {
                ShowRemovalStatus();
                UpdateActions();
            }
        }
    }

    private void ShowRemovalStatus()
    {
        var count = store!.ReadPendingRemovals().Count;
        if (count > 0)
        {
            RemovalNotice.Visibility = Visibility.Visible;
            RetryRemovalButton.Visibility = Visibility.Visible;
            RemovalMessage.Text = removalFailed ? $"{count} 份资料的云端删除暂未确认，可重试。" : $"{count} 份资料等待云端删除确认。";
        }
        else if (lastPendingRemovals > 0)
        {
            RetryRemovalButton.Visibility = Visibility.Collapsed;
            RemovalMessage.Text = "资料删除已完成。";
        }
        lastPendingRemovals = count;
    }

    private async void RefreshTick(object? sender, EventArgs e)
    {
        if (busy || refreshing || !IsVisible || store is null || client is null)
            return;
        refreshing = true;
        RefreshButton.IsEnabled = false;
        try
        {
            if (reloadWhenIdle)
                Reload();
            await RefreshAsync(all: false, closing.Token);
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!busy && !closing.IsCancellationRequested)
                Message.Text = "暂时无法刷新分析状态，可稍后重试。";
        }
        finally
        {
            refreshing = false;
            if (!closing.IsCancellationRequested)
                UpdateActions();
        }
    }

    private async Task RefreshAsync(bool all, CancellationToken token)
    {
        await SyncRemovalsAsync(token);
        // The service may have committed an upload just before the previous session exited.
        var recover = pendingAtStartup.Count > 0 && (all || Environment.TickCount64 >= nextRecoveryAt);
        var records = store!.ReadAll().Where(document => all ||
            document.State is "queued" or "parsing" or "graphing" ||
            (recover && document.State == "awaiting_upload" && pendingAtStartup.Contains(document.Id))).ToArray();
        if (recover && !all)
        {
            // Bound startup traffic even if registration itself fails while offline.
            recoveryAttempts++;
            if (recoveryAttempts == 3)
                pendingAtStartup.Clear();
            else
                nextRecoveryAt = Environment.TickCount64 + (recoveryAttempts == 1 ? 10_000 : 30_000);
        }
        var pendingChat = store.ReadPendingChatClears();
        if (records.Length == 0 && pendingChat.Count == 0)
            return;
        await EnsureRegistered(token);
        var cancelled = false;
        var failures = 0;
        using var query = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (all && records.Length > 0)
        {
            manualQuery = query;
            Message.Text = $"正在查询 {records.Length} 份资料的分析状态…";
            UpdateActions();
        }
        try
        {
            var failedIds = await RefreshStatusesAsync(store, client!, records, query.Token);
            failures = failedIds.Count;
            if (recover)
                pendingAtStartup.IntersectWith(failedIds);
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested && !token.IsCancellationRequested)
        {
            cancelled = true;
        }
        finally
        {
            manualQuery = null;
            if (!token.IsCancellationRequested)
                UpdateActions();
        }
        if (!all && busy)
            reloadWhenIdle = true;
        else if (!token.IsCancellationRequested)
        {
            Reload();
            Message.Text = cancelled ? "已停止查询，保留本次刷新结果。后台分析继续进行。"
                : failures > 0 ? $"有 {failures} 份资料未能刷新，已保留原状态，请稍后重试。"
                : all && records.Length > 0 ? $"已完成 {records.Length} 份资料的状态查询。" : "";
        }
        if (pendingChat.Count > 0)
            await client!.SyncChatClearsAsync(store, token);
    }

    internal static async Task<IReadOnlySet<Guid>> RefreshStatusesAsync(LocalDocumentStore library, DocumentImportClient service,
        IEnumerable<LocalDocument> records, CancellationToken token)
    {
        var failures = new HashSet<Guid>();
        var writes = new object();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token };
        await Parallel.ForEachAsync(records, options, async (record, cancellation) =>
        {
            cancellation.ThrowIfCancellationRequested();
            DocumentStatus status;
            try
            {
                status = await service.GetStatusAsync(record.Id, cancellation);
            }
            catch (HttpRequestException error) when (
                error.StatusCode == HttpStatusCode.NotFound && record.State == "awaiting_upload")
            {
                // This local import may have been interrupted before the reservation reached the server.
                return;
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                error is HttpRequestException or OperationCanceledException or IOException or InvalidDataException
                    or System.Text.Json.JsonException)
            {
                lock (writes)
                    failures.Add(record.Id);
                return;
            }
            lock (writes)
            {
                cancellation.ThrowIfCancellationRequested();
                library.SaveStatus(status);
            }
        });
        return failures;
    }

    private async Task Upload(LocalDocument record, CancellationToken token, bool resume = false)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        currentUpload = operation;
        uploadingDocument = resume ? null : record.Id;
        var total = record.Source.SizeBytes;
        Message.Text = resume ? "正在核对云端上传状态…" : $"正在核对「{record.Source.DisplayName}」…";
        UploadBar.Value = 0;
        UploadBar.Maximum = total;
        UploadBar.IsIndeterminate = true;
        CancelUploadButton.IsEnabled = true;
        UploadPanel.Visibility = Visibility.Visible;
        var progress = new Progress<long>(sent =>
        {
            if (currentUpload != operation || operation.IsCancellationRequested)
                return;
            UploadBar.IsIndeterminate = false;
            UploadBar.Value = sent;
            Message.Text = sent == total
                ? $"已发送 {total:N0} 字节，等待服务确认…"
                : $"正在上传「{record.Source.DisplayName}」  {sent * 100 / total}%  ·  {sent:N0} / {total:N0} 字节";
        });
        try
        {
            Reload(record.Id);
            await EnsureRegistered(operation.Token);
            if (resume)
            {
                try
                {
                    var remote = await client!.GetStatusAsync(record.Id, operation.Token);
                    operation.Token.ThrowIfCancellationRequested();
                    store!.SaveStatus(remote);
                    if (remote.State != "awaiting_upload")
                    {
                        Message.Text = "已同步云端状态，无需重复上传。";
                        return;
                    }
                }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                {
                    // The prior reservation may not have reached the service.
                }
                operation.Token.ThrowIfCancellationRequested();
                uploadingDocument = record.Id;
                Reload(record.Id);
                Message.Text = $"正在核对「{record.Source.DisplayName}」…";
            }
            var status = await client!.ImportAsync(record.Id, record.Source, record.ConsentVersion, operation.Token, progress);
            store!.SaveStatus(status);
            Message.Text = "";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Message.Text = "已停止本次上传。点击「继续上传」可核对云端状态，必要时重新发送文件。";
        }
        finally
        {
            currentUpload = null;
            uploadingDocument = null;
            UploadPanel.Visibility = Visibility.Collapsed;
            if (!token.IsCancellationRequested)
                Reload(record.Id);
        }
    }

    private void CancelUploadClick(object sender, RoutedEventArgs e)
    {
        CancelUploadButton.IsEnabled = false;
        currentUpload?.Cancel();
    }

    private async Task EnsureRegistered(CancellationToken token)
    {
        if (registered)
            return;
        await client!.RegisterAsync(token);
        registered = true;
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (busy || store is null || client is null)
            return;
        busy = true;
        UpdateActions();
        try
        {
            await operation(closing.Token);
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!closing.IsCancellationRequested)
                Message.Text = error switch
                {
                    ImportValidationException validation => validation.Message,
                    InvalidDataException => "文件格式、文件内容或服务响应无效，请核对所选文件。",
                    HttpRequestException or OperationCanceledException => "暂时无法连接或完成请求，请稍后刷新或继续上传。",
                    SqliteException or CryptographicException => "无法读写本机资料库。",
                    _ => "无法读取文件，请检查文件和本机权限。"
                };
        }
        finally
        {
            busy = false;
            if (!closing.IsCancellationRequested)
                UpdateActions();
        }
    }

    private static bool IsExpected(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException
            or OperationCanceledException or SqliteException or CryptographicException or System.Text.Json.JsonException;

    internal static async Task<LocalDocument?> ReselectOriginalAsync(LocalDocumentStore library, LocalDocument record,
        Func<string, string?> choose, CancellationToken token)
    {
        var name = record.Source.DisplayName;
        var title = $"原文件已移动或更改，请选择「{name}」的原始版本";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var path = choose(title);
            if (path is null)
                return null;
            try
            {
                var selected = await DocumentImportClient.InspectAsync(path, token);
                token.ThrowIfCancellationRequested();
                return library.Relocate(record, selected);
            }
            catch (ImportValidationException error)
            {
                title = $"请重选「{name}」的原始版本。{error.Message}";
            }
            catch (InvalidDataException)
            {
                title = $"文件不匹配，请重选「{name}」的原始版本，或取消后重新导入";
            }
        }
    }

    private string? ChooseDocument(string title = "选择要导入的资料")
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "PDF 和 Word 文档|*.pdf;*.docx", CheckFileExists = true };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void Reload(Guid? select = null)
    {
        select ??= (Documents.SelectedItem as DocumentRow)?.Document.Id;
        var rows = store!.ReadAll().Select(document => new DocumentRow(document, document.Id == uploadingDocument)).ToArray();
        Documents.ItemsSource = rows;
        Documents.SelectedItem = rows.FirstOrDefault(row => row.Document.Id == select);
        reloadWhenIdle = false;
        UpdateActions();
    }

    private void SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateActions();

    private void UpdateActions()
    {
        var available = !busy && client is not null && store is not null;
        ImportButton.IsEnabled = available;
        RefreshButton.Content = manualQuery is null ? "刷新状态" : "停止查询";
        RefreshButton.IsEnabled = manualQuery is null ? available && !refreshing : !manualQuery.IsCancellationRequested;
        ResumeButton.IsEnabled = available &&
            Documents.SelectedItem is DocumentRow { Document.State: "awaiting_upload" };
        RetryAnalysisButton.IsEnabled = available &&
            Documents.SelectedItem is DocumentRow { Document.State: "failed", Document.Retryable: true };
        LearnButton.IsEnabled = available && learning is null &&
            Documents.SelectedItem is DocumentRow { Document.State: "ready" };
        PreviewButton.IsEnabled = available &&
            Documents.SelectedItem is DocumentRow { Document.State: "ready" };
        RemoveButton.IsEnabled = available && Documents.SelectedItem is DocumentRow;
        RetryRemovalButton.IsEnabled = available && !syncingRemovals;
    }

    private void CloseLibrary(object? sender, EventArgs e)
    {
        timer.Stop();
        closing.Cancel();
        client?.Dispose();
    }

    private sealed record DocumentRow(LocalDocument Document, bool Uploading)
    {
        public string Name => Document.Source.DisplayName;
        public string Format => Document.Source.Format.ToUpperInvariant();
        public string LocalTime => Document.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        public string State => Uploading ? "上传中" : Document.State switch
        {
            "awaiting_upload" => "等待上传",
            "queued" => "排队中",
            "parsing" => "分析中 · 解析原文",
            "graphing" => "分析中 · 构建图谱",
            "ready" => "分析就绪",
            "failed" => Document.ErrorCode switch
            {
                "ENCRYPTED_DOCUMENT" => "分析失败 · 文件已加密",
                "INVALID_DOCUMENT" => "分析失败 · 无法解析文件",
                "LIMIT_EXCEEDED" => "分析失败 · 超出处理上限",
                "OCR_UNAVAILABLE" => "分析失败 · OCR 暂不可用",
                "PARSER_TIMEOUT" or "ANALYSIS_RETRY_EXHAUSTED" => "分析失败 · 处理超时",
                "DIGEST_MISMATCH" => "分析失败 · 原件校验异常",
                _ => "分析失败"
            },
            "deleting" => "删除中",
            "deleted" => "已删除",
            _ => "状态未知"
        };
    }
}
