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

    [Fact]
    public void TranslationBatchContext_CleanupTempFiles_Should_NotThrow_When_FileCannotBeDeleted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"csmd-locked-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tmpFile = Path.Combine(tempDir, "locked.tmp");
        try
        {
            File.WriteAllText(tmpFile, "locked");
            FileStream? lockStream = null;

            if (OperatingSystem.IsWindows())
            {
                lockStream = new FileStream(tmpFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
#pragma warning disable CA1416
                File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            }

            try
            {
                var context = new TranslationBatchContext
                {
                    Options = new SyncOptions(SyncMode.LocalExport, "/tmp", "TEST")
                };
                context.TrackTempFile(tmpFile);

                var act = () => context.CleanupTempFiles();

                act.Should().NotThrow();
                context.TempFilesToCleanup.Should().BeEmpty();
            }
            finally
            {
                lockStream?.Dispose();
                if (!OperatingSystem.IsWindows())
                {
#pragma warning disable CA1416
                    File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AddConfluenceSynkMdCore_InitCommand_Should_WriteConfigFileViaRegisteredDelegate()
    {
        var configOut = Path.Combine(Path.GetTempPath(), $"csmd-init-{Guid.NewGuid():N}.json");
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Confluence:BaseUrl"] = "https://example.atlassian.net",
                    ["Confluence:UserEmail"] = "user@example.com",
                    ["Confluence:ApiToken"] = "secret"
                })
                .Build();

            var services = new ServiceCollection();
            var logger = Substitute.For<ILogger>();
            logger.ForContext(Arg.Any<Type>()).Returns(logger);
            services.AddSingleton(logger);
            services.AddConfluenceSynkMdCore(config);

            var healthCheck = Substitute.For<IConfluenceHealthCheck>();
            healthCheck.CheckAsync(Arg.Any<CancellationToken>())
                .Returns(new HealthCheckResult
                {
                    Status = HealthCheckStatus.Healthy,
                    Message = "OK"
                });
            services.AddSingleton(healthCheck);

            using var provider = services.BuildServiceProvider();
            var initCommand = provider.GetRequiredService<InitCommand>();

            var exitCode = await initCommand.RunAsync(nonInteractive: true, configOut: configOut);

            exitCode.Should().Be(0);
            File.Exists(configOut).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(configOut))
            {
                File.Delete(configOut);
            }
        }
    }
}
