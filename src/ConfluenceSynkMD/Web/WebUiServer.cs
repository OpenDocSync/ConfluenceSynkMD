using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConfluenceSynkMD.Commands;
using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;

namespace ConfluenceSynkMD.Web;

/// <summary>
/// Options controlling the embedded <c>confluencesynkmd ui</c> ASP.NET Core server.
/// </summary>
public sealed record WebUiLaunchOptions(
    string Host = "127.0.0.1",
    int Port = 5080,
    string WorkspacePath = ".",
    string ConfigPath = ".confluencesynkmd.json",
    bool OpenBrowser = false,
    string? ImageProfile = null);

/// <summary>
/// Hosts the embedded ConfluenceSynkMD Web UI and Minimal API on ASP.NET Core 11.
/// Serves pre-built SPA static assets from <c>wwwroot/</c> (zero Node.js at runtime)
/// and exposes plan/diff/preview/sync endpoints over localhost JSON + SSE.
/// </summary>
public static class WebUiServer
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    public static WebApplication BuildApp(
        WebUiLaunchOptions launchOptions,
        IConfiguration configuration,
        Serilog.ILogger logger,
        Action<IServiceCollection>? configureOverrides = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddConfiguration(configuration);
        builder.WebHost.UseUrls($"http://{launchOptions.Host}:{launchOptions.Port}");

        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });

        builder.Services.AddSingleton(logger);
        builder.Services.AddSingleton(launchOptions);
        builder.Services.AddConfluenceSynkMdCore(builder.Configuration);
        builder.Services.AddSingleton<SyncRunManager>();

        configureOverrides?.Invoke(builder.Services);

        var app = builder.Build();
        ConfigurePipeline(app, launchOptions);
        return app;
    }

    public static void ConfigurePipeline(WebApplication app, WebUiLaunchOptions launchOptions)
    {
        // Reject cross-site mutating requests (DNS-rebinding / CSRF protection for local server)
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsPut(ctx.Request.Method) || HttpMethods.IsDelete(ctx.Request.Method))
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                if (!string.IsNullOrEmpty(origin) && !IsAllowedLocalOrigin(origin, ctx.Request.Host))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Cross-origin write request rejected." });
                    return;
                }
            }
            await next();
        });

        MapConfluenceSynkMdApi(app, launchOptions);

        // Serve embedded SPA bundle from wwwroot next to the binary
        var wwwroot = ResolveWwwRoot();
        if (wwwroot is not null)
        {
            var provider = new PhysicalFileProvider(wwwroot);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });

            app.MapFallback(async ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                var indexFile = Path.Combine(wwwroot, "index.html");
                if (File.Exists(indexFile))
                {
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    await ctx.Response.SendFileAsync(indexFile);
                    return;
                }

                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            });
        }
        else
        {
            app.MapGet("/", () => Results.Content(
                "<!doctype html><html><body style='font-family:system-ui;padding:2rem;background:#0f172a;color:#e2e8f0'>" +
                "<h1>ConfluenceSynkMD API Ready</h1>" +
                "<p>Frontend bundle (<code>wwwroot/index.html</code>) not built yet. Run <code>npm run build</code> in <code>src/ConfluenceSynkMD.Web.Client</code>.</p>" +
                "<p>API status: <a style='color:#38bdf8' href='/api/status'>/api/status</a></p></body></html>",
                "text/html; charset=utf-8"));
        }
    }

    public static void MapConfluenceSynkMdApi(WebApplication app, WebUiLaunchOptions launchOptions)
    {
        var api = app.MapGroup("/api");

        // 1. Runtime status + live Doctor report
        api.MapGet("/status", async (
            bool? renderersOnly,
            DoctorCommand doctor,
            IKrokiDiagramRenderer kroki,
            CancellationToken ct) =>
        {
            var report = await doctor.RunReportAsync(renderersOnly ?? false, profile: launchOptions.ImageProfile, ct);
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.2.0";
            return Results.Ok(new UiStatusResponse(
                Version: version,
                Runtime: RuntimeInformation.FrameworkDescription,
                Profile: report.Profile,
                WorkspacePath: Path.GetFullPath(launchOptions.WorkspacePath),
                ConfigPath: Path.GetFullPath(launchOptions.ConfigPath),
                KrokiConfigured: kroki.IsConfigured,
                KrokiUrl: kroki.EndpointUrl,
                Doctor: report));
        });

        // 2. Configuration read (secrets always masked!)
        api.MapGet("/config", (IOptions<ConfluenceSettings> settingsOpt) =>
        {
            var s = settingsOpt.Value;
            return Results.Ok(ToConfigResponse(launchOptions.ConfigPath, s));
        });

        // 3. Configuration update + optional save to .confluencesynkmd.json
        api.MapPut("/config", async (
            UiConfigUpdateRequest req,
            IOptions<ConfluenceSettings> settingsOpt,
            CancellationToken ct) =>
        {
            var s = settingsOpt.Value;
            if (req.BaseUrl is not null) s.BaseUrl = req.BaseUrl.Trim();
            if (req.ApiPath is not null) s.ApiPath = req.ApiPath.Trim();
            if (!string.IsNullOrWhiteSpace(req.ApiVersion)) s.ApiVersion = req.ApiVersion.Trim();
            if (!string.IsNullOrWhiteSpace(req.AuthMode)) s.AuthMode = req.AuthMode.Trim();
            if (req.UserEmail is not null) s.UserEmail = req.UserEmail.Trim();
            if (!string.IsNullOrWhiteSpace(req.ApiToken) && !IsMaskedPlaceholder(req.ApiToken))
                s.ApiToken = req.ApiToken.Trim();
            if (!string.IsNullOrWhiteSpace(req.BearerToken) && !IsMaskedPlaceholder(req.BearerToken))
                s.BearerToken = req.BearerToken.Trim();
            if (req.KrokiUrl is not null)
                s.KrokiUrl = string.IsNullOrWhiteSpace(req.KrokiUrl) ? null : req.KrokiUrl.Trim();
            if (req.OptimizeImages.HasValue) s.OptimizeImages = req.OptimizeImages.Value;
            if (req.MaxImageWidth is > 0) s.MaxImageWidth = req.MaxImageWidth.Value;

            if (req.SaveToDisk)
            {
                var configPath = Path.GetFullPath(launchOptions.ConfigPath);
                var payload = new Dictionary<string, object?>
                {
                    ["Confluence"] = new Dictionary<string, object?>
                    {
                        ["BaseUrl"] = s.BaseUrl,
                        ["ApiPath"] = s.ApiPath,
                        ["ApiVersion"] = s.ApiVersion,
                        ["AuthMode"] = s.AuthMode,
                        ["UserEmail"] = s.UserEmail,
                        ["ApiToken"] = s.ApiToken,
                        ["BearerToken"] = s.BearerToken,
                        ["KrokiUrl"] = s.KrokiUrl,
                        ["OptimizeImages"] = s.OptimizeImages,
                        ["MaxImageWidth"] = s.MaxImageWidth
                    }
                };
                var dir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(payload, IndentedJsonOptions);
                await File.WriteAllTextAsync(configPath, json, ct);
            }

            return Results.Ok(ToConfigResponse(launchOptions.ConfigPath, s));
        });

        // 4. Test Confluence connection
        api.MapPost("/config/test", async (IConfluenceHealthCheck healthCheck, CancellationToken ct) =>
        {
            var result = await healthCheck.CheckAsync(ct);
            return Results.Ok(new UiHealthTestResponse(
                Status: result.Status.ToString(),
                Ok: result.Status == HealthCheckStatus.Healthy,
                Message: result.Message,
                Detail: result.Detail));
        });

        // 5. Local workspace Markdown scanner
        api.MapGet("/workspace/files", (string? path) =>
        {
            var target = string.IsNullOrWhiteSpace(path)
                ? Path.GetFullPath(launchOptions.WorkspacePath)
                : Path.GetFullPath(path);

            if (!Directory.Exists(target))
            {
                return Results.Ok(new UiWorkspaceFilesResponse(target, false, Array.Empty<UiWorkspaceFileDto>()));
            }

            var files = Directory.EnumerateFiles(target, "*.md", SearchOption.AllDirectories)
                .Where(f => !IsIgnoredPath(target, f))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(500)
                .Select(f =>
                {
                    var fi = new FileInfo(f);
                    return new UiWorkspaceFileDto(
                        Path.GetRelativePath(target, f).Replace('\\', '/'),
                        fi.Length,
                        fi.LastWriteTimeUtc);
                })
                .ToList();

            return Results.Ok(new UiWorkspaceFilesResponse(target, true, files));
        });

        // 6. List Confluence spaces
        api.MapGet("/confluence/spaces", async (IConfluenceApiClient apiClient, CancellationToken ct) =>
        {
            try
            {
                var spaces = await apiClient.GetSpacesAsync(ct);
                var dtos = spaces.Select(s => new UiSpaceDto(s.Id, s.Key, s.Name, s.HomepageId)).ToList();
                return Results.Ok(dtos);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // 7. Load Confluence page tree for a space
        api.MapGet("/confluence/spaces/{spaceKey}/tree", async (
            string spaceKey,
            IConfluenceApiClient apiClient,
            CancellationToken ct) =>
        {
            try
            {
                var space = await apiClient.GetSpaceByKeyAsync(spaceKey, ct);
                var pages = new List<UiPageNodeDto>();
                await foreach (var page in apiClient.GetPagesInSpaceAsync(space.Id, ct))
                {
                    pages.Add(new UiPageNodeDto(page.Id, page.Title, page.ParentId, page.Version?.Number));
                    if (pages.Count >= 500) break;
                }

                return Results.Ok(new UiSpaceTreeResponse(
                    new UiSpaceDto(space.Id, space.Key, space.Name, space.HomepageId),
                    pages));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // 8. Compute SyncPlan + Diffs (Dry-Run) for Upload, Download, or LocalExport
        api.MapPost("/plan", async (
            UiPlanRequest req,
            IServiceProvider sp,
            CancellationToken ct) =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var mode = SyncRunManager.ParseMode(req.Mode);
                if (string.IsNullOrWhiteSpace(req.Path))
                {
                    return Results.BadRequest(new UiPlanResponse(false, "Workspace path is required.", null, 0));
                }

                var spaceKey = string.IsNullOrWhiteSpace(req.SpaceKey) ? "LOCAL" : SanitizeSingleLine(req.SpaceKey);
                var options = new SyncOptions(
                    Mode: mode,
                    Path: SanitizeSingleLine(req.Path),
                    ConfluenceSpaceKey: spaceKey,
                    ConfluenceParentId: string.IsNullOrWhiteSpace(req.ParentId) ? null : SanitizeSingleLine(req.ParentId),
                    RootPage: string.IsNullOrWhiteSpace(req.RootPage) ? null : SanitizeSingleLine(req.RootPage),
                    KeepHierarchy: req.KeepHierarchy,
                    SkipUpdate: req.SkipUpdate,
                    LocalOnly: mode == SyncMode.LocalExport,
                    NoWriteBack: req.NoWriteBack,
                    DryRun: true);

                var converterOptions = new ConverterOptions
                {
                    RenderMermaid = req.RenderMermaid,
                    RenderLatex = req.RenderLatex,
                    RenderDrawio = req.RenderDrawio,
                    RenderPlantuml = req.RenderPlantuml,
                    TitlePrefix = string.IsNullOrWhiteSpace(req.TitlePrefix) ? null : req.TitlePrefix
                };

                var context = new TranslationBatchContext
                {
                    Options = options,
                    ConverterOptions = converterOptions
                };

                var runner = sp.GetRequiredService<PipelineRunner>();
                var pipeline = SyncRunManager.BuildPipeline(sp, mode);
                var result = await pipeline.ExecuteAsync(context, runner, ct);
                sw.Stop();

                if (!result.CanContinue)
                {
                    return Results.Ok(new UiPlanResponse(false, result.Message, context.Plan, sw.ElapsedMilliseconds));
                }

                return Results.Ok(new UiPlanResponse(true, null, context.Plan, sw.ElapsedMilliseconds));
            }
            catch (Exception ex)
            {
                sw.Stop();
                return Results.Ok(new UiPlanResponse(false, ex.Message, null, sw.ElapsedMilliseconds));
            }
        });

        // 9. Instant native diagram preview (Mermaid -> SVG, LaTeX -> PNG data URI)
        api.MapPost("/preview/diagram", async (
            UiDiagramPreviewRequest req,
            ILatexRenderer latexRenderer,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Source))
            {
                return Results.BadRequest(new { error = "Diagram source is required." });
            }

            try
            {
                var kind = req.Kind?.Trim().ToLowerInvariant();
                if (kind == "mermaid")
                {
                    var svg = MermaidRenderer.RenderNativeToSvg(req.Source);
                    return Results.Ok(new UiDiagramPreviewResponse("mermaid", "image/svg+xml", svg));
                }

                if (kind is "latex" or "math")
                {
                    var (bytes, _) = await latexRenderer.RenderAsync(req.Source, ct);
                    var dataUrl = $"data:image/png;base64,{Convert.ToBase64String(bytes)}";
                    return Results.Ok(new UiDiagramPreviewResponse("latex", "image/png", dataUrl));
                }

                return Results.BadRequest(new { error = $"Unsupported preview diagram kind '{req.Kind}'. Use 'mermaid' or 'latex'." });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // 10. Start asynchronous sync run (supports selective source paths)
        api.MapPost("/sync/execute", (UiExecuteRequest req, SyncRunManager runManager) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.Path))
                {
                    return Results.BadRequest(new { error = "Workspace path is required." });
                }

                var sanitizedReq = req with
                {
                    Path = SanitizeSingleLine(req.Path),
                    SpaceKey = SanitizeSingleLine(req.SpaceKey),
                    ParentId = string.IsNullOrWhiteSpace(req.ParentId) ? null : SanitizeSingleLine(req.ParentId),
                    RootPage = string.IsNullOrWhiteSpace(req.RootPage) ? null : SanitizeSingleLine(req.RootPage)
                };
                var started = runManager.StartRun(sanitizedReq);
                return Results.Accepted($"/api/sync/runs/{started.RunId}", started);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // 11. List recent runs
        api.MapGet("/sync/runs", (SyncRunManager runManager) => Results.Ok(runManager.ListRuns()));

        // 12. Get single run snapshot
        api.MapGet("/sync/runs/{runId}", (string runId, SyncRunManager runManager) =>
        {
            var snapshot = runManager.GetSnapshot(runId);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        });

        // 13. Server-Sent Events (SSE) live stream for a run
        api.MapGet("/sync/runs/{runId}/events", async (
            string runId,
            SyncRunManager runManager,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var subscription = runManager.Subscribe(runId);
            if (subscription is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var (backlog, liveReader, unsubscribe) = subscription.Value;
            httpContext.Response.Headers.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers.Connection = "keep-alive";

            try
            {
                foreach (var evt in backlog)
                {
                    await WriteSseEventAsync(httpContext.Response, evt, ct);
                }

                if (liveReader is not null)
                {
                    await foreach (var evt in liveReader.ReadAllAsync(ct))
                    {
                        await WriteSseEventAsync(httpContext.Response, evt, ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected
            }
            finally
            {
                unsubscribe();
            }
        });
    }

    internal static UiConfigResponse ToConfigResponse(string configPath, ConfluenceSettings s) =>
        new(
            ConfigPath: Path.GetFullPath(configPath),
            BaseUrl: s.BaseUrl,
            ApiPath: s.ApiPath,
            ApiVersion: s.ApiVersion,
            AuthMode: s.AuthMode,
            UserEmail: s.UserEmail ?? string.Empty,
            HasApiToken: !string.IsNullOrWhiteSpace(s.ApiToken),
            ApiTokenMasked: MaskSecret(s.ApiToken),
            HasBearerToken: !string.IsNullOrWhiteSpace(s.BearerToken),
            BearerTokenMasked: MaskSecret(s.BearerToken),
            KrokiUrl: s.KrokiUrl,
            OptimizeImages: s.OptimizeImages,
            MaxImageWidth: s.MaxImageWidth);

    internal static string? MaskSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return null;
        if (secret.Length <= 6) return "••••••";
        return $"{secret[..2]}••••{secret[^4..]}";
    }

    internal static bool IsMaskedPlaceholder(string value) =>
        value.Contains('•', StringComparison.Ordinal);

    internal static string SanitizeSingleLine(string value) =>
        value.Trim()
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

    internal static bool IsAllowedLocalOrigin(string origin, HostString requestHost)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (string.Equals(uri.Host, requestHost.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return uri.Host is "localhost" or "127.0.0.1" or "::1";
    }

    internal static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // Headless / container environment: ignore
        }
    }

    private static string? ResolveWwwRoot()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "ConfluenceSynkMD", "wwwroot")
        };

        return candidates.FirstOrDefault(dir => File.Exists(Path.Combine(dir, "index.html")));
    }

    private static bool IsIgnoredPath(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p =>
            p.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || p.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            || p.Equals(".confluence-export", StringComparison.OrdinalIgnoreCase)
            || p.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || p.Equals("obj", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task WriteSseEventAsync(HttpResponse response, UiRunEvent evt, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(evt, JsonOptions);
        await response.WriteAsync($"event: {evt.Type}\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
