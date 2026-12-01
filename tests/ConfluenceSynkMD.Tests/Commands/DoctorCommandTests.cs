using ConfluenceSynkMD.Commands;
using ConfluenceSynkMD.Services;
using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Serilog;

namespace ConfluenceSynkMD.Tests.Commands;

/// <summary>
/// Unit tests for <see cref="DoctorCommand"/>. Verifies that all four renderers
/// (Mermaid, Draw.io, PlantUML, LaTeX) are exercised under both plain <c>doctor</c>
/// and <c>doctor --renderers-only</c>, and that any failure exits with code 1.
/// </summary>
public sealed class DoctorCommandTests
{
    private static readonly byte[] FakePng = [0x89, 0x50, 0x4E, 0x47];

    [Fact]
    public async Task RenderersOnly_ExercisesAllFourRenderersIncludingDrawio_AndSkipsConfluenceAuth()
    {
        var (sut, mermaid, drawio, plantuml, latex, health, stdout) = CreateSut();

        var exit = await sut.RunAsync(renderersOnly: true);

        exit.Should().Be(0);
        await mermaid.Received(1).RenderToPngAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await drawio.Received(1).RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>());
        await plantuml.Received(1).RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>());
        await latex.Received(1).RenderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await health.DidNotReceive().CheckAsync(Arg.Any<CancellationToken>());

        var output = stdout.ToString();
        output.Should().Contain("[ OK ]  Mermaid");
        output.Should().Contain("[ OK ]  Draw.io");
        output.Should().Contain("[ OK ]  PlantUML");
        output.Should().Contain("[ OK ]  LaTeX");
        output.Should().NotContain("skipped under --renderers-only");
        output.Should().NotContain("Confluence auth");
    }

    [Fact]
    public async Task RenderersOnly_ReturnsExitCode1_WhenDrawioFails()
    {
        var (sut, _, drawio, _, _, _, stdout) = CreateSut();
        drawio.RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Draw.io export failed (exit 1): boom"));

        var exit = await sut.RunAsync(renderersOnly: true);

        exit.Should().Be(1);
        var output = stdout.ToString();
        output.Should().Contain("[FAIL]  Draw.io");
        output.Should().Contain("Draw.io export failed");
    }

    [Fact]
    public async Task RenderersOnly_ReturnsExitCode1_WhenRendererReturnsEmptyBytes()
    {
        var (sut, _, drawio, _, _, _, stdout) = CreateSut();
        drawio.RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>())
            .Returns((Array.Empty<byte>(), "png"));

        var exit = await sut.RunAsync(renderersOnly: true);

        exit.Should().Be(1);
        var output = stdout.ToString();
        output.Should().Contain("[FAIL]  Draw.io");
        output.Should().Contain("0 bytes");
    }

    [Fact]
    public async Task FullDoctor_RunsAllRenderersAndConfluenceHealthCheck()
    {
        var (sut, _, drawio, _, _, health, stdout) = CreateSut();

        var exit = await sut.RunAsync(renderersOnly: false);

        exit.Should().Be(0);
        await drawio.Received(1).RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>());
        await health.Received(1).CheckAsync(Arg.Any<CancellationToken>());

        var output = stdout.ToString();
        output.Should().Contain("[ OK ]  Draw.io");
        output.Should().Contain("[ OK ]  Confluence auth");
    }

    [Fact]
    public async Task FullDoctor_ReturnsExitCode1_WhenConfluenceAuthUnhealthy()
    {
        var (sut, _, _, _, _, health, stdout) = CreateSut();
        health.CheckAsync(Arg.Any<CancellationToken>())
            .Returns(new HealthCheckResult
            {
                Status = HealthCheckStatus.AuthError,
                Message = "401 Unauthorized",
                Detail = "Check token"
            });

        var exit = await sut.RunAsync(renderersOnly: false);

        exit.Should().Be(1);
        var output = stdout.ToString();
        output.Should().Contain("[FAIL]  Confluence auth");
        output.Should().Contain("401 Unauthorized Check token");
    }

    private static (
        DoctorCommand Sut,
        IMermaidRenderer Mermaid,
        IDiagramRenderer Drawio,
        IDiagramRenderer Plantuml,
        ILatexRenderer Latex,
        IConfluenceHealthCheck Health,
        StringWriter Stdout) CreateSut()
    {
        var mermaid = Substitute.For<IMermaidRenderer>();
        mermaid.RenderToPngAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((FakePng, "mermaid-canary.png"));

        var drawio = Substitute.For<IDiagramRenderer>();
        drawio.RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>())
            .Returns((FakePng, "png"));

        var plantuml = Substitute.For<IDiagramRenderer>();
        plantuml.RenderAsync(Arg.Any<string>(), "png", Arg.Any<CancellationToken>())
            .Returns((FakePng, "png"));

        var latex = Substitute.For<ILatexRenderer>();
        latex.RenderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((FakePng, "png"));

        var health = Substitute.For<IConfluenceHealthCheck>();
        health.CheckAsync(Arg.Any<CancellationToken>())
            .Returns(new HealthCheckResult
            {
                Status = HealthCheckStatus.Healthy,
                Message = "Connected to Confluence Cloud"
            });

        var stdout = new StringWriter();
        var logger = Substitute.For<ILogger>();
        logger.ForContext<DoctorCommand>().Returns(logger);

        var sut = new DoctorCommand(mermaid, drawio, plantuml, latex, health, stdout, logger);
        return (sut, mermaid, drawio, plantuml, latex, health, stdout);
    }
}
