using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.ETL.Extract;
using ConfluenceSynkMD.ETL.Load;
using ConfluenceSynkMD.ETL.Transform;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using ConfluenceSynkMD.Web;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Serilog;
using SkiaSharp;

namespace ConfluenceSynkMD.Tests.Integration;

/// <summary>
/// Full end-to-end integration &amp; performance tests exercising real HTTP calls,
/// real native Mermaid/LaTeX rendering, SkiaSharp image optimization, ETL pipelines,
/// and the embedded Web UI against <see cref="MockConfluenceServer"/>.
/// </summary>
public sealed class EndToEndConfluenceSyncTests : IAsyncLifetime
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"csmd-e2e-{Guid.NewGuid():N}");
    private MockConfluenceServer _confluence = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempRoot);
        _confluence = await MockConfluenceServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_confluence is not null)
        {
            await _confluence.DisposeAsync();
        }
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task FullRoundTrip_Upload_SkipUpdate_ModifyUpdate_Download_Should_SucceedWithZeroRedundantCalls()
    {
        var uploadDir = Path.Combine(_tempRoot, "docs");
        var guidesDir = Path.Combine(uploadDir, "guides");
        Directory.CreateDirectory(guidesDir);

        // Create a real local PNG (oversized to test SkiaSharp resize + small icon to test SKCodec fast-path)
        CreateSamplePng(Path.Combine(uploadDir, "hero.png"), 1600, 800);
        CreateSamplePng(Path.Combine(guidesDir, "icon.png"), 200, 100);

        await File.WriteAllTextAsync(Path.Combine(uploadDir, "index.md"), """
            ---
            title: Project Overview
            tags:
              - architecture
              - docs
            ---
            # Project Overview

            Welcome! See [Architecture](architecture.md) and [Setup](guides/setup.md).

            ![Hero](hero.png)
            """);

        await File.WriteAllTextAsync(Path.Combine(uploadDir, "architecture.md"), """
            ---
            title: Architecture
            layout:
              image_alignment: center
              image_max_width: 900
            ---
            # Architecture

            ```mermaid
            graph LR
              Markdown --> Confluence
            ```

            ```latex
            \frac{a + b}{c}
            ```
            """);

        await File.WriteAllTextAsync(Path.Combine(guidesDir, "index.md"), """
            # Guides

            Collection of user guides.
            """);

        await File.WriteAllTextAsync(Path.Combine(guidesDir, "setup.md"), """
            # Setup Guide

            Step 1: install .NET 11.

            ![Icon](icon.png)
            """);

        using var sp = BuildServiceProvider(_confluence.BaseUrl, _confluence.ExpectedEmail, _confluence.ExpectedApiToken);

        // 1. Health check (valid credentials -> Healthy)
        var health = await sp.GetRequiredService<IConfluenceHealthCheck>().CheckAsync();
        health.Status.Should().Be(HealthCheckStatus.Healthy);

        // 2. First Upload (creates all 4 pages + attachments + labels + write-back)
        var uploadCtx = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.Upload, uploadDir, "DOCS", SkipUpdate: true),
            ConverterOptions = new ConverterOptions { RenderMermaid = true, RenderLatex = true }
        };
        var uploadResult = await RunUploadAsync(sp, uploadCtx);
        uploadResult.Status.Should().Be(PipelineResultStatus.Success);
        uploadCtx.Plan!.CreateCount.Should().Be(4);
        uploadCtx.TempFilesToCleanup.Should().BeEmpty("PipelineRunner must clean up all temp files");

        // Verify write-back persisted confluence-page-id into source markdown
        var indexAfterWriteBack = await File.ReadAllTextAsync(Path.Combine(uploadDir, "index.md"));
        indexAfterWriteBack.Should().Contain("<!-- confluence-page-id:");

        // Verify Mermaid + LaTeX attachments were uploaded to Architecture page
        var archPage = _confluence.GetAllPagesSnapshot().Single(p => p.Title == "Architecture");
        var archAttachments = _confluence.GetPageAttachmentsSnapshot(archPage.Id);
        archAttachments.Should().HaveCount(2);
        archAttachments.Select(a => a.Title).Should().Contain(t => t.StartsWith("mermaid-", StringComparison.Ordinal));
        archAttachments.Select(a => a.Title).Should().Contain(t => t.StartsWith("latex-", StringComparison.Ordinal));

        var overviewPage = _confluence.GetAllPagesSnapshot().Single(p => p.Title == "Project Overview");
        _confluence.GetPageLabelsSnapshot(overviewPage.Id).Should().Contain(["architecture", "docs"]);

        // 3. Incremental 2nd Upload with --skip-update -> ZERO page updates, ZERO attachment re-uploads, ZERO label calls!
        _confluence.ResetRequestCounts();
        var indexMtimeBefore = File.GetLastWriteTimeUtc(Path.Combine(uploadDir, "index.md"));

        var skipCtx = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.Upload, uploadDir, "DOCS", SkipUpdate: true),
            ConverterOptions = new ConverterOptions { RenderMermaid = true, RenderLatex = true }
        };
        var skipResult = await RunUploadAsync(sp, skipCtx);
        skipResult.Status.Should().Be(PipelineResultStatus.Success);
        skipCtx.Plan!.UnchangedCount.Should().Be(4);
        _confluence.GetRequestCount("PUT /pages/{id}").Should().Be(0);
        _confluence.GetRequestCount("POST /pages").Should().Be(0);
        _confluence.GetRequestCount("POST /attachments").Should().Be(0);
        _confluence.GetRequestCount("POST /attachments/update").Should().Be(0);
        _confluence.GetRequestCount("GET /labels").Should().Be(0);
        File.GetLastWriteTimeUtc(Path.Combine(uploadDir, "index.md")).Should().Be(indexMtimeBefore);

        // 4. Modify 1 doc -> Dry-Run computes exact diff without mutating Confluence or creating temp files
        await File.AppendAllTextAsync(Path.Combine(uploadDir, "architecture.md"), "\n## Performance\n\nRuns natively on .NET 11.\n");
        _confluence.ResetRequestCounts();

        var dryRunCtx = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.Upload, uploadDir, "DOCS", SkipUpdate: true, DryRun: true),
            ConverterOptions = new ConverterOptions { RenderMermaid = true, RenderLatex = true }
        };
        var dryRunResult = await RunUploadAsync(sp, dryRunCtx);
        dryRunResult.Status.Should().Be(PipelineResultStatus.Success);
        dryRunCtx.Plan!.UpdateCount.Should().Be(1);
        dryRunCtx.Plan.UnchangedCount.Should().Be(3);
        dryRunCtx.Plan.Items.Single(i => i.Title == "Architecture").AddedLines.Should().BeGreaterThan(0);
        _confluence.GetRequestCount("PUT /pages/{id}").Should().Be(0);

        // 5. Real Update -> ONLY Architecture bumped from v1 -> v2
        var updateCtx = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.Upload, uploadDir, "DOCS", SkipUpdate: true),
            ConverterOptions = new ConverterOptions { RenderMermaid = true, RenderLatex = true }
        };
        var updateResult = await RunUploadAsync(sp, updateCtx);
        updateResult.Status.Should().Be(PipelineResultStatus.Success);
        _confluence.GetRequestCount("PUT /pages/{id}").Should().Be(1);
        _confluence.GetAllPagesSnapshot().Single(p => p.Id == archPage.Id).Version.Should().Be(2);

        // 6. Download Round-Trip into fresh directory & verify zero duplicate subtree/page GET calls!
        var downloadDir = Path.Combine(_tempRoot, "downloaded");
        _confluence.ResetRequestCounts();

        var downloadCtx = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.Download, downloadDir, "DOCS", ConfluenceParentId: overviewPage.Id)
        };
        var downloadResult = await RunDownloadAsync(sp, downloadCtx);
        downloadResult.Status.Should().Be(PipelineResultStatus.Success);

        // Verify reconstructed files & downloaded attachments
        File.Exists(Path.Combine(downloadDir, "index.md")).Should().BeTrue();
        File.Exists(Path.Combine(downloadDir, "architecture.md")).Should().BeTrue();
        File.Exists(Path.Combine(downloadDir, "guides", "setup.md")).Should().BeTrue();
        File.Exists(Path.Combine(downloadDir, "img", "hero.png")).Should().BeTrue();

        var downloadedArch = await File.ReadAllTextAsync(Path.Combine(downloadDir, "architecture.md"));
        downloadedArch.Should().Contain("```mermaid");
        downloadedArch.Should().Contain("Runs natively on .NET 11.");

        // Verify eliminated duplicate API calls:
        // Each child page's children list was queried ONCE (never twice!), and child pages
        // with Storage body returned by GetChildPagesAsync didn't trigger redundant GetPageByIdAsync!
        _confluence.GetRequestCount($"GET /pages/{overviewPage.Id}/children").Should().Be(1);
        _confluence.GetRequestCount("GET /pages/{id}").Should().Be(1, "only root parentId needs GetPageByIdAsync");
    }

    [Fact]
    public async Task WebUi_EndToEnd_AgainstMockConfluence_Should_PlanAndExecuteSelectiveUpload()
    {
        var docsDir = Path.Combine(_tempRoot, "web-docs");
        Directory.CreateDirectory(docsDir);
        await File.WriteAllTextAsync(Path.Combine(docsDir, "alpha.md"), "# Alpha\n\nFirst page.");
        await File.WriteAllTextAsync(Path.Combine(docsDir, "beta.md"), "# Beta\n\nSecond page.");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Confluence:BaseUrl"] = _confluence.BaseUrl,
                ["Confluence:AuthMode"] = "Basic",
                ["Confluence:UserEmail"] = _confluence.ExpectedEmail,
                ["Confluence:ApiToken"] = _confluence.ExpectedApiToken
            })
            .Build();

        var logger = Substitute.For<ILogger>();
        logger.ForContext(Arg.Any<Type>()).Returns(logger);

        await using var webApp = WebUiServer.BuildApp(
            new WebUiLaunchOptions(
                Host: "127.0.0.1",
                Port: 0,
                WorkspacePath: docsDir,
                ConfigPath: Path.Combine(_tempRoot, ".confluencesynkmd.json"),
                ImageProfile: "standard"),
            config,
            logger);

        await webApp.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(webApp.Urls.First()) };

        // 1. Test connection against real MockConfluenceServer
        var testRes = await client.PostAsync("/api/config/test", null);
        testRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var health = await testRes.Content.ReadFromJsonAsync<UiHealthTestResponse>(WebUiServer.JsonOptions);
        health!.Ok.Should().BeTrue();

        // 2. Browse spaces & page tree
        var spaces = await client.GetFromJsonAsync<List<UiSpaceDto>>("/api/confluence/spaces", WebUiServer.JsonOptions);
        spaces.Should().ContainSingle(s => s.Key == "DOCS");

        var tree = await client.GetFromJsonAsync<UiSpaceTreeResponse>("/api/confluence/spaces/DOCS/tree", WebUiServer.JsonOptions);
        tree!.Pages.Should().NotBeEmpty();

        // 3. Plan Upload via Web UI API
        var planRes = await client.PostAsJsonAsync("/api/plan", new UiPlanRequest(
            Mode: "Upload",
            Path: docsDir,
            SpaceKey: "DOCS"));
        var planBody = await planRes.Content.ReadFromJsonAsync<UiPlanResponse>(WebUiServer.JsonOptions);
        planBody!.Success.Should().BeTrue();
        planBody.Plan!.CreateCount.Should().Be(2);

        // 4. Execute selective upload for Alpha only & consume SSE
        var alphaItem = planBody.Plan.Items.Single(i => i.Title == "Alpha");
        var execRes = await client.PostAsJsonAsync("/api/sync/execute", new UiExecuteRequest(
            Mode: "Upload",
            Path: docsDir,
            SpaceKey: "DOCS",
            SelectedSourcePaths: [alphaItem.SourcePath]));
        execRes.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var started = await execRes.Content.ReadFromJsonAsync<UiStartRunResponse>(WebUiServer.JsonOptions);

        using var sseRes = await client.GetAsync($"/api/sync/runs/{started!.RunId}/events", HttpCompletionOption.ResponseHeadersRead);
        var sseText = await sseRes.Content.ReadAsStringAsync();
        sseText.Should().Contain("event: completed");

        var pages = _confluence.GetAllPagesSnapshot();
        pages.Should().Contain(p => p.Title == "Alpha");
        pages.Should().NotContain(p => p.Title == "Beta");
    }

    [Fact]
    public async Task Performance_ParallelTransformAndDeduplication_Should_Process30DocsRapidly()
    {
        var batchDir = Path.Combine(_tempRoot, "perf-batch");
        Directory.CreateDirectory(batchDir);

        // 30 documents sharing identical Mermaid & LaTeX diagrams — content-hash dedup must render each ONCE!
        for (var i = 1; i <= 30; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(batchDir, $"doc-{i:D2}.md"), $"""
                # Perf Document {i}

                Shared diagram across all 30 pages:

                ```mermaid
                graph TD
                  A[Input] --> B[Transform] --> C[Output]
                ```

                ```latex
                E = mc^2
                ```
                """);
        }

        var mermaidSpy = Substitute.For<IMermaidRenderer>();
        var fakePng = MermaidRenderer.RenderNativeToPng("graph TD\n  A --> B");
        mermaidSpy.RenderToPngAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((fakePng, "mermaid-shared.png"));

        var latexSpy = Substitute.For<ILatexRenderer>();
        var fakeLatexPng = LatexRenderer.RenderNativeToPng("E = mc^2");
        latexSpy.RenderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((fakeLatexPng, "png"));

        using var sp = BuildServiceProvider(
            _confluence.BaseUrl, _confluence.ExpectedEmail, _confluence.ExpectedApiToken,
            services =>
            {
                services.AddSingleton(mermaidSpy);
                services.AddSingleton(latexSpy);
            });

        var sw = Stopwatch.StartNew();
        var ctx = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.Upload, batchDir, "DOCS", NoWriteBack: true),
            ConverterOptions = new ConverterOptions { RenderMermaid = true, RenderLatex = true }
        };
        var result = await RunUploadAsync(sp, ctx);
        sw.Stop();

        result.Status.Should().Be(PipelineResultStatus.Success);
        ctx.TransformedDocuments.Should().HaveCount(30);
        ctx.Plan!.CreateCount.Should().Be(30);

        // Deduplication check: identical Mermaid & LaTeX blocks rendered exactly ONCE across 30 docs!
        await mermaidSpy.Received(1).RenderToPngAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await latexSpy.Received(1).RenderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ValidatorAndMimeHelpers_Should_AllowLoopbackHttpAndFixSvgMime()
    {
        var loopback = new ConfluenceSettings
        {
            BaseUrl = "http://127.0.0.1:8080",
            AuthMode = "Basic",
            UserEmail = "dev@local",
            ApiToken = "tok"
        };
        var actLoopback = () => ConfluenceSettingsValidator.ValidateOrThrow(loopback);
        actLoopback.Should().NotThrow();

        var remoteHttp = new ConfluenceSettings
        {
            BaseUrl = "http://example.atlassian.net",
            AuthMode = "Basic",
            UserEmail = "dev@local",
            ApiToken = "tok"
        };
        var actRemote = () => ConfluenceSettingsValidator.ValidateOrThrow(remoteHttp);
        actRemote.Should().Throw<InvalidOperationException>();

        ConfluenceXhtmlTransformStep.ResolveDiagramMimeType("svg").Should().Be("image/svg+xml");
        ConfluenceXhtmlTransformStep.ResolveDiagramMimeType("png").Should().Be("image/png");
        ConfluenceXhtmlTransformStep.ResolveDiagramMimeType("jpg").Should().Be("image/jpeg");
        ConfluenceXhtmlTransformStep.ResolveDiagramMimeType("webp").Should().Be("image/webp");
    }

    private static ServiceProvider BuildServiceProvider(
        string baseUrl, string email, string token,
        Action<IServiceCollection>? overrides = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Confluence:BaseUrl"] = baseUrl,
                ["Confluence:AuthMode"] = "Basic",
                ["Confluence:UserEmail"] = email,
                ["Confluence:ApiToken"] = token,
                ["Confluence:OptimizeImages"] = "true",
                ["Confluence:MaxImageWidth"] = "1200"
            })
            .Build();

        var services = new ServiceCollection();
        var logger = Substitute.For<ILogger>();
        logger.ForContext(Arg.Any<Type>()).Returns(logger);
        services.AddSingleton(logger);
        services.AddConfluenceSynkMdCore(config);
        overrides?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static Task<PipelineResult> RunUploadAsync(IServiceProvider sp, TranslationBatchContext ctx)
    {
        var runner = sp.GetRequiredService<PipelineRunner>();
        var pipeline = new ETLPipelineBuilder()
            .AddExtractor(sp.GetRequiredService<MarkdownIngestionStep>())
            .AddTransformer(sp.GetRequiredService<ConfluenceXhtmlTransformStep>())
            .AddLoader(sp.GetRequiredService<ConfluenceLoadStep>())
            .AddLoader(sp.GetRequiredService<WriteBackStep>());
        return pipeline.ExecuteAsync(ctx, runner);
    }

    private static Task<PipelineResult> RunDownloadAsync(IServiceProvider sp, TranslationBatchContext ctx)
    {
        var runner = sp.GetRequiredService<PipelineRunner>();
        var pipeline = new ETLPipelineBuilder()
            .AddExtractor(sp.GetRequiredService<ConfluenceIngestionStep>())
            .AddTransformer(sp.GetRequiredService<MarkdownTransformStep>())
            .AddLoader(sp.GetRequiredService<FileSystemLoadStep>());
        return pipeline.ExecuteAsync(ctx, runner);
    }

    private static void CreateSamplePng(string path, int width, int height)
    {
        using var bmp = new SKBitmap(width, height);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }
}
