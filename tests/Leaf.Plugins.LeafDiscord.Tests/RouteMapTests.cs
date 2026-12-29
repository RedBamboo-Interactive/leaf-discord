using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class RouteMapTests
{
    /// <summary>Two handlers on one method and path answer 500 for both, and only when called.</summary>
    [Fact]
    public void Every_method_and_path_has_one_handler()
    {
        var builder = WebApplication.CreateSlimBuilder();
        var plugin = new LeafDiscordPlugin();
        plugin.ConfigureServices(builder.Services, null!);
        // The kernel supplies these. Mapping only asks whether they are services; none is created.
        foreach (var service in typeof(IAuthContext).Assembly.GetExportedTypes().Where(type => type is
            { IsInterface: true, IsGenericTypeDefinition: false, Namespace: "Leaf.Sdk.Services" }))
            builder.Services.AddScoped(service, _ => throw new NotSupportedException());
        using var app = builder.Build();
        plugin.MapEndpoints(app.MapGroup("/api/apps/leaf-discord"));

        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])
                .Select(method => $"{method} {endpoint.RoutePattern.RawText}"))
            .ToArray();

        Assert.True(routes.Length > 40, $"Only {routes.Length} routes were mapped.");
        Assert.Empty(routes.GroupBy(route => route).Where(group => group.Count() > 1).Select(group => group.Key));
    }
}
