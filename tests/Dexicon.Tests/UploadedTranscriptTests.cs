using System.Text;
using System.Text.Json;
using Dexicon.Core.Extraction;

namespace Dexicon.Tests;

/// <summary>An uploaded <c>.jsonl</c> is read as a workspace one is: its first bytes say whether it is a transcript.</summary>
public sealed class UploadedTranscriptTests
{
    private static string Turn(string role, string text) => JsonSerializer.Serialize(new
    {
        type = role,
        sessionId = "s-1",
        timestamp = "2026-11-12T14:03:00Z",
        // Claude Code writes what the person typed as a string, and what the assistant said as blocks.
        message = new { role, content = role == "user" ? (object)text : new[] { new { type = "text", text } } },
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyATranscriptIsReadAsItsConversation(bool transcript)
    {
        await using var harness = await IndexingHarness.StartAsync("notes");
        await using var db = harness.NewContext();
        var documents = harness.NewDocumentService(db);
        var file = transcript
            ? Turn("user", "Why does the kettle click?") + "\n" + Turn("assistant", "Its thermostat opens.") + "\n"
            : "{\"reading\": 1}\n{\"reading\": 2}\n";

        var stored = await documents.StoreAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(file)), "session.jsonl", TestContext.Current.CancellationToken);

        var read = await documents.CurrentTextFor(stored.Sha256, "session.jsonl", ct: TestContext.Current.CancellationToken);
        read.ShouldNotBeNull();
        read.Extractor.ShouldBe(transcript ? nameof(ClaudeTranscriptTextExtractor) : "PlainText");
        var text = read.Text;
        text.ShouldContain(transcript ? "Its thermostat opens." : "\"reading\": 2");
        if (transcript) text.ShouldNotContain("sessionId");
    }
}
