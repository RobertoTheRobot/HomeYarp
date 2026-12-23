using System.Text.Json;
using HomeYarp.Domain;
using HomeYarp.WebServer.Dtos;

namespace HomeYarp.Tests.WebServer;

public class ApplicationDtoMapperTests
{
    private static readonly RouteTransform Nosniff = new() { ["ResponseHeader"] = "X-Content-Type-Options", ["Set"] = "nosniff" };

    private static DomainApplication Existing(params RouteDefinition[] routes) => new()
    {
        Name = "x",
        Routes = routes.ToList(),
        Cluster = new ClusterDefinition
        {
            Destinations = [new DestinationDefinition { Name = "primary", Address = "http://localhost:5000" }],
            HealthCheck = new HealthCheckConfiguration { Passive = new PassiveHealthCheckConfiguration { Enabled = true } },
            HttpRequest = new HttpRequestConfiguration { Version = "2" },
        },
    };

    private static RouteDefinition Route(string host, string? id = null, params RouteTransform[] transforms) =>
        new() { RouteId = id, Hosts = [host], Transforms = transforms.Length == 0 ? null : transforms.ToList() };

    private static ApplicationRequest Request(params RouteDto[] routes) => new(
        "x", null, "new description", true, routes,
        new ClusterDto(null, [new DestinationDto("primary", "http://localhost:5000", null)]), null, null);

    private static RouteDto Dto(string host, string? id = null, IReadOnlyList<RouteTransform>? transforms = null) =>
        new(id, [host], null, null, null, transforms);

    [Fact]
    public void Update_WithoutAdvancedFields_KeepsTheCurrentOnes()
    {
        var existing = Existing(Route("a.test", null, Nosniff));

        var app = ApplicationDtoMapper.ToDomain(Request(Dto("a.test")), existing);

        app.Description.ShouldBe("new description");
        app.Routes[0].Transforms.ShouldBe([Nosniff]);
        app.Cluster.HealthCheck.ShouldBeSameAs(existing.Cluster.HealthCheck);
        app.Cluster.HttpRequest.ShouldBeSameAs(existing.Cluster.HttpRequest);
    }

    [Fact]
    public void Update_WithExplicitValues_ReplacesOrClears()
    {
        var other = new RouteTransform { ["PathSet"] = "/v2" };
        var existing = Existing(Route("a.test", null, Nosniff), Route("b.test", null, Nosniff));
        var request = Request(Dto("a.test", transforms: []), Dto("b.test", transforms: [other]));
        request = request with { Cluster = request.Cluster with { HealthCheck = new HealthCheckConfiguration() } };

        var app = ApplicationDtoMapper.ToDomain(request, existing);

        app.Routes[0].Transforms.ShouldBeEmpty();
        app.Routes[1].Transforms.ShouldBe([other]);
        app.Cluster.HealthCheck!.Passive.ShouldBeNull();
    }

    [Fact]
    public void Update_MatchesReorderedRoutesByIdOrHost_NotByPosition()
    {
        var existing = Existing(Route("a.test", "ra", Nosniff), Route("b.test"));

        var byHost = ApplicationDtoMapper.ToDomain(Request(Dto("b.test"), Dto("A.TEST")), existing);
        var byId = ApplicationDtoMapper.ToDomain(Request(Dto("b.test"), Dto("renamed.test", "ra")), existing);

        byHost.Routes[0].Transforms.ShouldBeNull();
        byHost.Routes[1].Transforms.ShouldBe([Nosniff]);
        byId.Routes[1].Transforms.ShouldBe([Nosniff]);
    }

    [Fact]
    public void Update_HostnameEditedInPlace_KeepsTransforms_ButAnAddedRouteGetsNone()
    {
        var existing = Existing(Route("a.test", null, Nosniff));

        ApplicationDtoMapper.ToDomain(Request(Dto("renamed.test")), existing).Routes[0].Transforms.ShouldBe([Nosniff]);

        var added = ApplicationDtoMapper.ToDomain(Request(Dto("new.test"), Dto("a.test")), existing);
        added.Routes[0].Transforms.ShouldBeNull();
        added.Routes[1].Transforms.ShouldBe([Nosniff]);
    }

    [Fact]
    public void Response_CarriesAdvancedFields_AndRoundTripsAsJson()
    {
        var json = JsonSerializer.Serialize(
            ApplicationDtoMapper.ToResponse(Existing(Route("a.test", null, Nosniff))), JsonSerializerOptions.Web);

        var back = JsonSerializer.Deserialize<ApplicationRequest>(json, JsonSerializerOptions.Web)!;

        var app = ApplicationDtoMapper.ToDomain(back);
        app.Routes[0].Transforms![0]["Set"].ShouldBe("nosniff");
        app.Cluster.HttpRequest!.Version.ShouldBe("2");
        app.Cluster.HealthCheck!.Passive!.Enabled.ShouldBe(true);
    }
}
