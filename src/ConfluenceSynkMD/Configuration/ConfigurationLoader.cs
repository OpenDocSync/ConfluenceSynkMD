using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;

namespace ConfluenceSynkMD.Configuration;

/// <summary>
/// Resolves optional JSON configuration files (such as <c>.confluencesynkmd.json</c>
/// produced by <c>confluencesynkmd init</c>) and inserts them into the configuration
/// pipeline below environment variables and CLI arguments so precedence stays:
/// <c>CLI &gt; Environment (CONFLUENCE__*) &gt; JSON config file &gt; Defaults</c>.
/// </summary>
public static class ConfigurationLoader
{
    public const string DefaultConfigFileName = ".confluencesynkmd.json";

    /// <summary>
    /// Scans raw CLI args for <c>--config &lt;path&gt;</c> or <c>--config=&lt;path&gt;</c>.
    /// Returns the path and whether it was explicitly requested by the user.
    /// </summary>
    public static (string Path, bool Explicit) ResolveConfigFile(string[] args, string? workingDirectory = null)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--config", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                return (args[i + 1], true);
            }

            if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                var value = arg["--config=".Length..];
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return (value, true);
                }
            }
        }

        var baseDir = workingDirectory ?? Directory.GetCurrentDirectory();
        return (System.IO.Path.Combine(baseDir, DefaultConfigFileName), false);
    }

    /// <summary>
    /// Inserts a JSON configuration file before environment variable sources so
    /// <c>CONFLUENCE__*</c> environment variables always take precedence over file values.
    /// </summary>
    public static void InsertConfigFileBeforeEnvironment(
        IConfigurationBuilder configuration,
        string configPath,
        bool isExplicit)
    {
        if (!isExplicit && !File.Exists(configPath))
        {
            return;
        }

        var fullPath = System.IO.Path.GetFullPath(configPath);
        if (isExplicit && !File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                $"Specified configuration file was not found: '{fullPath}'.", fullPath);
        }

        var directory = System.IO.Path.GetDirectoryName(fullPath)
            ?? Directory.GetCurrentDirectory();
        var fileName = System.IO.Path.GetFileName(fullPath);

        // ExclusionFilters.None is required because PhysicalFileProvider excludes
        // dotfiles (like .confluencesynkmd.json) by default.
        var jsonSource = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
        {
            FileProvider = new PhysicalFileProvider(directory, ExclusionFilters.None),
            Path = fileName,
            Optional = !isExplicit,
            ReloadOnChange = false
        };

        var envIndex = -1;
        for (var i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationSource)
            {
                envIndex = i;
                break;
            }
        }

        if (envIndex >= 0)
        {
            configuration.Sources.Insert(envIndex, jsonSource);
        }
        else
        {
            configuration.Sources.Add(jsonSource);
        }
    }
}
