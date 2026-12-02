using ConfluenceSynkMD.Services;
using Serilog;

namespace ConfluenceSynkMD.Commands;

/// <summary>Structured result for a single doctor check, shared by CLI output and Web UI <c>/api/status</c>.</summary>
public sealed record DoctorCheckItem(string Name, string Status, bool Ok, string? Detail);

/// <summary>Structured summary produced by <see cref="DoctorCommand.RunReportAsync"/>.</summary>
public sealed record DoctorReport(string Profile, bool AllOk, IReadOnlyList<DoctorCheckItem> Checks);

/// <summary>
/// `confluencesynkmd doctor [--renderers-only]` — runtime self-test.
/// Renders a small canary diagram via each active renderer (native C# Mermaid &amp; LaTeX
/// in every profile, plus Draw.io &amp; PlantUML in <c>full</c> or via Kroki) and probes the
/// configured Confluence instance via <see cref="IConfluenceHealthCheck"/>.
///
/// Exit codes:
///   0 — every check passed.
///   1 — at least one check failed.
/// </summary>
public sealed class DoctorCommand
{
    private readonly IMermaidRenderer _mermaid;
    private readonly IDiagramRenderer _drawio;
    private readonly IDiagramRenderer _plantuml;
    private readonly ILatexRenderer _latex;
    private readonly IConfluenceHealthCheck _healthCheck;
    private readonly TextWriter _stdout;
    private readonly ILogger _logger;
    private readonly IKrokiDiagramRenderer? _kroki;

    public DoctorCommand(
        IMermaidRenderer mermaid,
        IDiagramRenderer drawio,
        IDiagramRenderer plantuml,
        ILatexRenderer latex,
        IConfluenceHealthCheck healthCheck,
        TextWriter stdout,
        ILogger logger,
        IKrokiDiagramRenderer? kroki = null)
    {
        _mermaid = mermaid;
        _drawio = drawio;
        _plantuml = plantuml;
        _latex = latex;
        _healthCheck = healthCheck;
        _stdout = stdout;
        _logger = logger.ForContext<DoctorCommand>();
        _kroki = kroki;
    }

    public Task<int> RunAsync(bool renderersOnly, CancellationToken ct = default) =>
        RunAsync(renderersOnly, profile: null, ct);

    public async Task<int> RunAsync(bool renderersOnly, string? profile, CancellationToken ct = default)
    {
        var report = await RunReportAsync(renderersOnly, profile, ct);

        _stdout.WriteLine();
        _stdout.WriteLine($"ConfluenceSynkMD doctor — runtime self-test (profile: {report.Profile})");
        _stdout.WriteLine(new string('-', 47));
        foreach (var check in report.Checks)
        {
            _stdout.WriteLine($"  {check.Status}  {check.Name}");
            if (!string.IsNullOrEmpty(check.Detail))
            {
                _stdout.WriteLine($"           {Indent(check.Detail, "           ")}");
            }
        }
        _stdout.WriteLine();

        return report.AllOk ? 0 : 1;
    }

    public async Task<DoctorReport> RunReportAsync(bool renderersOnly, string? profile = null, CancellationToken ct = default)
    {
        var effectiveProfile = ResolveProfile(profile);
        var useKroki = _kroki?.IsConfigured == true;
        var results = new List<DoctorCheckItem>();

        // Mermaid: built-in pure C# renderer in every profile, or Kroki when configured
        if (useKroki)
        {
            results.Add(await RunRendererCanaryAsync("Mermaid (Kroki)", async () =>
                (await _kroki!.RenderAsync("mermaid", MermaidCanary, "png", ct)).ImageBytes));
        }
        else
        {
            results.Add(await RunRendererCanaryAsync("Mermaid", async () =>
                (await _mermaid.RenderToPngAsync(MermaidCanary, ct)).PngBytes));
        }

        // LaTeX: built-in pure C# CSharpMath renderer in every profile
        results.Add(await RunRendererCanaryAsync("LaTeX", async () =>
            (await _latex.RenderAsync(LatexCanary, ct)).ImageBytes));

        // Draw.io: active in full, or via Kroki
        if (useKroki)
        {
            results.Add(await RunRendererCanaryAsync("Draw.io (Kroki)", async () =>
                (await _kroki!.RenderAsync("diagramsnet", DrawioCanary, "png", ct)).ImageBytes));
        }
        else if (effectiveProfile == "full")
        {
            results.Add(await RunRendererCanaryAsync("Draw.io", async () =>
                (await _drawio.RenderAsync(DrawioCanary, "png", ct)).ImageBytes));
        }
        else
        {
            results.Add(new DoctorCheckItem("Draw.io", "[SKIP]", true,
                $"Not bundled in {effectiveProfile} profile (set CONFLUENCE__KROKIURL or use :full)."));
        }

        // PlantUML: active in full, or via Kroki
        if (useKroki)
        {
            results.Add(await RunRendererCanaryAsync("PlantUML (Kroki)", async () =>
                (await _kroki!.RenderAsync("plantuml", PlantumlCanary, "png", ct)).ImageBytes));
        }
        else if (effectiveProfile == "full")
        {
            results.Add(await RunRendererCanaryAsync("PlantUML", async () =>
                (await _plantuml.RenderAsync(PlantumlCanary, "png", ct)).ImageBytes));
        }
        else
        {
            results.Add(new DoctorCheckItem("PlantUML", "[SKIP]", true,
                $"Not bundled in {effectiveProfile} profile (set CONFLUENCE__KROKIURL or use :full)."));
        }

        if (!renderersOnly)
        {
            var health = await _healthCheck.CheckAsync(ct);
            var ok = health.Status == HealthCheckStatus.Healthy;
            var detail = string.IsNullOrEmpty(health.Detail) ? health.Message : $"{health.Message} {health.Detail}";
            results.Add(new DoctorCheckItem("Confluence auth", ok ? "[ OK ]" : "[FAIL]", ok, detail));
        }

        return new DoctorReport(effectiveProfile, results.All(r => r.Ok), results);
    }

    internal static string ResolveProfile(string? explicitProfile)
    {
        var candidate = !string.IsNullOrWhiteSpace(explicitProfile)
            ? explicitProfile
            : Environment.GetEnvironmentVariable("CONFLUENCE_IMAGE_PROFILE");

        return candidate?.Trim().ToLowerInvariant() switch
        {
            "slim" => "slim",
            "standard" => "standard",
            "full" => "full",
            _ => "full"
        };
    }

    private async Task<DoctorCheckItem> RunRendererCanaryAsync(
        string name,
        Func<Task<byte[]>> render)
    {
        try
        {
            var bytes = await render();
            if (bytes is null || bytes.Length == 0)
            {
                return new DoctorCheckItem(name, "[FAIL]", false, "Renderer returned 0 bytes.");
            }
            return new DoctorCheckItem(name, "[ OK ]", true, null);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Renderer canary {Renderer} failed.", name);
            return new DoctorCheckItem(name, "[FAIL]", false, ex.Message);
        }
    }

    private static string Indent(string text, string indent)
    {
        var lines = text.Split('\n');
        return string.Join('\n' + indent, lines.Select(l => l.TrimEnd('\r')));
    }

    private const string MermaidCanary =
        "graph TD\n  A-->B";

    private const string PlantumlCanary =
        "@startuml\nA -> B\n@enduml";

    private const string DrawioCanary =
        "<mxfile host=\"app.diagrams.net\" version=\"22.0.0\">" +
        "<diagram name=\"Page-1\" id=\"doctor\">" +
        "<mxGraphModel dx=\"800\" dy=\"600\" grid=\"1\" gridSize=\"10\" guides=\"1\" " +
        "tooltips=\"1\" connect=\"1\" arrows=\"1\" fold=\"1\" page=\"1\" pageScale=\"1\" " +
        "pageWidth=\"850\" pageHeight=\"1100\" math=\"0\" shadow=\"0\">" +
        "<root>" +
        "<mxCell id=\"0\"/><mxCell id=\"1\" parent=\"0\"/>" +
        "<mxCell id=\"2\" value=\"doctor\" style=\"rounded=0;whiteSpace=wrap;html=1;\" " +
        "vertex=\"1\" parent=\"1\">" +
        "<mxGeometry x=\"40\" y=\"40\" width=\"120\" height=\"60\" as=\"geometry\"/>" +
        "</mxCell>" +
        "</root></mxGraphModel></diagram></mxfile>";

    private const string LatexCanary = @"\frac{1}{2}";
}
