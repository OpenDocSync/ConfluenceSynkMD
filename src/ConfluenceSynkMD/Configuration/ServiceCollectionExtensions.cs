using ConfluenceSynkMD.Commands;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.ETL.Extract;
using ConfluenceSynkMD.ETL.Load;
using ConfluenceSynkMD.ETL.Transform;
using ConfluenceSynkMD.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog;

namespace ConfluenceSynkMD.Configuration;

/// <summary>
/// Central dependency injection wiring for ConfluenceSynkMD core services,
/// ETL pipeline steps, HTTP clients, and CLI commands.
/// Extracted from <c>Program.cs</c> so future hosts (such as an embedded Web UI)
/// can reuse the exact same service graph.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddConfluenceSynkMdCore(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Configuration: bind Confluence settings from JSON config + env vars (CONFLUENCE__*)
        services.Configure<ConfluenceSettings>(
            configuration.GetSection(ConfluenceSettings.SectionName));

        // HTTP Resilience handler (429 / 5xx exponential backoff + Retry-After)
        services.AddTransient<ConfluenceRetryHandler>();

        // Confluence API client (typed HttpClient with retry handler)
        services.AddHttpClient<IConfluenceApiClient, ConfluenceApiClient>()
            .AddHttpMessageHandler<ConfluenceRetryHandler>();

        // Confluence health check (separate typed HttpClient; consumed by `doctor` and `init`)
        services.AddHttpClient<IConfluenceHealthCheck, ConfluenceHealthCheck>();

        // Optional remote Kroki diagram renderer (used when CONFLUENCE__KROKIURL / --kroki-url is set)
        services.AddHttpClient<IKrokiDiagramRenderer, KrokiDiagramRenderer>();

        // Commands
        services.AddTransient<DoctorCommand>(sp => new DoctorCommand(
            sp.GetRequiredService<IMermaidRenderer>(),
            sp.GetRequiredService<DrawioRenderer>(),
            sp.GetRequiredService<PlantUmlRenderer>(),
            sp.GetRequiredService<ILatexRenderer>(),
            sp.GetRequiredService<IConfluenceHealthCheck>(),
            Console.Out,
            sp.GetRequiredService<ILogger>(),
            sp.GetRequiredService<IKrokiDiagramRenderer>()));

        services.AddTransient<InitCommand>(sp => new InitCommand(
            sp.GetRequiredService<IOptions<ConfluenceSettings>>(),
            sp.GetRequiredService<IConfluenceHealthCheck>(),
            Console.In,
            Console.Out,
            Console.Error,
            Console.IsInputRedirected,
            (path, contents) => File.WriteAllTextAsync(path, contents),
            sp.GetRequiredService<ILogger>()));

        // Shared services
        services.AddSingleton<FrontmatterParser>();
        services.AddSingleton<HierarchyResolver>();
        services.AddSingleton<MermaidRenderer>();
        services.AddSingleton<IMermaidRenderer>(sp => sp.GetRequiredService<MermaidRenderer>());
        services.AddSingleton<ImageOptimizer>();
        services.AddSingleton<IImageOptimizer>(sp => sp.GetRequiredService<ImageOptimizer>());

        // Local diagram renderers
        services.AddSingleton<DrawioRenderer>();
        services.AddSingleton<PlantUmlRenderer>();
        services.AddSingleton<ILatexRenderer, LatexRenderer>();

        // ETL Core
        services.AddSingleton<PipelineRunner>();

        // ETL Extract steps
        services.AddTransient<MarkdownIngestionStep>();
        services.AddTransient<ConfluenceIngestionStep>();

        // ETL Transform steps
        services.AddTransient<ConfluenceXhtmlTransformStep>(sp => new ConfluenceXhtmlTransformStep(
            sp.GetRequiredService<IMermaidRenderer>(),
            sp.GetRequiredService<DrawioRenderer>(),
            sp.GetRequiredService<PlantUmlRenderer>(),
            sp.GetRequiredService<ILatexRenderer>(),
            sp.GetRequiredService<IImageOptimizer>(),
            sp.GetRequiredService<ILogger>(),
            sp.GetRequiredService<IKrokiDiagramRenderer>()));
        services.AddTransient<MarkdownTransformStep>();

        // ETL Load steps
        services.AddTransient<ConfluenceLoadStep>();
        services.AddTransient<WriteBackStep>();
        services.AddTransient<FileSystemLoadStep>();
        services.AddTransient<LocalOnlyLoadStep>();

        return services;
    }
}
