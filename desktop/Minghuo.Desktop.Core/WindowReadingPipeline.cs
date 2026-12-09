using System.Security.Cryptography;

namespace Minghuo.Desktop.Core;

public sealed class WindowReadingPipeline(ReadingLocator locator, IWindowOcr ocr)
{
    private readonly object sync = new();
    private readonly FrameStabilityGate stability = new();
    private PendingOcr? pending;
    private long captureGeneration;
    private long sampleSequence;
    private bool active;

    public ReadingLocation? Current
    {
        get { lock (sync) return locator.Current; }
    }

    public long Activate()
    {
        lock (sync)
        {
            active = true;
            ResetLocation();
            return ++captureGeneration;
        }
    }

    public void Pause()
    {
        lock (sync)
        {
            active = false;
            captureGeneration++;
            ResetLocation();
        }
    }

    public void CheckUnavailable(long generation, TimeSpan timestamp)
    {
        lock (sync)
        {
            if (active && generation == captureGeneration && stability.CheckMissing(timestamp))
                InvalidateLocator();
        }
    }

    public async Task SubmitFrameAsync(long generation, TimeSpan sampleTime, bool documentIdentityConfirmed,
        ReadOnlyMemory<byte> thumbnail, ReadOnlyMemory<byte> png)
    {
        PendingOcr work;
        byte[] image;
        lock (sync)
        {
            if (!active || generation != captureGeneration)
                return;
            if (!documentIdentityConfirmed || thumbnail.Length != FrameStabilityGate.ThumbnailSize ||
                png.Length is < 33 or > 16 * 1024 * 1024)
            {
                ResetLocation();
                return;
            }

            var decision = stability.Accept(thumbnail.Span, sampleTime);
            if (decision.PositionInvalidated)
                InvalidateLocator();
            if (!decision.SampleOcr || pending is not null)
                return;
            stability.MarkOcrStarted(sampleTime);
            work = new PendingOcr(locator.Generation, ++sampleSequence);
            pending = work;
            image = png.ToArray();
        }

        try
        {
            var lines = await ocr.ReadAsync(image, work.Source.Token).ConfigureAwait(false);
            lock (sync)
                if (IsCurrent(work, generation))
                    locator.Observe(new ReadingObservation(work.LocatorGeneration, work.Sequence, sampleTime, true, lines));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException
            or TimeoutException or System.ComponentModel.Win32Exception or System.Text.DecoderFallbackException)
        {
            lock (sync)
                if (IsCurrent(work, generation))
                    locator.Invalidate();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(image);
            Task? cancellation;
            lock (sync)
            {
                pending = null;
                cancellation = work.Cancellation;
            }
            try
            {
                if (cancellation is not null)
                    await cancellation.ConfigureAwait(false);
            }
            finally
            {
                work.Source.Dispose();
            }
        }
    }

    private bool IsCurrent(PendingOcr work, long generation) =>
        active && generation == captureGeneration && work.LocatorGeneration == locator.Generation &&
        !work.Source.IsCancellationRequested;

    private void ResetLocation()
    {
        stability.Reset();
        InvalidateLocator();
    }

    private void InvalidateLocator()
    {
        locator.Invalidate();
        if (pending is { Cancellation: null } work)
            work.Cancellation = work.Source.CancelAsync();
    }

    private sealed class PendingOcr(long locatorGeneration, long sequence)
    {
        public long LocatorGeneration { get; } = locatorGeneration;
        public long Sequence { get; } = sequence;
        public CancellationTokenSource Source { get; } = new();
        public Task? Cancellation { get; set; }
    }
}
