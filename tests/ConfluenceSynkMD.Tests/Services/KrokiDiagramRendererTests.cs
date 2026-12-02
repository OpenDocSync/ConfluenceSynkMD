using System.Net;
using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.Services;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Serilog;

namespace ConfluenceSynkMD.Tests.Services;

public sealed class KrokiDiagramRendererTests
{
    [Fact]
    public void IsConfigured_Should_BeFalse_When_KrokiUrlIsNullOrWhitespace()
    {
        var sut = CreateSut(null, _ => new HttpResponseMessage(HttpStatusCode.OK));

        sut.IsConfigured.Should().BeFalse();
        sut.EndpointUrl.Should().BeNull();
    }

    [Fact]
    public async Task RenderAsync_Should_PostNormalizedTypeAndFormat()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var expectedBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };

        var sut = CreateSut("http://kroki:8000/", req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedBytes)
            };
        });

        var (bytes, format) = await sut.RenderAsync("draw.io", "<mxfile/>", "svg");

        sut.IsConfigured.Should().BeTrue();
        sut.EndpointUrl.Should().Be("http://kroki:8000");
        capturedUri.Should().Be(new Uri("http://kroki:8000/diagramsnet/svg"));
        capturedBody.Should().Be("<mxfile/>");
        bytes.Should().Equal(expectedBytes);
        format.Should().Be("svg");
    }

    [Fact]
    public async Task RenderAsync_Should_Throw_When_NotConfigured()
    {
        var sut = CreateSut(string.Empty, _ => new HttpResponseMessage(HttpStatusCode.OK));

        var act = () => sut.RenderAsync("mermaid", "graph TD; A-->B;");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*KrokiUrl*");
    }

    [Fact]
    public async Task RenderAsync_Should_Throw_When_ServerReturnsError()
    {
        var sut = CreateSut("http://kroki:8000", _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("syntax error")
        });

        var act = () => sut.RenderAsync("mermaid", "bad syntax", "png");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*400*syntax error*");
    }

    [Fact]
    public async Task RenderAsync_Should_Throw_When_ServerReturnsEmptyBody()
    {
        var sut = CreateSut("http://kroki:8000", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Array.Empty<byte>())
        });

        var act = () => sut.RenderAsync("plantuml", "@startuml\n@enduml", "png");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*0 bytes*");
    }

    [Fact]
    public async Task RenderAsync_Should_PassThroughUnmappedDiagramTypes()
    {
        Uri? capturedUri = null;
        var expectedBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };

        var sut = CreateSut("http://kroki:8000", req =>
        {
            capturedUri = req.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedBytes)
            };
        });

        var (bytes, format) = await sut.RenderAsync("GraphViz", "digraph G { A -> B }", "png");

        capturedUri.Should().Be(new Uri("http://kroki:8000/graphviz/png"));
        bytes.Should().Equal(expectedBytes);
        format.Should().Be("png");
    }

    private static KrokiDiagramRenderer CreateSut(
        string? krokiUrl,
        Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var http = new HttpClient(new StubHandler(handler));
        var settings = Options.Create(new ConfluenceSettings { KrokiUrl = krokiUrl });
        var logger = Substitute.For<ILogger>();
        logger.ForContext<KrokiDiagramRenderer>().Returns(logger);
        return new KrokiDiagramRenderer(http, settings, logger);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
