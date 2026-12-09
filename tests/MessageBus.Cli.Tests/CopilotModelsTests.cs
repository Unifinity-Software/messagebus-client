using System.Net;
using System.Text;
using System.Text.Json;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Machines;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>Copilot CLI's models, read from GitHub's Copilot service with a fake service and keyring.</summary>
public sealed class CopilotModelsTests
{
    private const string Token = "gho_FakeTokenForTestsOnly0123456789";

    /// <summary>A `GET /models` answer cut down to the fields read; the model names are made up.</summary>
    private const string Models = """
        {"data":[
          {"id":"gpt-test-1","capabilities":{"type":"chat"},"model_picker_enabled":true,"policy":{"state":"enabled"}},
          {"id":"claude-test-2","capabilities":{"type":"chat"},"model_picker_enabled":true},
          {"id":"admin-off","capabilities":{"type":"chat"},"model_picker_enabled":true,"policy":{"state":"disabled"}},
          {"id":"needs-enabling","capabilities":{"type":"chat"},"model_picker_enabled":true,"policy":{"state":"unconfigured"}},
          {"id":"hidden-chat","capabilities":{"type":"chat"},"model_picker_enabled":false},
          {"id":"text-embedding-test","capabilities":{"type":"embeddings"},"model_picker_enabled":true},
          {"id":"gpt-test-1","capabilities":{"type":"chat"},"model_picker_enabled":true}
        ]}
        """;

    [Fact]
    public void Only_chat_models_the_picker_shows_and_policy_allows_are_reported()
    {
        Assert.Equal(["gpt-test-1", "claude-test-2"], CopilotModels.ParseModels(Models));
        Assert.Null(CopilotModels.ParseModels("""{"data":[{"id":"x","capabilities":{"type":"embeddings"},"model_picker_enabled":true}]}"""));
        Assert.Null(CopilotModels.ParseModels("""{"models":[]}"""));
        Assert.Null(CopilotModels.ParseModels("<html>"));
    }

    [Fact]
    public async Task A_ghe_com_login_reads_its_keyring_token_and_lists_from_the_api_github_names()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("copilot", "GitHub Copilot CLI 1.0.122.");
        machine.WriteHomeFile(".copilot/config.json", """
            // User settings belong in settings.json.
            {"lastLoggedInUser":{"host":"https://example-tenant.ghe.com","login":"test-user"},
             "loggedInUsers":[{"host":"https://example-tenant.ghe.com","login":"test-user"}],"recentModelIds":["recent-model"]}
            """);
        machine.WriteHomeFile(".copilot/settings.json", """{"model":"claude-test-2"}""");
        var accounts = new List<string>();
        var requests = new List<HttpRequestMessage>();
        machine.CopilotModels = new(() => new Service(request =>
        {
            requests.Add(request);
            return request.RequestUri!.ToString() switch
            {
                "https://api.example-tenant.ghe.com/copilot_internal/user" =>
                    Json("""{"endpoints":{"api":"https://copilot-api.example-tenant.ghe.com"}}"""),
                "https://copilot-api.example-tenant.ghe.com/models" => Json(Models),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }), (account, _) =>
        {
            accounts.Add(account);
            return Task.FromResult<string?>(account == "https://example-tenant.ghe.com:test-user" ? Token : null);
        }, machine.Time);

        var scan = await AgentScanner.ScanMachineAsync(machine.CreateHost(), TestContext.Current.CancellationToken);

        var copilot = Assert.Single(scan.Agents, a => a.Agent is { Kind: AgentKind.Copilot, Found: true }).Agent;
        Assert.Equal(["claude-test-2", "gpt-test-1"], copilot.Models); // the default first
        Assert.Equal("claude-test-2", copilot.DefaultModel);
        Assert.False(copilot.ModelsPartial);
        Assert.Equal(["https://example-tenant.ghe.com:test-user"], accounts);
        var models = requests.Last();
        Assert.Equal("Bearer " + Token, models.Headers.Authorization?.ToString());
        Assert.Equal(CopilotModels.IntegrationId, Assert.Single(models.Headers.GetValues("Copilot-Integration-Id")));
        Assert.Equal(CopilotModels.ApiVersion, Assert.Single(models.Headers.GetValues("X-GitHub-Api-Version")));
        var doctor = await machine.RunAsync("doctor");
        Assert.Contains("GitHub Copilot CLI models: claude-test-2, gpt-test-1 · default: claude-test-2" + Environment.NewLine, doctor.Output);
        Assert.DoesNotContain(Token, doctor.Output + doctor.Error + JsonSerializer.Serialize(scan.Agents.Select(a => a.Agent)), StringComparison.Ordinal);
    }

    public enum Failure { NoToken, UnsupportedToken, ServerError, NotAModelList, Unreachable }

    [Theory]
    [InlineData(Failure.NoToken)]
    [InlineData(Failure.UnsupportedToken)]
    [InlineData(Failure.ServerError)]
    [InlineData(Failure.NotAModelList)]
    [InlineData(Failure.Unreachable)]
    public async Task A_failure_reports_the_default_and_recent_models_as_partial_without_the_token(Failure failure)
    {
        using var machine = new TestMachine();
        var token = failure == Failure.UnsupportedToken ? "ghp_FakeClassicTokenForTests0123" : Token;
        var env = new SignInEnvironment(name => name switch
        {
            "COPILOT_GITHUB_TOKEN" when failure != Failure.NoToken => token,
            "COPILOT_MODEL" => "gpt-test-1",
            _ => null,
        }, new Dictionary<string, string>());
        var locations = new AgentLocations(machine.CreateHost(), env.Get);
        Directory.CreateDirectory(locations.CopilotDirectory);
        File.WriteAllText(locations.CopilotConfig, """{"recentModelIds":["recent-a","gpt-test-1","recent-b"]}""");
        var calls = new List<Uri>();
        var source = new CopilotModelSource(() => new Service(request =>
        {
            calls.Add(request.RequestUri!);
            return failure switch
            {
                Failure.ServerError => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(token) },
                Failure.NotAModelList => Json("""{"data":"surprise"}"""),
                _ => throw new HttpRequestException("unreachable " + token),
            };
        }), (_, _) => Task.FromResult<string?>(null), machine.Time);

        var read = await ModelCatalog.ReadAsync(AgentKind.Copilot, Path.Combine(machine.Bin, "copilot-unavailable"), "1.0.122", locations, env,
            TestContext.Current.CancellationToken, source);

        Assert.Equal("gpt-test-1", read.Default);
        Assert.Equal(["gpt-test-1", "recent-a", "recent-b"], read.Models);
        Assert.True(read.Partial);
        if (failure is Failure.NoToken or Failure.UnsupportedToken) Assert.Empty(calls);
        else Assert.Contains(new Uri("https://api.githubcopilot.com/models"), calls); // github.com's default host when GitHub doesn't say
        Assert.DoesNotContain(token, JsonSerializer.Serialize(read), StringComparison.Ordinal);
    }

    [Fact]
    public void Windows_keyring_secrets_decode_from_utf16_and_utf8()
    {
        Assert.Equal(Token, CopilotKeyring.Decode(Encoding.Unicode.GetBytes(Token)));
        Assert.Equal(Token, CopilotKeyring.Decode(Encoding.UTF8.GetBytes(Token)));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Service(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
