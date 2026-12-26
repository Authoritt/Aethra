namespace Aethra.Modules.Monitoring.UseCases.Dtos;

/// <summary>
/// Resumen ligero para listados (page principal).
/// </summary>
public sealed record MonitorSummaryDto(
    string Id,
    string Slug,
    string Name,
    string Url,
    string HttpMethod,
    int IntervalSec,
    int TimeoutMs,
    string Status,                       // "Unknown" | "Up" | "Down" | "Degraded"
    bool IsEnabled,
    DateTimeOffset? LastCheckedAt,
    int ConsecutiveFailures,
    string? InstanceId,
    string? ProjectId,
    string Freshness,                    // "NeverObserved" | "Fresh" | "Stale": si Status todavía cuenta
    int StaleAfterSec,                   // edad a la que una observación deja de contar
    int? StaleInSec);                    // cuánto le queda a la actual (0 = ya obsoleta, null = nunca observado)

/// <summary>
/// Detalle completo (página individual / API por id).
/// </summary>
public sealed record MonitorDetailDto(
    string Id,
    string Slug,
    string Name,
    string Url,
    string HttpMethod,
    IReadOnlyList<int> ExpectedStatusCodes,
    int IntervalSec,
    int TimeoutMs,
    IReadOnlyDictionary<string, string>? Headers,
    string? BodyTemplate,
    string? InstanceId,
    string? ProjectId,
    bool IsEnabled,
    string Status,
    DateTimeOffset? LastCheckedAt,
    int ConsecutiveFailures,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Freshness,                    // "NeverObserved" | "Fresh" | "Stale": si Status todavía cuenta
    int StaleAfterSec,                   // edad a la que una observación deja de contar
    int? StaleInSec);                    // cuánto le queda a la actual (0 = ya obsoleta, null = nunca observado)

/// <summary>
/// Una muestra (check) individual.
/// </summary>
public sealed record MonitorCheckDto(
    string Id,
    string MonitorId,
    DateTimeOffset Timestamp,
    string Status,
    int? HttpStatusCode,
    int? LatencyMs,
    string? ErrorMessage,
    string? ResponseSnippet);

/// <summary>
/// Conteos agregados por status; útil para el dashboard. Los monitores habilitados cuya última
/// observación caducó cuentan sólo en <c>Stale</c>, nunca en Up/Down/Degraded.
/// </summary>
public sealed record MonitorOverviewDto(
    int Total,
    int Up,
    int Down,
    int Degraded,
    int Unknown,
    int Disabled,
    int Stale);
