using System.Text;
using ConfluenceSynkMD.Configuration;
using Microsoft.Extensions.Options;
using Serilog;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// Renders diagrams remotely via a Kroki server (e.g. a local <c>yuzutech/kroki</c>
/// Docker sidecar or hosted instance), removing the need for local Chromium,
/// Java, or Electron binaries inside the slim container image.
/// </summary>
public interface IKrokiDiagramRenderer
{
    bool IsConfigured { get; }
    string? EndpointUrl { get; }
    Task<(byte[] ImageBytes, string Format)> RenderAsync(
        string diagramType,
        string source,
        string outputFormat = "png",
        CancellationToken ct = default);
}

public sealed class KrokiDiagramRenderer : IKrokiDiagramRenderer
{
    private readonly HttpClient _http;
    private readonly IOptions<ConfluenceSettings> _settings;
    private readonly ILogger _logger;

    public KrokiDiagramRenderer(
        HttpClient http,
        IOptions<ConfluenceSettings> settings,
        ILogger logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger.ForContext<KrokiDiagramRenderer>();
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.Value.KrokiUrl);

    public string? EndpointUrl => string.IsNullOrWhiteSpace(_settings.Value.KrokiUrl)
        ? null
        : _settings.Value.KrokiUrl.Trim().TrimEnd('/');

    public async Task<(byte[] ImageBytes, string Format)> RenderAsync(
        string diagramType,
        string source,
        string outputFormat = "png",
        CancellationToken ct = default)
    {
        var baseUrl = EndpointUrl
            ?? throw new InvalidOperationException("KrokiUrl is not configured (set CONFLUENCE__KROKIURL or --kroki-url).");

        var normalizedType = NormalizeDiagramType(diagramType);
        var normalizedFormat = outputFormat.Equals("svg", StringComparison.OrdinalIgnoreCase) ? "svg" : "png";
        var url = $"{baseUrl}/{normalizedType}/{normalizedFormat}";

        _logger.Debug("Rendering {Type} diagram via Kroki ({Url}).", normalizedType, url);

        using var content = new StringContent(source, Encoding.UTF8, "text/plain");
        using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Kroki failed to render {normalizedType} ({(int)response.StatusCode} {response.StatusCode}): {errBody}");
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            throw new InvalidOperationException($"Kroki returned 0 bytes for {normalizedType}.");
        }

        _logger.Debug("Kroki rendered {Type} diagram ({Size} bytes, {Format}).", normalizedType, bytes.Length, normalizedFormat);
        return (bytes, normalizedFormat);
    }

    private static string NormalizeDiagramType(string diagramType) =>
        diagramType.Trim().ToLowerInvariant() switch
        {
            "drawio" or "draw.io" or "diagramsnet" => "diagramsnet",
            "mermaid" => "mermaid",
            "plantuml" or "puml" => "plantuml",
            var other => other
        };
}
