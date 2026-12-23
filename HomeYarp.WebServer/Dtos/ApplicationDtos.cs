using System.ComponentModel;
using HomeYarp.Domain;

namespace HomeYarp.WebServer.Dtos;

public sealed record ApplicationResponse(
    Guid Id,
    string Name,
    string? DisplayName,
    string? Description,
    bool Enabled,
    IReadOnlyList<RouteDto> Routes,
    ClusterDto Cluster,
    TlsDto Tls,
    string? AuthorizationPolicy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ApplicationRequest(
    string Name,
    string? DisplayName,
    string? Description,
    bool? Enabled,
    IReadOnlyList<RouteDto>? Routes,
    ClusterDto Cluster,
    TlsDto? Tls,
    string? AuthorizationPolicy);

public sealed record RouteDto(
    string? RouteId,
    IReadOnlyList<string>? Hosts,
    string? Path,
    IReadOnlyList<string>? Methods,
    int? Order,
    [property: Description("Advanced: YARP route transforms, one property bag per transform. On update, omit (null) to keep the route's current transforms; send [] to remove them.")]
    IReadOnlyList<RouteTransform>? Transforms = null);

public sealed record ClusterDto(
    string? LoadBalancingPolicy,
    IReadOnlyList<DestinationDto> Destinations,
    [property: Description("Advanced: YARP active/passive health checks. On update, omit (null) to keep the current ones; send {} to clear them.")]
    HealthCheckConfiguration? HealthCheck = null,
    [property: Description("Advanced: YARP HTTP request options for backend calls. On update, omit (null) to keep the current ones; send {} to clear them.")]
    HttpRequestConfiguration? HttpRequest = null);

public sealed record DestinationDto(
    string Name,
    string Address,
    string? Host);

public sealed record TlsDto(
    TlsMode Mode,
    Guid? CertificateId,
    TlsCertificateSource? Source);

public static class ApplicationDtoMapper
{
    public static ApplicationResponse ToResponse(Domain.Application app) => new(
        app.Id,
        app.Name,
        app.DisplayName,
        app.Description,
        app.Enabled,
        app.Routes.Select(r => new RouteDto(r.RouteId, r.Hosts, r.Path, r.Methods, r.Order, r.Transforms)).ToList(),
        new ClusterDto(
            app.Cluster.LoadBalancingPolicy,
            app.Cluster.Destinations.Select(d => new DestinationDto(d.Name, d.Address, d.Host)).ToList(),
            app.Cluster.HealthCheck,
            app.Cluster.HttpRequest),
        new TlsDto(app.Tls.Mode, app.Tls.CertificateId, app.Tls.Source),
        app.AuthorizationPolicy,
        app.CreatedAt,
        app.UpdatedAt);

    public static Domain.Application ToDomain(ApplicationRequest request) => new()
    {
        Name = request.Name,
        DisplayName = request.DisplayName,
        Description = request.Description,
        Enabled = request.Enabled ?? true,
        Routes = request.Routes?.Select(r => new RouteDefinition
        {
            RouteId = r.RouteId,
            Hosts = r.Hosts?.ToList() ?? new List<string>(),
            Path = r.Path,
            Methods = r.Methods?.ToList(),
            Order = r.Order,
            Transforms = r.Transforms?.ToList()
        }).ToList() ?? new List<RouteDefinition>(),
        Cluster = new ClusterDefinition
        {
            LoadBalancingPolicy = request.Cluster.LoadBalancingPolicy,
            Destinations = request.Cluster.Destinations.Select(d => new DestinationDefinition
            {
                Name = d.Name,
                Address = d.Address,
                Host = d.Host
            }).ToList(),
            HealthCheck = request.Cluster.HealthCheck,
            HttpRequest = request.Cluster.HttpRequest
        },
        Tls = new TlsConfiguration
        {
            Mode = request.Tls?.Mode ?? TlsMode.None,
            CertificateId = request.Tls?.CertificateId,
            Source = request.Tls?.Source ?? TlsCertificateSource.Manual
        },
        AuthorizationPolicy = request.AuthorizationPolicy
    };

    /// <summary>
    /// Maps an update request. Advanced fields the request leaves out (null) keep their current value, so a
    /// client that only knows the simple fields can't silently strip transforms, health checks or HTTP options.
    /// </summary>
    public static Domain.Application ToDomain(ApplicationRequest request, Domain.Application? existing)
    {
        var app = ToDomain(request);
        if (existing is null)
        {
            return app;
        }

        app.Cluster.HealthCheck ??= existing.Cluster.HealthCheck;
        app.Cluster.HttpRequest ??= existing.Cluster.HttpRequest;
        for (var i = 0; i < app.Routes.Count; i++)
        {
            app.Routes[i].Transforms ??= FindCurrentRoute(app.Routes, i, existing.Routes)?.Transforms;
        }
        return app;
    }

    // RouteId is optional, so fall back to the same match (hosts + path), then to the same position when no
    // route was added or removed (a route whose hostname or path was edited in place).
    private static RouteDefinition? FindCurrentRoute(List<RouteDefinition> incoming, int index, List<RouteDefinition> current)
    {
        var route = incoming[index];
        return (string.IsNullOrEmpty(route.RouteId) ? null : current.FirstOrDefault(c => c.RouteId == route.RouteId))
            ?? current.FirstOrDefault(c => SameMatch(c, route))
            ?? (incoming.Count == current.Count ? current[index] : null);
    }

    private static bool SameMatch(RouteDefinition a, RouteDefinition b)
        => string.Equals(a.Path ?? "", b.Path ?? "", StringComparison.OrdinalIgnoreCase)
           && a.Hosts.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b.Hosts);
}
