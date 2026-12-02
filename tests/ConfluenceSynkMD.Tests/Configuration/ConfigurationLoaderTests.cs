using ConfluenceSynkMD.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace ConfluenceSynkMD.Tests.Configuration;

public sealed class ConfigurationLoaderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"csmd-cfg-{Guid.NewGuid():N}");

    public ConfigurationLoaderTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ResolveConfigFile_Should_ReturnDefaultInWorkingDir_When_NoFlag()
    {
        var (path, isExplicit) = ConfigurationLoader.ResolveConfigFile(["upload", "--path", "./docs"], _tempDir);

        isExplicit.Should().BeFalse();
        path.Should().Be(Path.Combine(_tempDir, ConfigurationLoader.DefaultConfigFileName));
    }

    [Fact]
    public void ResolveConfigFile_Should_ParseSeparateAndEqualsForms()
    {
        var (p1, e1) = ConfigurationLoader.ResolveConfigFile(["upload", "--config", "custom.json"], _tempDir);
        var (p2, e2) = ConfigurationLoader.ResolveConfigFile(["upload", "--config=alt.json"], _tempDir);

        e1.Should().BeTrue();
        p1.Should().Be("custom.json");
        e2.Should().BeTrue();
        p2.Should().Be("alt.json");
    }

    [Fact]
    public void InsertConfigFileBeforeEnvironment_Should_LoadJsonAndAllowEnvOverride()
    {
        var configPath = Path.Combine(_tempDir, ".confluencesynkmd.json");
        File.WriteAllText(configPath, """
            {
              "Confluence": {
                "BaseUrl": "https://from-file.atlassian.net",
                "UserEmail": "file@example.com"
              }
            }
            """);

        var builder = new ConfigurationBuilder();
        builder.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Confluence:BaseUrl"] = "https://default.atlassian.net"
        });
        builder.AddEnvironmentVariables();

        ConfigurationLoader.InsertConfigFileBeforeEnvironment(builder, configPath, isExplicit: true);
        var config = builder.Build();

        config["Confluence:UserEmail"].Should().Be("file@example.com");
        config["Confluence:BaseUrl"].Should().Be("https://from-file.atlassian.net");
    }

    [Fact]
    public void InsertConfigFileBeforeEnvironment_Should_Throw_When_ExplicitFileMissing()
    {
        var builder = new ConfigurationBuilder();
        var missing = Path.Combine(_tempDir, "does-not-exist.json");

        var act = () => ConfigurationLoader.InsertConfigFileBeforeEnvironment(builder, missing, isExplicit: true);

        act.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void InsertConfigFileBeforeEnvironment_Should_NoOp_When_ImplicitDefaultMissing()
    {
        var builder = new ConfigurationBuilder();
        var missing = Path.Combine(_tempDir, ".confluencesynkmd.json");

        ConfigurationLoader.InsertConfigFileBeforeEnvironment(builder, missing, isExplicit: false);

        builder.Sources.Should().BeEmpty();
    }

    [Fact]
    public void InsertConfigFileBeforeEnvironment_Should_AppendJsonSource_When_NoEnvironmentSourcePresent()
    {
        var configPath = Path.Combine(_tempDir, ".confluencesynkmd.json");
        File.WriteAllText(configPath, """
            {
              "Confluence": {
                "BaseUrl": "https://appended.atlassian.net"
              }
            }
            """);

        var builder = new ConfigurationBuilder();
        builder.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Confluence:BaseUrl"] = "https://initial.atlassian.net"
        });

        ConfigurationLoader.InsertConfigFileBeforeEnvironment(builder, configPath, isExplicit: true);
        var config = builder.Build();

        config["Confluence:BaseUrl"].Should().Be("https://appended.atlassian.net");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
