using System.Text.RegularExpressions;
using Dexicon.Api;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// The command a new key comes with, and every copy of it in the docs, registers Dexicon at
/// Claude Code's user scope. Its project and local scopes are keyed by the literal
/// working-directory string, so a server added from one shell can be missing from a session
/// started in another. The command and all five documented copies once left the scope out.
/// </summary>
public sealed class McpAddCommandTests
{
    [Fact]
    public void TheAccessDialogsCommandRegistersAtUserScope()
    {
        var command = SystemEndpoints.McpAddCommand("dex_example");

        command.ShouldContain("claude mcp add --transport http dexicon http://localhost:8477/mcp");
        command.ShouldContain("--header \"Authorization: Bearer dex_example\"");
        command.ShouldEndWith("--scope user");
        command.ShouldNotContain("\n", customMessage: "PowerShell would run the first line alone");
    }

    [Fact]
    public void TheCommandUsesTheAddressTheCallerReachedTheServerAt()
    {
        SystemEndpoints.McpAddCommand("dex_example", "https://dexicon.example:9443")
            .ShouldContain("dexicon https://dexicon.example:9443/mcp ");

        // Square brackets are a pattern to a shell, so an IPv6 address is quoted.
        SystemEndpoints.McpAddCommand("dex_example", "http://[::1]:8477")
            .ShouldContain("dexicon \"http://[::1]:8477/mcp\" ");
    }

    [Theory]
    [InlineData("http://127.0.0.1:18494", "http", "127.0.0.1:18494", "http://127.0.0.1:18494")]
    [InlineData("https://dexicon.example", "http", "dexicon:8477", "https://dexicon.example")] // TLS ends at a proxy
    [InlineData(null, "http", "my_host:9000", "http://my_host:9000")]
    [InlineData(null, "https", "[::1]:8477", "https://[::1]:8477")]
    [InlineData("null", "http", "nas.local:8477", "http://nas.local:8477")]
    [InlineData("http://a$(id).example", "http", "nas.local", "http://nas.local")]
    [InlineData("http://a.example/path", "http", "nas.local", "http://nas.local")]
    [InlineData("http://a.example\n", "http", "nas.local", "http://nas.local")]
    [InlineData(null, "http", "a;rm -rf ~", null)]
    [InlineData(null, "http", "a`id`", null)]
    [InlineData(null, "http", "", null)]
    public void OnlyAPlainAddressIsTakenFromTheRequest(string? origin, string scheme, string host, string? expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = scheme;
        request.Host = new HostString(host);
        if (origin is not null) request.Headers.Origin = origin;

        RequestContext.AddressOf(request).ShouldBe(expected);
    }

    [Theory]
    [InlineData("https", "https://dexicon.example")]
    [InlineData("http", "http://dexicon.example")]
    [InlineData("ftp", "http://dexicon.example")]
    [InlineData("https, http", "https://dexicon.example")] // two proxies
    public void AProxyThatEndsTlsRaisesTheAddressToHttps(string forwarded, string expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = "http";
        request.Host = new HostString("dexicon.example");
        request.Headers["X-Forwarded-Proto"] = forwarded;

        RequestContext.AddressOf(request).ShouldBe(expected);
    }

    [Fact]
    public void EveryDocumentedAddCommandNamesItsScope()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md")
            .Append(Path.Combine(root, "README.md"));

        // Fenced blocks only: prose that mentions the command in passing records a run, and
        // is not something to paste.
        var fence = new Regex(@"```[a-z]*\r?\n(.*?)```", RegexOptions.Singleline);
        var blocks = files
            .SelectMany(f => fence.Matches(File.ReadAllText(f))
                .Select(m => (File: Path.GetRelativePath(root, f), Text: m.Groups[1].Value)))
            .Where(b => b.Text.Contains("claude mcp add", StringComparison.Ordinal))
            .ToList();

        // The scan's reach: README, docs/06, 08, 09 and 12 each hold one.
        blocks.Count.ShouldBeGreaterThanOrEqualTo(5, string.Join(", ", blocks.Select(b => b.File)));

        blocks.Where(b => !b.Text.Contains("--scope", StringComparison.Ordinal))
            .Select(b => b.File).ShouldBeEmpty("a documented `claude mcp add` with no --scope");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Dexicon.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate the repository root.");
    }
}
