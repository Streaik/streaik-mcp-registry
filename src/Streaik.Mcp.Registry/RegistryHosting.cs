using Azure;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Streaik.Mcp.Registry;

public static class RegistryHosting
{
    public static RouteHandlerBuilder MapStreaikMcpRegistry(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapStreaikMcpRegistry("/v0.1/servers");

    public static RouteHandlerBuilder MapStreaikMcpRegistry(this IEndpointRouteBuilder endpoints, string route)
    {
        var configuration = endpoints.ServiceProvider.GetRequiredService<IConfiguration>();
        var logger = endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Streaik.Mcp.Registry");
        var connection = configuration["Storage:ConnectionString"];
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 1;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
        var container = string.IsNullOrWhiteSpace(connection) ? null : new BlobContainerClient(connection,
            configuration["Storage:Container"] ?? "mcp-registry", options);

        return endpoints.MapGet(route, async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (container is null) return Unavailable();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                return Results.Json(await BlobServerCatalog.ReadAsync(container, logger, deadline.Token));
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested &&
                ex is RequestFailedException or IOException or HttpRequestException or OperationCanceledException)
            {
                // Azure error messages can include storage URLs and signed query parameters.
                logger.LogWarning("MCP registry storage is unavailable ({Failure}).", (ex as RequestFailedException)?.ErrorCode ?? ex.GetType().Name);
                return Unavailable();
            }
        }).AllowAnonymous();
    }

    private static IResult Unavailable() => Results.Problem("MCP registry storage is unavailable.", statusCode: 503);
}
