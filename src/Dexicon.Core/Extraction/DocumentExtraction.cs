using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dexicon.Core.Extraction;

/// <summary>
/// Reads PDF, DOCX, PPTX, EPUB and HTML documents in a child process. A parser that overflows its stack ends
/// the process it runs in and cannot be caught, and the libraries take no cancellation token, so the child is
/// what confines a crash, what a memory cap applies to, and what can be stopped when the time is up.
///
/// The child is this program, started with <see cref="Argument"/> (<see cref="RunAsync"/>). It opens the file,
/// runs the same extractor, and writes one JSON reply to its standard output.
/// </summary>
public sealed class DocumentExtraction(IReadOnlyList<string> command, int memoryLimitMb)
{
    public const string Argument = "--extract-document";

    /// <summary>How long after the extraction budget the child is killed. Covers its start-up.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);

    private const int KeptErrorChars = 8 * 1024;

    private readonly IReadOnlyList<string> _command = command;

    /// <summary>
    /// The command that starts this program again: the running executable when it is the application's own,
    /// else the <c>dotnet</c> host with the application's assembly.
    /// </summary>
    public static IReadOnlyList<string> CommandFor(string assemblyPath, string? processPath)
    {
        var host = Path.GetFileNameWithoutExtension(processPath);
        if (processPath is not null && host == Path.GetFileNameWithoutExtension(assemblyPath)) return [processPath];
        return [processPath is not null && host == "dotnet" ? processPath : "dotnet", assemblyPath];
    }

    /// <summary>
    /// Whether this extractor runs in the child. Transcripts are read line by line by this project's own code and
    /// stay in process.
    /// </summary>
    public static bool Isolates(ITextExtractor extractor) =>
        extractor is PdfTextExtractor or DocxTextExtractor or PptxTextExtractor or EpubTextExtractor or HtmlTextExtractor;

    /// <param name="extractor">One that <see cref="Isolates"/> accepts.</param>
    /// <param name="path">The file the child opens.</param>
    /// <param name="expectedSha">
    /// The SHA-256 of the bytes the caller read, so that text of a file replaced in between is not stored under
    /// the old hash. Null to skip the check.
    /// </param>
    /// <param name="fileName">The name used in messages.</param>
    /// <param name="timeoutSeconds">The extraction budget, or 0 for none.</param>
    /// <exception cref="ExtractionFailedException">
    /// What the extractor threw, or a failure of the child itself. A stack overflow is a verdict on the file
    /// (<see cref="UnreadableDocumentException"/>); any other exit without a reply is tried again later.
    /// </exception>
    public async Task<ExtractedText> ExtractAsync(
        ITextExtractor extractor, string path, string? expectedSha, string fileName, int timeoutSeconds,
        CancellationToken ct)
    {
        var start = new ProcessStartInfo(_command[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var part in _command.Skip(1)) start.ArgumentList.Add(part);
        foreach (var part in new[] { Argument, extractor.GetType().Name, path, fileName,
                     timeoutSeconds.ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(part);

        // The child parses files from outside and needs none of the server's settings, several of which are secrets.
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>()
                     .Where(k => k.StartsWith("DEXICON", StringComparison.OrdinalIgnoreCase)))
            start.Environment.Remove(name);
        if (memoryLimitMb > 0)
            start.Environment["DOTNET_GCHeapHardLimit"] = "0x" + (memoryLimitMb * 1024L * 1024L).ToString("x", CultureInfo.InvariantCulture);

        using var process = Process.Start(start)
            ?? throw new ExtractionFailedException($"'{fileName}' could not be read: the extraction process did not start.");
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output, CancellationToken.None);
        var errors = ReadCappedAsync(process.StandardError);

        using var clock = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutSeconds > 0) clock.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds) + Grace);
        try
        {
            await process.WaitForExitAsync(clock.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(reading, errors);
            ct.ThrowIfCancellationRequested();
            throw new DeadlineStream(Stream.Null, TimeSpan.FromSeconds(timeoutSeconds), fileName).TimedOut();
        }

        await reading;
        var stderr = await errors;

        var reply = process.ExitCode == 0 ? Parse(output) : null;
        if (reply is null)
        {
            if (stderr.Contains("Stack overflow", StringComparison.OrdinalIgnoreCase))
                throw new UnreadableDocumentException(
                    $"'{fileName}' could not be read: its structure is nested too deeply.");
            throw new ExtractionFailedException(
                $"'{fileName}' could not be read: the extraction process stopped (exit code {process.ExitCode}). "
                + "DEXICON__INDEXING__EXTRACTIONMEMORYMB limits its memory.");
        }

        if (expectedSha is not null && reply.Sha256 is not null && reply.Sha256 != expectedSha)
            throw new ExtractionFailedException($"'{fileName}' changed while it was being read.");

        return reply.Failure switch
        {
            null when reply.Result is not null => reply.Result,
            Unreadable => throw new UnreadableDocumentException(reply.Message!) { Unexpected = reply.Unexpected },
            TimedOut => throw new ExtractionTimeoutException(reply.Message!),
            _ => throw new ExtractionFailedException(reply.Message ?? $"'{fileName}' could not be read."),
        };
    }

    /// <summary>The child's side. <paramref name="args"/> starts with <see cref="Argument"/>.</summary>
    /// <returns>The exit code: 0 when a reply was written, whatever it says.</returns>
    public static async Task<int> RunAsync(string[] args, Stream output)
    {
        if (args is not [Argument, var name, var path, var fileName, var seconds]) return 2;

        // Nothing but the reply goes to standard output.
        Console.SetOut(Console.Error);
        await JsonSerializer.SerializeAsync(
            output, await ReadAsync(name, path, fileName, int.Parse(seconds, CultureInfo.InvariantCulture)), ReplyJson);
        await output.FlushAsync();
        return 0;
    }

    // Text in any script goes through as it is. The default escapes every character outside ASCII to six bytes.
    private static readonly JsonSerializerOptions ReplyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private const string Unreadable = "unreadable";
    private const string TimedOut = "timeout";
    private const string Failed = "failed";

    private sealed record Reply(
        string? Sha256, ExtractedText? Result, string? Failure = null, string? Message = null, bool Unexpected = false);

    private static async Task<Reply> ReadAsync(string name, string path, string fileName, int timeoutSeconds)
    {
        string? sha = null;
        DeadlineStream? deadline = null;
        try
        {
            var extractor = ExtractorRegistry.Named(name)
                ?? throw new ExtractionFailedException($"There is no extractor named {name}.");
            await using var file = File.OpenRead(path);
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
            file.Position = 0;

            if (timeoutSeconds > 0)
                deadline = new DeadlineStream(file, TimeSpan.FromSeconds(timeoutSeconds), fileName);
            var extracted = extractor.Extract((Stream?)deadline ?? file, fileName);

            // An extractor that caught the timeout and went on has read part of the file.
            if (deadline is { Expired: true }) throw deadline.TimedOut();
            return new Reply(sha, extracted);
        }
        catch (Exception ex)
        {
            if (ex is ExtractionTimeoutException || deadline is { Expired: true })
                return new Reply(sha, null, TimedOut,
                    ex is ExtractionTimeoutException ? ex.Message : deadline!.TimedOut(ex).Message);

            var failure = ex as ExtractionFailedException
                ?? ExtractionFailures.Of($"'{fileName}' could not be read.", null, "cause", ex);
            return failure is UnreadableDocumentException unreadable
                ? new Reply(sha, null, Unreadable, failure.Message, unreadable.Unexpected)
                : new Reply(sha, null, Failed, failure.Message);
        }
    }

    private static Reply? Parse(MemoryStream output)
    {
        try { return JsonSerializer.Deserialize<Reply>(output.GetBuffer().AsSpan(0, (int)output.Length)); }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads to the end, keeping the start: a full pipe would block the child.</summary>
    private static async Task<string> ReadCappedAsync(StreamReader reader)
    {
        var kept = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
            kept.Append(buffer, 0, Math.Min(read, KeptErrorChars - kept.Length));
        return kept.ToString();
    }
}
