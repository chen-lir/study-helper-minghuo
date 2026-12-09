namespace Minghuo.Desktop.Core;

public readonly record struct FrameDecision(bool PositionInvalidated, bool SampleOcr);

public sealed class FrameStabilityGate
{
    public const int ThumbnailSize = 32 * 32;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StableInterval = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan OcrInterval = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan MissingAfter = TimeSpan.FromMilliseconds(1500);
    private readonly byte[] reference = new byte[ThumbnailSize];
    private TimeSpan? lastFrame;
    private TimeSpan? rejectThrough;
    private TimeSpan? lastSample;
    private TimeSpan? referenceSince;
    private TimeSpan? lastOcr;

    public FrameDecision Accept(ReadOnlySpan<byte> grayscale, TimeSpan time)
    {
        if (grayscale.Length != ThumbnailSize)
            throw new ArgumentException("The grayscale thumbnail must be 32 by 32 pixels.", nameof(grayscale));
        if ((rejectThrough is TimeSpan floor && time <= floor) || (lastFrame is TimeSpan prior && time <= prior))
            return default;

        if (lastFrame is TimeSpan seen && time - seen >= MissingAfter)
            Reset();
        lastFrame = time;

        if (lastSample is TimeSpan sampled && time - sampled < SampleInterval)
            return default;
        lastSample = time;

        if (referenceSince is null || Changed(grayscale))
        {
            grayscale.CopyTo(reference);
            referenceSince = time;
            return new FrameDecision(true, false);
        }

        return new FrameDecision(false,
            time - referenceSince.Value >= StableInterval &&
            (lastOcr is null || time - lastOcr.Value >= OcrInterval));
    }

    public void MarkOcrStarted(TimeSpan time) => lastOcr = time;

    public bool CheckMissing(TimeSpan time)
    {
        if (lastFrame is not TimeSpan seen || time - seen < MissingAfter)
            return false;
        Reset();
        rejectThrough = time;
        return true;
    }

    public void Reset()
    {
        lastFrame = lastSample = referenceSince = lastOcr = rejectThrough = null;
        Array.Clear(reference);
    }

    private bool Changed(ReadOnlySpan<byte> thumbnail)
    {
        var difference = 0;
        for (var index = 0; index < thumbnail.Length; index++)
            difference += Math.Abs(thumbnail[index] - reference[index]);
        return difference >= 0.035 * 255 * ThumbnailSize;
    }
}
