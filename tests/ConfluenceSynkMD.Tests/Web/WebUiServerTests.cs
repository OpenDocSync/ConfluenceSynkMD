using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using ConfluenceSynkMD.Web;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Serilog;

namespace ConfluenceSynkMD.Tests.Web;

public sealed class WebUiServerTests : IAsyncLifetime, IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"csmd-web-{Guid.NewGuid():N}");
    private Microsoft.AspNetCore.Builder.WebApplication? _app;
    private HttpClient _client = null!;
    private IConfluenceApiClient _mockApi = null!;
    private IConfluenceHealthCheck _mockHealth = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "hello.md"),
            """
            ---
            title: Hello Web UI
            ---
            # Hello Web UI

            ```mermaid
            graph TD
              A[Start] --> B[End]
            ```

            $$\frac{1}{2}$$
            """);

        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "second.md"),
            """
            # Second Doc

            Some body text.
            """);

        _mockApi = Substitute.For<IConfluenceApiClient>();
        _mockApi.GetSpacesAsync(Arg.Any<CancellationToken>())
            .Returns([new ConfluenceSpace("space-1", "DOCS", "Documentation", "home-1")]);
        _mockApi.GetSpaceByKeyAsync("DOCS", Arg.Any<CancellationToken>())
            .Returns(new ConfluenceSpace("space-1", "DOCS", "Documentation", "home-1"));
        _mockApi.GetPagesInSpaceAsync("space-1", Arg.Any<CancellationToken>())
            .Returns(AsyncPages(
                new ConfluencePage("home-1", "Home", "space-1", null, null, new ConfluenceVersion(1)),
                new ConfluencePage("page-2", "Guide", "space-1", "home-1", null, new ConfluenceVersion(3))));

        _mockHealth = Substitute.For<IConfluenceHealthCheck>();
        _mockHealth.CheckAsync(Arg.Any<CancellationToken>())
            .Returns(new HealthCheckResult
            {
                Status = HealthCheckStatus.Healthy,
                Message = "Connected to Confluence Cloud"
            });

        var configPath = Path.Combine(_tempDir, ".confluencesynkmd.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Confluence:BaseUrl"] = "https://example.atlassian.net",
                ["Confluence:AuthMode"] = "Basic",
                ["Confluence:UserEmail"] = "dev@example.com",
                ["Confluence:ApiToken"] = "super-secret-token-1234"
            })
            .Build();

        var logger = Substitute.For<ILogger>();
        logger.ForContext(Arg.Any<Type>()).Returns(logger);
        logger.ForContext<ConfluenceSynkMD.Commands.DoctorCommand>().Returns(logger);
        logger.ForContext<MermaidRenderer>().Returns(logger);
        logger.ForContext<LatexRenderer>().Returns(logger);

        var launch = new WebUiLaunchOptions(
            Host: "127.0.0.1",
            Port: 0,
            WorkspacePath: _tempDir,
            ConfigPath: configPath,
            OpenBrowser: false);

        _app = WebUiServer.BuildApp(launch, configuration, logger, services =>
        {
            services.AddSingleton(_mockApi);
            services.AddSingleton(_mockHealth);
        });

        await _app.StartAsync();
        var baseAddress = new Uri(_app.Urls.First());
        _client = new HttpClient { BaseAddress = baseAddress };
    }

    public void Dispose()
    {
        _client?.Dispose();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task StatusEndpoint_Should_ReturnRuntimeAndDoctorChecks()
    {
        var previousProfile = Environment.GetEnvironmentVariable("CONFLUENCE_IMAGE_PROFILE");
        try
        {
            Environment.SetEnvironmentVariable("CONFLUENCE_IMAGE_PROFILE", "standard");
            var res = await _client!.GetFromJsonAsync<UiStatusResponse>("/api/status?renderersOnly=false", WebUiServer.JsonOptions);

            res.Should().NotBeNull();
            res!.Profile.Should().Be("standard");
            res.Runtime.Should().Contain(".NET");
            res.Doctor.AllOk.Should().BeTrue();
            res.Doctor.Checks.Should().Contain(c => c.Name == "Mermaid" && c.Ok);
            res.Doctor.Checks.Should().Contain(c => c.Name == "LaTeX" && c.Ok);
            res.Doctor.Checks.Should().Contain(c => c.Name == "Confluence auth" && c.Ok);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONFLUENCE_IMAGE_PROFILE", previousProfile);
        }
    }

    [Fact]
    public async Task ConfigEndpoints_Should_MaskSecretsAndPersistUpdates()
    {
        var initial = await _client!.GetFromJsonAsync<UiConfigResponse>("/api/config", WebUiServer.JsonOptions);
        initial.Should().NotBeNull();
        initial!.HasApiToken.Should().BeTrue();
        initial.ApiTokenMasked.Should().NotContain("super-secret");
        initial.ApiTokenMasked.Should().Contain("••••");

        var updateRes = await _client.PutAsJsonAsync("/api/config", new UiConfigUpdateRequest(
            BaseUrl: "https://updated.atlassian.net",
            ApiPath: "/wiki",
            ApiVersion: "v2",
            AuthMode: "Basic",
            UserEmail: "new@example.com",
            ApiToken: initial.ApiTokenMasked, // masked placeholder must preserve existing secret
            BearerToken: null,
            KrokiUrl: "http://kroki:8000",
            OptimizeImages: true,
            MaxImageWidth: 1400,
            SaveToDisk: true));

        updateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateRes.Content.ReadFromJsonAsync<UiConfigResponse>(WebUiServer.JsonOptions);
        updated!.BaseUrl.Should().Be("https://updated.atlassian.net");
        updated.UserEmail.Should().Be("new@example.com");
        updated.KrokiUrl.Should().Be("http://kroki:8000");
        updated.MaxImageWidth.Should().Be(1400);
        updated.HasApiToken.Should().BeTrue();

        var savedJson = await File.ReadAllTextAsync(Path.Combine(_tempDir, ".confluencesynkmd.json"));
        savedJson.Should().Contain("https://updated.atlassian.net");
        savedJson.Should().Contain("super-secret-token-1234");
    }

    [Fact]
    public async Task ConfigTestAndConfluenceTreeEndpoints_Should_ReturnLiveData()
    {
        var testRes = await _client!.PostAsync("/api/config/test", null);
        testRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var health = await testRes.Content.ReadFromJsonAsync<UiHealthTestResponse>(WebUiServer.JsonOptions);
        health!.Ok.Should().BeTrue();

        var spaces = await _client.GetFromJsonAsync<List<UiSpaceDto>>("/api/confluence/spaces", WebUiServer.JsonOptions);
        spaces.Should().ContainSingle(s => s.Key == "DOCS");

        var tree = await _client.GetFromJsonAsync<UiSpaceTreeResponse>("/api/confluence/spaces/DOCS/tree", WebUiServer.JsonOptions);
        tree!.Space.Key.Should().Be("DOCS");
        tree.Pages.Should().HaveCount(2);
    }

    [Fact]
    public async Task WorkspaceFilesEndpoint_Should_ListMarkdownFiles()
    {
        var res = await _client!.GetFromJsonAsync<UiWorkspaceFilesResponse>(
            $"/api/workspace/files?path={Uri.EscapeDataString(_tempDir)}",
            WebUiServer.JsonOptions);

        res!.Exists.Should().BeTrue();
        res.Files.Should().HaveCount(2);
        res.Files.Select(f => f.RelativePath).Should().Contain(["hello.md", "second.md"]);
    }

    [Fact]
    public async Task DiagramPreviewEndpoint_Should_RenderNativeMermaidSvgAndLatexPng()
    {
        var mermaidRes = await _client!.PostAsJsonAsync("/api/preview/diagram",
            new UiDiagramPreviewRequest("mermaid", "graph TD\n  A --> B"));
        mermaidRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var mermaidBody = await mermaidRes.Content.ReadFromJsonAsync<UiDiagramPreviewResponse>(WebUiServer.JsonOptions);
        mermaidBody!.ContentType.Should().Be("image/svg+xml");
        mermaidBody.Content.Should().Contain("<svg");

        var latexRes = await _client.PostAsJsonAsync("/api/preview/diagram",
            new UiDiagramPreviewRequest("latex", @"\frac{1}{2}"));
        latexRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var latexBody = await latexRes.Content.ReadFromJsonAsync<UiDiagramPreviewResponse>(WebUiServer.JsonOptions);
        latexBody!.ContentType.Should().Be("image/png");
        latexBody.Content.Should().StartWith("data:image/png;base64,");

        var invalidRes = await _client.PostAsJsonAsync("/api/preview/diagram",
            new UiDiagramPreviewRequest("unknown", "abc"));
        invalidRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PlanAndSelectiveExecuteWithSse_Should_ComputeDiffsAndRunSelectedOnly()
    {
        // 1. Plan in LocalExport mode (dry-run)
        var planRes = await _client!.PostAsJsonAsync("/api/plan", new UiPlanRequest(
            Mode: "LocalExport",
            Path: _tempDir,
            SpaceKey: "DOCS",
            RenderMermaid: true,
            RenderLatex: true));

        planRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var planBody = await planRes.Content.ReadFromJsonAsync<UiPlanResponse>(WebUiServer.JsonOptions);
        planBody!.Success.Should().BeTrue();
        planBody.Plan.Should().NotBeNull();
        planBody.Plan!.Items.Should().HaveCount(2);
        planBody.Plan.CreateCount.Should().Be(2);

        var helloPlan = planBody.Plan.Items.Single(i => i.SourcePath.EndsWith("hello.md", StringComparison.OrdinalIgnoreCase));
        helloPlan.AddedLines.Should().BeGreaterThan(0);
        helloPlan.SourceMarkdown.Should().Contain("```mermaid");
        helloPlan.NewContent.Should().NotBeNullOrWhiteSpace();
        Directory.Exists(Path.Combine(_tempDir, ".confluence-export")).Should().BeFalse("dry-run must not write export dir");

        // 2. Execute selective sync for hello.md only
        var execRes = await _client.PostAsJsonAsync("/api/sync/execute", new UiExecuteRequest(
            Mode: "LocalExport",
            Path: _tempDir,
            SpaceKey: "DOCS",
            SelectedSourcePaths: [helloPlan.SourcePath]));

        execRes.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var started = await execRes.Content.ReadFromJsonAsync<UiStartRunResponse>(WebUiServer.JsonOptions);
        started!.RunId.Should().NotBeNullOrWhiteSpace();

        // 3. Consume SSE event stream until completed
        using var sseRes = await _client.GetAsync($"/api/sync/runs/{started.RunId}/events", HttpCompletionOption.ResponseHeadersRead);
        sseRes.StatusCode.Should().Be(HttpStatusCode.OK);
        sseRes.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var sseText = await sseRes.Content.ReadAsStringAsync();
        sseText.Should().Contain("event: started");
        sseText.Should().Contain("event: completed");

        // 4. Verify run snapshot & selective output on disk
        var snapshot = await _client.GetFromJsonAsync<UiRunSnapshot>($"/api/sync/runs/{started.RunId}", WebUiServer.JsonOptions);
        snapshot!.Status.Should().Be("completed");
        snapshot.Plan!.SkipCount.Should().Be(1);

        var exportDir = Path.Combine(_tempDir, ".confluence-export");
        File.Exists(Path.Combine(exportDir, "Hello Web UI.csf.html")).Should().BeTrue();
        File.Exists(Path.Combine(exportDir, "Second Doc.csf.html")).Should().BeFalse();

        var runs = await _client.GetFromJsonAsync<List<UiRunSnapshot>>("/api/sync/runs", WebUiServer.JsonOptions);
        runs.Should().Contain(r => r.RunId == started.RunId);
    }

    [Fact]
    public async Task CrossOriginWriteRequest_Should_BeRejectedWith403()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/config/test");
        req.Headers.Add("Origin", "https://evil.example.com");

        var res = await _client!.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public void Helpers_Should_ValidateOriginsAndMaskSecrets()
    {
        WebUiServer.MaskSecret(null).Should().BeNull();
        WebUiServer.MaskSecret("abc").Should().Be("••••••");
        WebUiServer.MaskSecret("abcdefghijklmnop").Should().Be("ab••••mnop");
        WebUiServer.IsMaskedPlaceholder("ab••••mnop").Should().BeTrue();
        WebUiServer.IsMaskedPlaceholder("plain-token").Should().BeFalse();

        WebUiServer.IsAllowedLocalOrigin("http://localhost:5173", new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 5080)).Should().BeTrue();
        WebUiServer.IsAllowedLocalOrigin("http://127.0.0.1:5080", new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 5080)).Should().BeTrue();
        WebUiServer.IsAllowedLocalOrigin("https://evil.com", new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 5080)).Should().BeFalse();
        WebUiServer.IsAllowedLocalOrigin("not-a-uri", new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 5080)).Should().BeFalse();

        SyncRunManager.ParseMode("upload").Should().Be(SyncMode.Upload);
        SyncRunManager.ParseMode("download").Should().Be(SyncMode.Download);
        SyncRunManager.ParseMode("local").Should().Be(SyncMode.LocalExport);
        var act = () => SyncRunManager.ParseMode("invalid");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ErrorPathsAndPipelineBuilders_Should_BehavePredictably()
    {
        // Unknown run -> 404 on snapshot and SSE
        (await _client.GetAsync("/api/sync/runs/nonexistent")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync("/api/sync/runs/nonexistent/events")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Non-existent workspace directory
        var missingWs = await _client.GetFromJsonAsync<UiWorkspaceFilesResponse>(
            $"/api/workspace/files?path={Uri.EscapeDataString(Path.Combine(_tempDir, "does-not-exist"))}",
            WebUiServer.JsonOptions);
        missingWs!.Exists.Should().BeFalse();
        missingWs.Files.Should().BeEmpty();

        // Validation errors -> 400
        (await _client.PostAsJsonAsync("/api/plan", new UiPlanRequest("LocalExport", "", "DOCS")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.PostAsJsonAsync("/api/sync/execute", new UiExecuteRequest("LocalExport", "", "DOCS")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.PostAsJsonAsync("/api/sync/execute", new UiExecuteRequest("Bogus", _tempDir, "DOCS")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.PostAsJsonAsync("/api/preview/diagram", new UiDiagramPreviewRequest("mermaid", "")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // SPA root serves HTML
        var rootRes = await _client.GetAsync("/");
        rootRes.StatusCode.Should().Be(HttpStatusCode.OK);
        rootRes.Content.Headers.ContentType!.MediaType.Should().Be("text/html");

        // Verify pipeline builders for Upload and Download
        using var scope = _app!.Services.CreateScope();
        SyncRunManager.BuildPipeline(scope.ServiceProvider, SyncMode.Upload).Should().NotBeNull();
        SyncRunManager.BuildPipeline(scope.ServiceProvider, SyncMode.Download).Should().NotBeNull();
    }

    private static async IAsyncEnumerable<ConfluencePage> AsyncPages(params ConfluencePage[] pages)
    {
        foreach (var page in pages)
        {
            yield return page;
        }
        await Task.CompletedTask;
    }
}
