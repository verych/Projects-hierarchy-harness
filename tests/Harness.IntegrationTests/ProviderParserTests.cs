using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers;
using Harness.Providers.Claude;
using Harness.Providers.Codex;
using Harness.Providers.Process;

namespace Harness.IntegrationTests;

/// <summary>Offline compatibility fixtures of the CLI adapters (run in normal CI, no account needed).</summary>
public sealed class ProviderParserTests
{
    private static ClaudeStreamParser FeedClaude(string fixture)
    {
        var parser = new ClaudeStreamParser();
        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude", fixture)))
            parser.Feed(line);
        return parser;
    }

    [Fact]
    public void Claude_Success_ReturnsStructuredOutputAndSession()
    {
        var p = FeedClaude("success.jsonl");
        var r = p.ToResult(0, "", "claude.ai");
        Assert.True(r.Success);
        Assert.Contains("SubmitReport", r.OutputJson);
        Assert.Equal("40a4cada-ab47-480e-a1f9-8ff16a4f131b", r.ProviderSessionId);
        Assert.Equal(966, r.Usage!.OutputTokens);
        Assert.Equal("allowed_warning", p.RateLimitStatus);
    }

    [Fact]
    public void Claude_NetworkError_IsNetworkUnavailable_NotSuccessDespiteSubtype()
    {
        var r = FeedClaude("network-error.jsonl").ToResult(1, "", "claude.ai");
        Assert.False(r.Success);
        Assert.Equal(FailureKind.NetworkUnavailable, r.Failure!.Kind);
        Assert.Contains("ECONNRESET", r.Failure.Evidence);
    }

    [Fact]
    public void Claude_RateLimited_UsesReportedResetTimeOnly()
    {
        var r = FeedClaude("rate-limited.jsonl").ToResult(1, "", "claude.ai");
        Assert.Equal(FailureKind.RateLimited, r.Failure!.Kind);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1792792800).UtcDateTime, r.Failure.RetryAfter);
    }

    [Theory]
    [InlineData("api-key-source.jsonl", "API-ключ")]
    [InlineData("tools-enabled.jsonl", "инструментами")]
    public void Claude_UnadmittedConfiguration_IsAViolation(string fixture, string expected)
    {
        var p = FeedClaude(fixture);
        Assert.NotNull(p.Violation);
        Assert.Contains(expected, p.Violation);
        Assert.False(p.ToResult(0, "", "x").Success);
    }

    [Fact]
    public void Claude_ExitZeroWithoutResult_IsNotSuccess()
    {
        var p = new ClaudeStreamParser();
        p.Feed("""{"type":"system","subtype":"init","session_id":"s","tools":["StructuredOutput"],"mcp_servers":[],"apiKeySource":"none"}""");
        var r = p.ToResult(0, "", "x");
        Assert.False(r.Success);
        Assert.Equal(FailureKind.ProviderError, r.Failure!.Kind);
    }

    [Fact]
    public void Claude_Arguments_DisableToolsAndUseOwnSession()
    {
        var req = new ProviderTurnRequest
        {
            Profile = new ProviderProfile(), ModelId = "haiku", ResponseSchemaJson = "{}",
            Settings = new ModelSettings { ReasoningEffort = "low" }, ResumeSessionId = "abc",
        };
        var args = ClaudeCodeProvider.BuildArguments(req, "p.txt");
        Assert.Equal("", args[args.IndexOf("--tools") + 1]);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("", args[args.IndexOf("--setting-sources") + 1]);
        Assert.Equal("abc", args[args.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--continue", args);
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
        var fresh = ClaudeCodeProvider.BuildArguments(req with { ResumeSessionId = null, NewSessionId = Guid.Empty.ToString() }, "p.txt");
        Assert.Contains("--session-id", fresh);
        var noEffort = ClaudeCodeProvider.BuildArguments(req with { Settings = new ModelSettings() }, "p.txt");
        Assert.DoesNotContain("--effort", noEffort); // Default means no override at all
    }

    [Fact]
    public void ClaudeAuthStatus_IsParsed()
    {
        var (logged, mode, note) = ClaudeCodeProvider.ParseAuth("""{"loggedIn":true,"authMethod":"claude.ai","subscriptionType":"pro"}""");
        Assert.True(logged);
        Assert.Equal("claude.ai", mode);
        Assert.Contains("pro", note);
    }

    [Fact]
    public void Codex_DocumentedStream_IsParsed()
    {
        var p = Feed<CodexEventParser>("success.jsonl", (x, l) => x.Feed(l));
        var r = p.ToResult(0, "");
        Assert.True(r.Success);
        Assert.Equal("0199a213-81c0-7800-8aa1-bbab2a035a53", r.ProviderSessionId);
        Assert.Equal(122, r.Usage!.OutputTokens);
    }

    [Fact]
    public void Codex_OwnToolExecution_IsAViolation_AndFailureIsClassified()
    {
        Assert.NotNull(Feed<CodexEventParser>("tool-attempt.jsonl", (x, l) => x.Feed(l)).Violation);
        var failed = Feed<CodexEventParser>("failed.jsonl", (x, l) => x.Feed(l)).ToResult(1, "");
        Assert.Equal(FailureKind.RateLimited, failed.Failure!.Kind);
    }

    [Fact]
    public void Codex_IsNotAdmittedUntilBoundaryIsVerified()
    {
        var caps = new CodexProvider().GetCapabilities(new ProviderProfile { ProviderId = ProviderIds.Codex });
        Assert.NotNull(caps.AdmissionBlocker);
    }

    [Fact]
    public void Codex_Unisolated_IsAdmittedByOwnersChoice_NativeActionsAreLoggedNotStopped()
    {
        var profile = new ProviderProfile { ProviderId = ProviderIds.Codex, Settings = new() { ["isolation"] = "off", ["toolTransport"] = "mcp" } };
        var caps = new CodexProvider().GetCapabilities(profile);
        Assert.Null(caps.AdmissionBlocker);
        Assert.True(caps.Unisolated);
        var admitted = Core.Tools.ToolAdmission.Resolve(new PermissionPolicy { Mode = ExecutionMode.BrokerOnly, Folders = [new FolderRule(@"C:\w", Access.Allow, Access.Deny, Access.Deny)] },
            caps, profile, _ => null, ["fs_read", "fs_write"], _ => false);
        Assert.Null(admitted.Blocker);
        Assert.Equal("mcp", admitted.Transport);
        Assert.Contains("fs_read", admitted.Tools);
        Assert.Contains("Без изоляции", admitted.Explanation);

        var p = new CodexEventParser { AllowNativeTools = true };
        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "codex", "tool-attempt.jsonl")))
            p.Feed(line);
        Assert.Null(p.Violation);
        Assert.Equal("{\"commands\":[]}", CodexEventParser.ExtractObject("```json\n{\"commands\":[]}\n```"));
    }

    [Fact]
    public void Codex_Arguments_ResumeSubcommand_SandboxAndBridge()
    {
        var profile = new ProviderProfile { ProviderId = ProviderIds.Codex, Settings = new() { ["isolation"] = "off" } };
        var args = CodexProvider.BuildArguments(new ProviderTurnRequest
        {
            Profile = profile, ModelId = "gpt-6-astra", ResumeSessionId = "thread-1", ToolTransport = "mcp",
            Mcp = new Core.Tools.McpLaunch(@"C:\b\broker.exe", ["--pipe", "p"], "harness", ["fs_read"]),
        }, CodexProvider.SandboxMode(profile));
        Assert.Equal(["exec", "resume", "thread-1"], args.Take(3));
        Assert.Contains("sandbox_mode=\"danger-full-access\"", args);
        Assert.Contains("mcp_servers.harness.enabled_tools=[\"fs_read\"]", args);
        Assert.Equal("-", args[^1]);
    }

    [Fact]
    public void LineSplitter_KeepsUtf8SplitAcrossReads_AndFlagsIncompleteTail()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("привет\nмир без конца");
        var splitter = new LineSplitter();
        var lines = new List<LineSplitter.Line>();
        for (var i = 0; i < bytes.Length; i++)
            lines.AddRange(splitter.Push([bytes[i]], 1)); // one byte at a time splits every Cyrillic char
        Assert.Equal("привет", Assert.Single(lines).Text);
        var tail = splitter.Finish()!;
        Assert.Equal("мир без конца", tail.Text);
        Assert.False(tail.Complete);
    }

    [Fact]
    public void Transcript_RendersRolesWithoutMixingAnything()
    {
        var text = Transcript.Render([new ProviderMessage("user", "вход"), new ProviderMessage("assistant", "{}")]);
        Assert.Contains("### Входящее", text);
        Assert.Contains("### Твой прошлый ответ", text);
    }

    private static T Feed<T>(string fixture, Action<T, string> feed) where T : new()
    {
        var parser = new T();
        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "codex", fixture)))
            feed(parser, line);
        return parser;
    }
}
