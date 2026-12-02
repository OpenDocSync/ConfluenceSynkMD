using ConfluenceSynkMD.Commands;
using ConfluenceSynkMD.Models;

namespace ConfluenceSynkMD.Web;

public sealed record UiStatusResponse(
    string Version,
    string Runtime,
    string Profile,
    string WorkspacePath,
    string ConfigPath,
    bool KrokiConfigured,
    string? KrokiUrl,
    DoctorReport Doctor);

public sealed record UiConfigResponse(
    string ConfigPath,
    string BaseUrl,
    string ApiPath,
    string ApiVersion,
    string AuthMode,
    string UserEmail,
    bool HasApiToken,
    string? ApiTokenMasked,
    bool HasBearerToken,
    string? BearerTokenMasked,
    string? KrokiUrl,
    bool OptimizeImages,
    int MaxImageWidth);

public sealed record UiConfigUpdateRequest(
    string? BaseUrl,
    string? ApiPath,
    string? ApiVersion,
    string? AuthMode,
    string? UserEmail,
    string? ApiToken,
    string? BearerToken,
    string? KrokiUrl,
    bool? OptimizeImages,
    int? MaxImageWidth,
    bool SaveToDisk = true);

public sealed record UiHealthTestResponse(
    string Status,
    bool Ok,
    string Message,
    string? Detail);

public sealed record UiWorkspaceFileDto(
    string RelativePath,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);

public sealed record UiWorkspaceFilesResponse(
    string RootPath,
    bool Exists,
    IReadOnlyList<UiWorkspaceFileDto> Files);

public sealed record UiSpaceDto(
    string Id,
    string Key,
    string Name,
    string? HomepageId);

public sealed record UiPageNodeDto(
    string Id,
    string Title,
    string? ParentId,
    int? Version);

public sealed record UiSpaceTreeResponse(
    UiSpaceDto Space,
    IReadOnlyList<UiPageNodeDto> Pages);

public sealed record UiPlanRequest(
    string Mode,
    string Path,
    string SpaceKey,
    string? ParentId = null,
    string? RootPage = null,
    bool KeepHierarchy = true,
    bool SkipUpdate = true,
    bool NoWriteBack = false,
    bool RenderMermaid = true,
    bool RenderLatex = true,
    bool RenderDrawio = false,
    bool RenderPlantuml = false,
    string? TitlePrefix = null);

public sealed record UiPlanResponse(
    bool Success,
    string? Error,
    SyncPlan? Plan,
    long ElapsedMs);

public sealed record UiExecuteRequest(
    string Mode,
    string Path,
    string SpaceKey,
    string? ParentId = null,
    string? RootPage = null,
    bool KeepHierarchy = true,
    bool SkipUpdate = true,
    bool NoWriteBack = false,
    bool RenderMermaid = true,
    bool RenderLatex = true,
    bool RenderDrawio = false,
    bool RenderPlantuml = false,
    string? TitlePrefix = null,
    IReadOnlyList<string>? SelectedSourcePaths = null);

public sealed record UiDiagramPreviewRequest(
    string Kind,
    string Source);

public sealed record UiDiagramPreviewResponse(
    string Kind,
    string ContentType,
    string Content);

public sealed record UiRunEvent(
    DateTimeOffset TimestampUtc,
    string Type,
    string Step,
    string Message,
    int? Current = null,
    int? Total = null);

public sealed record UiRunSnapshot(
    string RunId,
    string Mode,
    string SpaceKey,
    string Path,
    string Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    int ItemsProcessed,
    int ItemsFailed,
    string? Summary,
    SyncPlan? Plan,
    IReadOnlyList<UiRunEvent> Events);

public sealed record UiStartRunResponse(
    string RunId,
    string Status);
