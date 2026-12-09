using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Minghuo.Desktop.Core;

public interface IWindowOcr
{
    Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> png, CancellationToken cancellationToken);
}

public sealed class TesseractWindowOcr : IWindowOcr
{
    private const int MaxOutput = 1024 * 1024;
    private readonly string executable;
    private readonly string languageData;

    public TesseractWindowOcr(string executable, string languageData)
    {
        this.executable = Path.GetFullPath(executable);
        this.languageData = Path.GetFullPath(languageData);
    }

    public async Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> png, CancellationToken cancellationToken)
    {
        var (width, height) = ReadDimensions(png.Span);
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "stdin", "stdout", "--tessdata-dir", languageData,
            "--oem", "1", "--psm", "11", "-l", "chi_sim+eng", "-c", "tessedit_create_tsv=1" })
            start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var name in new[] { "SYSTEMROOT", "WINDIR", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(name) is string value)
                start.Environment[name] = value;
        start.Environment["OMP_THREAD_LIMIT"] = "1";

        using var process = Process.Start(start) ?? throw new IOException("Unable to launch local OCR.");
        using var onCancel = deadline.Token.Register(() => Stop(process));
        var write = WriteAsync(process, png, deadline.Token);
        var read = ReadAsync(process, deadline.Token);
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        try
        {
            await Task.WhenAll(write, read, drain, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException("Local OCR failed.");
            return ReadLines(await read.ConfigureAwait(false), width, height);
        }
        catch (Exception error) when (deadline.IsCancellationRequested && error is IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Local OCR exceeded its deadline.");
        }
        finally
        {
            Stop(process);
        }
    }

    private static async Task WriteAsync(Process process, ReadOnlyMemory<byte> png, CancellationToken token)
    {
        await using var input = process.StandardInput.BaseStream;
        await input.WriteAsync(png, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadAsync(Process process, CancellationToken token)
    {
        var input = process.StandardOutput.BaseStream;
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int length;
        while ((length = await input.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + length > MaxOutput)
            {
                Stop(process);
                throw new InvalidDataException("The OCR output exceeded its size limit.");
            }
            buffer.Write(chunk, 0, length);
        }
        return buffer.ToArray();
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited between the check and termination.
        }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited)
        {
        }
    }

    private static (int Width, int Height) ReadDimensions(ReadOnlySpan<byte> png)
    {
        if (png.Length is < 33 or > 16 * 1024 * 1024 ||
            !png[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !png.Slice(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("OCR requires a bounded PNG frame.");
        var width = BinaryPrimitives.ReadInt32BigEndian(png.Slice(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(png.Slice(20, 4));
        if (width is < 1 or > 1920 || height is < 1 or > 1920)
            throw new InvalidDataException("The OCR frame dimensions exceed the allowed bounds.");
        return (width, height);
    }

    internal static IReadOnlyList<OcrLine> ReadLines(byte[] tsv, int width, int height)
    {
        var utf8 = new UTF8Encoding(false, true);
        using var content = new StringReader(utf8.GetString(tsv));
        var header = content.ReadLine();
        if (header != "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext")
            throw new InvalidDataException("Invalid Tesseract TSV header.");

        var boxes = new Dictionary<(int Page, int Block, int Paragraph, int Line), List<Word>>();
        var fields = new int[9];
        while (content.ReadLine() is string row)
        {
            var columns = row.Split('\t', 12);
            if (columns.Length != 12 || columns[0] != "5" || string.IsNullOrWhiteSpace(columns[11]))
                continue;
            if (!ParseFields(columns, fields) ||
                !double.TryParse(columns[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) ||
                !double.IsFinite(confidence) || confidence < 0)
                continue;

            var (left, top, boxWidth, boxHeight) = (fields[5], fields[6], fields[7], fields[8]);
            if (left < 0 || top < 0 || boxWidth < 1 || boxHeight < 1 ||
                (long)left + boxWidth > width || (long)top + boxHeight > height)
                continue;
            var centerX = (left + boxWidth / 2.0) / width;
            var centerY = (top + boxHeight / 2.0) / height;
            if (centerX is < 0.02 or > 0.98 || centerY is < 0.08 or > 0.95)
                continue;

            var line = (fields[0], fields[1], fields[2], fields[3]);
            if (!boxes.TryGetValue(line, out var words))
                boxes[line] = words = [];
            words.Add(new Word(fields[4], columns[11].Trim(), centerY));
        }

        return boxes.Values.Select(words =>
        {
            var ordered = words.OrderBy(word => word.Ordinal).ToArray();
            // Tesseract can emit Chinese characters as separate words. Keep adjacent Han tokens contiguous.
            var text = new StringBuilder();
            foreach (var word in ordered)
            {
                if (text.Length > 0 && !(IsHan(LastRune(text)) && IsHan(Rune.GetRuneAt(word.Text, 0))))
                    text.Append(' ');
                text.Append(word.Text);
            }
            return new OcrLine(text.ToString(), ordered.Average(word => word.CenterY));
        }).OrderBy(line => line.CenterY).Take(256).ToArray();
    }

    private static Rune LastRune(StringBuilder text)
    {
        var last = text[^1];
        if (!char.IsLowSurrogate(last))
            return new Rune(last);
        return new Rune(text[^2], last);
    }

    private static bool IsHan(Rune rune) => rune.Value is (>= 0x3400 and <= 0x4dbf)
        or (>= 0x4e00 and <= 0x9fff) or (>= 0x20000 and <= 0x323af);

    private static bool ParseFields(string[] columns, int[] fields)
    {
        for (var index = 0; index < fields.Length; index++)
            if (!int.TryParse(columns[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out fields[index]))
                return false;
        return true;
    }

    private sealed record Word(int Ordinal, string Text, double CenterY);
}
