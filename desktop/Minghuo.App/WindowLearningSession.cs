using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Minghuo.Desktop.Core;
using Minghuo.Windows;

namespace Minghuo.App;

internal sealed record LearningUpdate(string State, ReadingLocation? Location = null);

internal sealed class WindowLearningSession(
    WindowTarget target, WindowReadingPipeline pipeline, Func<string?, bool> matchesTitle)
{
    private static readonly TimeSpan NoFrameTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    public Task RunAsync(IProgress<LearningUpdate> progress, CancellationToken token) =>
        Task.Run(() => RunCoreAsync(progress, token), token);

    private async Task RunCoreAsync(IProgress<LearningUpdate> progress, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            while (target.HasSameIdentity())
            {
                token.ThrowIfCancellationRequested();
                if (!target.IsCurrent())
                {
                    progress.Report(new LearningUpdate("unavailable"));
                    await Task.Delay(PollInterval, token).ConfigureAwait(false);
                    continue;
                }
                var generation = pipeline.Activate();
                try
                {
                    await using var capture = await SingleWindowCapture.StartConfirmedAsync(target).ConfigureAwait(false);
                    await ReadActiveAsync(capture, generation, clock, progress, token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is COMException or InvalidOperationException or IOException)
                {
                    pipeline.Pause();
                    if (target.IsCurrent())
                    {
                        progress.Report(new LearningUpdate("capture_failed"));
                        return;
                    }
                }
                finally
                {
                    pipeline.Pause();
                }
            }
            progress.Report(new LearningUpdate("ended"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            pipeline.Pause();
        }
    }

    private async Task ReadActiveAsync(SingleWindowCapture capture, long generation,
        Stopwatch clock, IProgress<LearningUpdate> progress, CancellationToken token)
    {
        Task pending = Task.CompletedTask;
        try
        {
            while (target.IsCurrent())
            {
                token.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(NoFrameTimeout);
                var before = target.ReadCurrentTitle();
                WindowFrame? frame;
                try
                {
                    frame = await capture.ReadFrameAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    pipeline.CheckUnavailable(generation, clock.Elapsed);
                    progress.Report(new LearningUpdate("unavailable"));
                    if (!deadline.IsCancellationRequested)
                        break;
                    continue;
                }
                using (frame)
                {
                    if (frame is null)
                        break;
                    if (pending.IsCompleted)
                        await pending.ConfigureAwait(false);
                    var after = target.ReadCurrentTitle();
                    var confirmed = string.Equals(before, after, StringComparison.Ordinal) && matchesTitle(after);
                    var sample = pipeline.SubmitFrameAsync(generation, clock.Elapsed,
                        confirmed, frame.Thumbnail, frame.Png);
                    // While OCR is running, incoming frames are still eligible to invalidate it.
                    if (!sample.IsCompleted || pending.IsCompleted)
                        pending = sample;
                    else
                        await sample.ConfigureAwait(false);
                    var location = pipeline.Current;
                    progress.Report(new LearningUpdate(location is not null ? "matched" :
                        confirmed ? "unmatched" : "different_document", location));
                }
                await Task.Delay(PollInterval, token).ConfigureAwait(false);
            }
        }
        finally
        {
            pipeline.Pause();
            await pending.ConfigureAwait(false);
        }
    }
}
