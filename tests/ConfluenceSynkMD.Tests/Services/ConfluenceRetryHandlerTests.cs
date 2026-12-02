using System.Net;
using System.Net.Http.Headers;
using ConfluenceSynkMD.Services;
using FluentAssertions;
using NSubstitute;
using Serilog;

namespace ConfluenceSynkMD.Tests.Services;

public sealed class ConfluenceRetryHandlerTests
{
    [Fact]
    public async Task SendAsync_Should_RetryOn429WithRetryAfterDelta_AndSucceed()
    {
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var inner = new StubHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ConfluenceRetryHandler>().Returns(logger);

        using var handler = new ConfluenceRetryHandler(
            logger,
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromSeconds(10),
            delayAsync: (d, _) => { delays.Add(d); return Task.CompletedTask; })
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);

        var response = await client.GetAsync("https://example.atlassian.net/wiki/api/v2/spaces");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        attempts.Should().Be(2);
        delays.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SendAsync_Should_UseExponentialBackoff_On503AndStopAtMaxRetries()
    {
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var inner = new StubHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ConfluenceRetryHandler>().Returns(logger);

        using var handler = new ConfluenceRetryHandler(
            logger,
            maxRetries: 2,
            baseDelay: TimeSpan.FromMilliseconds(100),
            maxDelay: TimeSpan.FromSeconds(5),
            delayAsync: (d, _) => { delays.Add(d); return Task.CompletedTask; })
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);

        var response = await client.GetAsync("https://example.atlassian.net/wiki/api/v2/pages/1");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        attempts.Should().Be(3); // initial + 2 retries
        delays.Should().Equal(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task SendAsync_Should_NotRetry_On404()
    {
        var attempts = 0;
        var inner = new StubHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ConfluenceRetryHandler>().Returns(logger);

        using var handler = new ConfluenceRetryHandler(
            logger,
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromSeconds(5),
            delayAsync: (_, _) => Task.CompletedTask)
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);

        var response = await client.GetAsync("https://example.atlassian.net/wiki/api/v2/pages/404");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task SendAsync_Should_CapRetryAfterToMaxDelay()
    {
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var inner = new StubHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ConfluenceRetryHandler>().Returns(logger);

        using var handler = new ConfluenceRetryHandler(
            logger,
            maxRetries: 2,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromSeconds(5),
            delayAsync: (d, _) => { delays.Add(d); return Task.CompletedTask; })
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);

        var response = await client.GetAsync("https://example.atlassian.net/wiki/api/v2/spaces");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        delays.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendAsync_Should_HonorRetryAfterDateHeader_AndBufferPostContent()
    {
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var inner = new StubHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(2));
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ConfluenceRetryHandler>().Returns(logger);

        using var handler = new ConfluenceRetryHandler(
            logger,
            maxRetries: 2,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromSeconds(10),
            delayAsync: (d, _) => { delays.Add(d); return Task.CompletedTask; })
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);
        using var body = new StringContent("{\"hello\":\"world\"}");

        var response = await client.PostAsync("https://example.atlassian.net/wiki/api/v2/pages", body);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        attempts.Should().Be(2);
        delays.Should().ContainSingle().Which.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task SendAsync_Should_NotRetry_MultipartFormDataContent()
    {
        var attempts = 0;
        var inner = new StubHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ConfluenceRetryHandler>().Returns(logger);

        using var handler = new ConfluenceRetryHandler(
            logger,
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(10),
            maxDelay: TimeSpan.FromSeconds(5),
            delayAsync: (_, _) => Task.CompletedTask)
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("true"), "minorEdit");

        var response = await client.PostAsync("https://example.atlassian.net/wiki/rest/api/content/1/child/attachment", form);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        attempts.Should().Be(1);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
