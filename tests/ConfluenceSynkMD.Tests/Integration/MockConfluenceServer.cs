using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ConfluenceSynkMD.Tests.Integration;

/// <summary>
/// High-fidelity, stateful in-process Confluence Cloud REST API (v2 + v1) mock server
/// running on real Kestrel localhost HTTP. Supports Basic &amp; Bearer auth, spaces,
/// hierarchical pages with optimistic concurrency version checks, multipart attachments
/// (create/update/download), labels, and content properties — plus per-endpoint request
/// telemetry so integration tests can verify zero redundant/N+1 API calls.
/// </summary>
public sealed class MockConfluenceServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SpaceRecord> _spaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PageRecord> _pages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AttachmentRecord>> _attachments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _labels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PropertyRecord>> _properties = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _requestCounts = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = 1000;

    public string BaseUrl { get; private set; }
    public string ExpectedEmail { get; }
    public string ExpectedApiToken { get; }
    public string ExpectedBearerToken { get; }

    private MockConfluenceServer(WebApplication app, string baseUrl, string email, string apiToken, string bearerToken)
    {
        _app = app;
        BaseUrl = baseUrl;
        ExpectedEmail = email;
        ExpectedApiToken = apiToken;
        ExpectedBearerToken = bearerToken;
    }

    public static async Task<MockConfluenceServer> StartAsync(
        string email = "test@example.com",
        string apiToken = "mock-api-token",
        string bearerToken = "mock-bearer-token")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        var server = new MockConfluenceServer(app, string.Empty, email, apiToken, bearerToken);
        server.SeedDefaultSpace("DOCS", "Documentation");
        server.MapEndpoints(app);

        await app.StartAsync();
        server.BaseUrl = app.Urls.First();
        return server;
    }

    public void SeedDefaultSpace(string key, string name)
    {
        lock (_gate)
        {
            var spaceId = NextId();
            var homepageId = NextId();
            _spaces[key] = new SpaceRecord(spaceId, key, name, homepageId);
            _pages[homepageId] = new PageRecord(homepageId, $"{name} Home", spaceId, null, "<p>Home</p>", 1);
        }
    }

    public int GetRequestCount(string key) => _requestCounts.GetValueOrDefault(key);

    public void ResetRequestCounts() => _requestCounts.Clear();

    public IReadOnlyList<PageRecord> GetAllPagesSnapshot()
    {
        lock (_gate) return _pages.Values.ToList();
    }

    public IReadOnlyList<AttachmentRecord> GetPageAttachmentsSnapshot(string pageId)
    {
        lock (_gate) return _attachments.TryGetValue(pageId, out var list) ? list.ToList() : [];
    }

    public IReadOnlyList<string> GetPageLabelsSnapshot(string pageId)
    {
        lock (_gate) return _labels.TryGetValue(pageId, out var set) ? set.ToList() : [];
    }

    private string NextId() => Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void Count(string key) => _requestCounts.AddOrUpdate(key, 1, static (_, c) => c + 1);

    private bool IsAuthorized(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var auth))
            return false;

        if (string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
            return string.Equals(auth.Parameter, ExpectedBearerToken, StringComparison.Ordinal);

        if (string.Equals(auth.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) && auth.Parameter is not null)
        {
            try
            {
                var decoded = Encoding.ASCII.GetString(Convert.FromBase64String(auth.Parameter));
                return string.Equals(decoded, $"{ExpectedEmail}:{ExpectedApiToken}", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private void MapEndpoints(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            if (!IsAuthorized(ctx.Request))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { message = "Unauthorized" });
                return;
            }
            await next();
        });

        // Spaces (v2)
        app.MapGet("/wiki/api/v2/spaces", (string? keys) =>
        {
            Count("GET /spaces");
            lock (_gate)
            {
                var matches = string.IsNullOrWhiteSpace(keys)
                    ? _spaces.Values.ToList()
                    : _spaces.Values.Where(s => string.Equals(s.Key, keys, StringComparison.OrdinalIgnoreCase)).ToList();
                return Results.Ok(new { results = matches.Select(ToSpaceJson) });
            }
        });

        // Space pages (v2)
        app.MapGet("/wiki/api/v2/spaces/{spaceId}/pages", (string spaceId) =>
        {
            Count("GET /spaces/pages");
            lock (_gate)
            {
                var matches = _pages.Values.Where(p => p.SpaceId == spaceId).Select(ToPageJson).ToList();
                return Results.Ok(new { results = matches });
            }
        });

        // Pages search by space-id + title (v2)
        app.MapGet("/wiki/api/v2/pages", (HttpRequest req) =>
        {
            Count("GET /pages?title");
            var spaceId = req.Query["space-id"].ToString();
            var title = req.Query["title"].ToString();
            lock (_gate)
            {
                var matches = _pages.Values
                    .Where(p => (string.IsNullOrEmpty(spaceId) || p.SpaceId == spaceId)
                             && (string.IsNullOrEmpty(title) || string.Equals(p.Title, title, StringComparison.Ordinal)))
                    .Select(ToPageJson)
                    .ToList();
                return Results.Ok(new { results = matches });
            }
        });

        // Get page by ID (v2)
        app.MapGet("/wiki/api/v2/pages/{pageId}", (string pageId) =>
        {
            Count("GET /pages/{id}");
            lock (_gate)
            {
                return _pages.TryGetValue(pageId, out var page)
                    ? Results.Ok(ToPageJson(page))
                    : Results.NotFound(new { message = "Page not found" });
            }
        });

        // Get child pages (v2)
        app.MapGet("/wiki/api/v2/pages/{parentId}/children", (string parentId) =>
        {
            Count("GET /pages/{id}/children");
            Count($"GET /pages/{parentId}/children");
            lock (_gate)
            {
                var children = _pages.Values.Where(p => p.ParentId == parentId).Select(ToPageJson).ToList();
                return Results.Ok(new { results = children });
            }
        });

        // Create page (v2)
        app.MapPost("/wiki/api/v2/pages", async (HttpRequest req) =>
        {
            Count("POST /pages");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var root = doc.RootElement;
            var spaceId = root.GetProperty("spaceId").GetString()!;
            var title = root.GetProperty("title").GetString()!;
            var parentId = root.TryGetProperty("parentId", out var pidEl) ? pidEl.GetString() : null;
            var storage = root.GetProperty("body").GetProperty("storage").GetProperty("value").GetString() ?? "";

            lock (_gate)
            {
                var id = NextId();
                var page = new PageRecord(id, title, spaceId, parentId, storage, 1);
                _pages[id] = page;
                return Results.Ok(ToPageJson(page));
            }
        });

        // Update page (v2) with optimistic concurrency check
        app.MapPut("/wiki/api/v2/pages/{pageId}", async (string pageId, HttpRequest req) =>
        {
            Count("PUT /pages/{id}");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var root = doc.RootElement;
            var title = root.GetProperty("title").GetString()!;
            var storage = root.GetProperty("body").GetProperty("storage").GetProperty("value").GetString() ?? "";
            var newVersion = root.GetProperty("version").GetProperty("number").GetInt32();

            lock (_gate)
            {
                if (!_pages.TryGetValue(pageId, out var existing))
                    return Results.NotFound();

                if (newVersion != existing.Version + 1)
                    return Results.Conflict(new { message = $"Version conflict: expected {existing.Version + 1}, got {newVersion}" });

                var updated = existing with { Title = title, Storage = storage, Version = newVersion };
                _pages[pageId] = updated;
                return Results.Ok(ToPageJson(updated));
            }
        });

        // List attachments (v1)
        app.MapGet("/wiki/rest/api/content/{pageId}/child/attachment", (string pageId) =>
        {
            Count("GET /attachments");
            lock (_gate)
            {
                var list = _attachments.TryGetValue(pageId, out var atts) ? atts : [];
                return Results.Ok(new
                {
                    results = list.Select(a => new
                    {
                        id = a.Id,
                        title = a.Title,
                        mediaType = a.MediaType,
                        fileSize = a.Bytes.LongLength,
                        _links = new { download = $"/wiki/download/attachments/{pageId}/{Uri.EscapeDataString(a.Title)}" }
                    })
                });
            }
        });

        // Upload new attachment (v1)
        app.MapPost("/wiki/rest/api/content/{pageId}/child/attachment", async (string pageId, HttpRequest req) =>
        {
            Count("POST /attachments");
            var form = await req.ReadFormAsync();
            var file = form.Files["file"];
            if (file is null) return Results.BadRequest();

            await using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var bytes = ms.ToArray();

            lock (_gate)
            {
                if (!_attachments.TryGetValue(pageId, out var list))
                {
                    list = [];
                    _attachments[pageId] = list;
                }
                var existing = list.FirstOrDefault(a => a.Title == file.FileName);
                if (existing is not null) list.Remove(existing);

                var att = new AttachmentRecord(NextId(), file.FileName, file.ContentType ?? "application/octet-stream", bytes);
                list.Add(att);
                return Results.Ok(new { results = new[] { new { id = att.Id, title = att.Title } } });
            }
        });

        // Update existing attachment (v1)
        app.MapPost("/wiki/rest/api/content/{pageId}/child/attachment/{attId}/data", async (string pageId, string attId, HttpRequest req) =>
        {
            Count("POST /attachments/update");
            var form = await req.ReadFormAsync();
            var file = form.Files["file"];
            if (file is null) return Results.BadRequest();

            await using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var bytes = ms.ToArray();

            lock (_gate)
            {
                if (!_attachments.TryGetValue(pageId, out var list))
                    return Results.NotFound();

                var idx = list.FindIndex(a => a.Id == attId);
                if (idx < 0) return Results.NotFound();
                list[idx] = list[idx] with { Bytes = bytes };
                return Results.Ok(new { id = attId, title = list[idx].Title });
            }
        });

        // Download attachment binary
        app.MapGet("/wiki/download/attachments/{pageId}/{fileName}", (string pageId, string fileName) =>
        {
            Count("GET /download/attachment");
            lock (_gate)
            {
                if (!_attachments.TryGetValue(pageId, out var list))
                    return Results.NotFound();
                var att = list.FirstOrDefault(a => string.Equals(a.Title, fileName, StringComparison.OrdinalIgnoreCase));
                return att is null ? Results.NotFound() : Results.Bytes(att.Bytes, att.MediaType);
            }
        });

        // Labels (v1)
        app.MapGet("/wiki/rest/api/content/{pageId}/label", (string pageId) =>
        {
            Count("GET /labels");
            lock (_gate)
            {
                var set = _labels.TryGetValue(pageId, out var s) ? s : [];
                return Results.Ok(new { results = set.Select(name => new { prefix = "global", name }) });
            }
        });

        app.MapPost("/wiki/rest/api/content/{pageId}/label", async (string pageId, HttpRequest req) =>
        {
            Count("POST /labels");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            lock (_gate)
            {
                if (!_labels.TryGetValue(pageId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _labels[pageId] = set;
                }
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var name = item.GetProperty("name").GetString();
                    if (!string.IsNullOrWhiteSpace(name)) set.Add(name);
                }
                return Results.Ok(new { results = set.Select(name => new { prefix = "global", name }) });
            }
        });

        // Content properties (v2)
        app.MapGet("/wiki/api/v2/pages/{pageId}/properties", (string pageId, string? key) =>
        {
            Count("GET /properties");
            lock (_gate)
            {
                var list = _properties.TryGetValue(pageId, out var p) ? p : [];
                var matches = string.IsNullOrEmpty(key) ? list : list.Where(x => x.Key == key).ToList();
                return Results.Ok(new
                {
                    results = matches.Select(x => new { id = x.Id, key = x.Key, value = x.Value, version = new { number = x.Version } })
                });
            }
        });

        app.MapPost("/wiki/api/v2/pages/{pageId}/properties", async (string pageId, HttpRequest req) =>
        {
            Count("POST /properties");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var key = doc.RootElement.GetProperty("key").GetString()!;
            var val = doc.RootElement.GetProperty("value").GetString() ?? "";
            lock (_gate)
            {
                if (!_properties.TryGetValue(pageId, out var list))
                {
                    list = [];
                    _properties[pageId] = list;
                }
                if (list.Any(x => x.Key == key))
                    return Results.Conflict();

                var prop = new PropertyRecord(NextId(), key, val, 1);
                list.Add(prop);
                return Results.Ok(new { id = prop.Id, key = prop.Key, value = prop.Value, version = new { number = prop.Version } });
            }
        });

        app.MapPut("/wiki/api/v2/pages/{pageId}/properties/{propId}", async (string pageId, string propId, HttpRequest req) =>
        {
            Count("PUT /properties");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var val = doc.RootElement.GetProperty("value").GetString() ?? "";
            var ver = doc.RootElement.GetProperty("version").GetProperty("number").GetInt32();
            lock (_gate)
            {
                if (!_properties.TryGetValue(pageId, out var list)) return Results.NotFound();
                var idx = list.FindIndex(x => x.Id == propId);
                if (idx < 0) return Results.NotFound();
                list[idx] = list[idx] with { Value = val, Version = ver };
                return Results.Ok(new { id = propId, key = list[idx].Key, value = val, version = new { number = ver } });
            }
        });
    }

    private static object ToSpaceJson(SpaceRecord s) => new
    {
        id = s.Id,
        key = s.Key,
        name = s.Name,
        homepageId = s.HomepageId
    };

    private static object ToPageJson(PageRecord p) => new
    {
        id = p.Id,
        title = p.Title,
        spaceId = p.SpaceId,
        parentId = p.ParentId,
        body = new { storage = new { representation = "storage", value = p.Storage } },
        version = new { number = p.Version }
    };

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public sealed record SpaceRecord(string Id, string Key, string Name, string HomepageId);
    public sealed record PageRecord(string Id, string Title, string SpaceId, string? ParentId, string Storage, int Version);
    public sealed record AttachmentRecord(string Id, string Title, string MediaType, byte[] Bytes);
    public sealed record PropertyRecord(string Id, string Key, string Value, int Version);
}
