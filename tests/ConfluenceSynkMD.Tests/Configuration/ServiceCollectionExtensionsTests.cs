using ConfluenceSynkMD.Commands;
using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.ETL.Extract;
using ConfluenceSynkMD.ETL.Load;
using ConfluenceSynkMD.ETL.Transform;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Serilog;

namespace ConfluenceSynkMD.Tests.Configuration;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddConfluenceSynkMdCore_Should_ResolveFullServiceGraph()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Confluence:BaseUrl"] = "https://example.atlassian.net",
                ["Confluence:UserEmail"] = "user@example.com",
                ["Confluence:ApiToken"] = "secret",
                ["Confluence:KrokiUrl"] = "http://kroki:8000"
            })
            .Build();

        var services = new ServiceCollection();
        var logger = Substitute.For<ILogger>();
        logger.ForContext(Arg.Any<Type>()).Returns(logger);
        services.AddSingleton(logger);
        services.AddConfluenceSynkMdCore(config);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IConfluenceApiClient>().Should().NotBeNull();
        provider.GetRequiredService<IConfluenceHealthCheck>().Should().NotBeNull();
        provider.GetRequiredService<IKrokiDiagramRenderer>().IsConfigured.Should().BeTrue();
        provider.GetRequiredService<DoctorCommand>().Should().NotBeNull();
        provider.GetRequiredService<InitCommand>().Should().NotBeNull();
        provider.GetRequiredService<PipelineRunner>().Should().NotBeNull();
        provider.GetRequiredService<MarkdownIngestionStep>().Should().NotBeNull();
        provider.GetRequiredService<ConfluenceIngestionStep>().Should().NotBeNull();
        provider.GetRequiredService<ConfluenceXhtmlTransformStep>().Should().NotBeNull();
        provider.GetRequiredService<MarkdownTransformStep>().Should().NotBeNull();
        provider.GetRequiredService<ConfluenceLoadStep>().Should().NotBeNull();
        provider.GetRequiredService<WriteBackStep>().Should().NotBeNull();
        provider.GetRequiredService<FileSystemLoadStep>().Should().NotBeNull();
        provider.GetRequiredService<LocalOnlyLoadStep>().Should().NotBeNull();
    }

    [Fact]
    public void TranslationBatchContext_Should_TrackAndCleanupTempFiles()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"csmd-tmp-{Guid.NewGuid():N}.png");
        File.WriteAllText(tmpFile, "temp");

        var context = new TranslationBatchContext
        {
            Options = new SyncOptions(SyncMode.LocalExport, "/tmp", "TEST")
        };
        context.TrackTempFile(tmpFile);
        context.TrackTempFile(" ");

        context.TempFilesToCleanup.Should().ContainSingle().Which.Should().Be(tmpFile);

        context.CleanupTempFiles();

        File.Exists(tmpFile).Should().BeFalse();
        context.TempFilesToCleanup.Should().BeEmpty();
    }
}
