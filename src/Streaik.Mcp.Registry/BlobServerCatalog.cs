using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging;

namespace Streaik.Mcp.Registry;

internal static class BlobServerCatalog
{
    internal const string AdminPrefix = "admin/";
    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxTotalBytes = 8 * 1024 * 1024;
    private const int MaxFiles = 128;
    private const string ProtectedRemotes = "net.streaik/entra-protected-remotes";
    private const string PublisherProvided = "io.modelcontextprotocol.registry/publisher-provided";

    internal static async Task<JsonObject> ReadAsync(BlobContainerClient container, ILogger logger, CancellationToken ct)
    {
        var blobs = new List<BlobItem>();
        await foreach (var blob in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, AdminPrefix, ct))
        {
            if (!blob.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (blobs.Count == MaxFiles) throw new IOException("Too many registry import files.");
            blobs.Add(blob);
        }

        var listing = new Dictionary<(string Name, string Version), JsonObject>();
        long totalBytes = 0;
        foreach (var blob in blobs.OrderBy(blob => blob.Name, StringComparer.Ordinal))
        {
            if (blob.Properties.ContentLength is not (>= 0 and <= MaxFileBytes) || blob.Properties.ETag is null)
            {
                logger.LogWarning("Ignoring oversized MCP registry import {BlobName}.", blob.Name);
                continue;
            }
            totalBytes += blob.Properties.ContentLength.Value;
            if (totalBytes > MaxTotalBytes) throw new IOException("Registry import size limit exceeded.");
            try
            {
                var options = new BlobDownloadOptions { Conditions = new BlobRequestConditions { IfMatch = blob.Properties.ETag } };
                var download = await container.GetBlobClient(blob.Name).DownloadStreamingAsync(options, ct);
                await using var content = download.Value.Content;
                var entries = await ReadListingAsync(content, ct);
                foreach (var entry in entries)
                {
                    var server = entry["server"]!.AsObject();
                    var key = (server["name"]!.GetValue<string>(), server["version"]!.GetValue<string>());
                    if (listing.TryGetValue(key, out var existing))
                    {
                        if (!TryMerge(existing, entry))
                            logger.LogWarning("Ignoring conflicting MCP server entry in registry import {BlobName}.", blob.Name);
                    }
                    else listing.Add(key, entry);
                }
            }
            catch (RequestFailedException ex) when (ex.ErrorCode == "BlobNotFound" || ex.Status == 412) { }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                logger.LogWarning("Ignoring invalid MCP registry import {BlobName}.", blob.Name);
            }
        }

        var servers = new JsonArray();
        foreach (var entry in listing.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
            .ThenByDescending(pair => pair.Key.Version, StringComparer.Ordinal)) servers.Add(entry.Value.DeepClone());
        return new JsonObject { ["servers"] = servers, ["metadata"] = new JsonObject { ["count"] = servers.Count } };
    }

    private static async Task<JsonObject[]> ReadListingAsync(Stream content, CancellationToken ct)
    {
        var root = await JsonNode.ParseAsync(content, cancellationToken: ct);
        Materialize(root); // Reject duplicate object properties before adding any entries to the aggregate.
        if (root is not JsonObject document || document["servers"] is not JsonArray servers)
            throw new JsonException("Expected an MCP registry listing.");
        foreach (var entry in servers)
        {
            if (entry is not JsonObject item || item["server"] is not JsonObject server ||
                Text(server["name"]) is not { Length: > 0 and <= 200 } || Text(server["version"]) is not { Length: > 0 })
                throw new JsonException("Expected a versioned MCP server entry.");
            if (server["remotes"] is { } node && (node is not JsonArray remotes || remotes.Any(remote =>
                remote is not JsonObject r || Text(r["type"]) is null || Text(r["url"]) is not { } url ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))))
                throw new JsonException("Invalid MCP remote.");
            if (server["_meta"] is JsonObject meta && meta[ProtectedRemotes] is { } marker &&
                (marker is not JsonArray urls || urls.Any(url => Text(url) is null || !Remotes(server).Any(remote => Text(remote["url"]) == Text(url)))))
                throw new JsonException("Invalid protected MCP remote marker.");
        }
        return servers.Cast<JsonObject>().ToArray();
    }

    private static void Materialize(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var property in obj) Materialize(property.Value);
        if (node is JsonArray array) foreach (var item in array) Materialize(item);
    }

    private static bool TryMerge(JsonObject existing, JsonObject added)
    {
        if (JsonNode.DeepEquals(existing, added)) return true;
        if (!JsonNode.DeepEquals(WithoutRemotes(existing), WithoutRemotes(added))) return false;

        var server = existing["server"]!.AsObject();
        var incoming = added["server"]!.AsObject();
        var protectedUrls = Protected(server).ToHashSet(StringComparer.Ordinal);
        var incomingProtected = Protected(incoming).ToHashSet(StringComparer.Ordinal);
        var oauth = OAuthHints(server) ?? new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (url, hint) in OAuthHints(incoming) ?? [])
        {
            if (oauth.TryGetValue(url, out var previousHint) && !JsonNode.DeepEquals(previousHint, hint)) return false;
            oauth[url] = hint;
        }
        var published = Remotes(server).ToList();
        foreach (var remote in Remotes(incoming))
        {
            var url = Text(remote["url"])!;
            var previous = published.FirstOrDefault(item => Text(item["url"]) == url && Text(item["type"]) == Text(remote["type"]));
            if (previous is null) published.Add(remote);
            else if (!JsonNode.DeepEquals(previous, remote) || protectedUrls.Contains(url) != incomingProtected.Contains(url))
                return false;
        }

        server["remotes"] = new JsonArray(published.Select(remote => remote.DeepClone()).ToArray());
        protectedUrls.UnionWith(incomingProtected);
        if (protectedUrls.Count != 0)
        {
            if (server["_meta"] is not JsonObject meta) server["_meta"] = meta = new JsonObject();
            meta[ProtectedRemotes] = new JsonArray(protectedUrls.Order(StringComparer.Ordinal).Select(url => (JsonNode?)JsonValue.Create(url)).ToArray());
        }
        if (oauth.Count != 0)
        {
            if (server["_meta"] is not JsonObject meta) server["_meta"] = meta = new JsonObject();
            if (meta[PublisherProvided] is not JsonObject publisher) meta[PublisherProvided] = publisher = new JsonObject();
            var authentication = oauth.Count == 1 ? oauth.Values.Single().DeepClone().AsObject() : new JsonObject
            {
                ["remotes"] = new JsonArray(oauth.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Value.DeepClone()).ToArray()),
            };
            authentication["type"] = "oauth2";
            authentication["flow"] = "authorization_code";
            publisher["authentication"] = authentication;
        }
        return true;
    }

    private static JsonObject WithoutRemotes(JsonObject item)
    {
        var copy = item.DeepClone().AsObject();
        var server = copy["server"]!.AsObject();
        var hasOAuthHints = OAuthHints(server) is not null;
        server.Remove("remotes");
        if (server["_meta"] is JsonObject meta)
        {
            var stripped = meta.Remove(ProtectedRemotes);
            if (hasOAuthHints && meta[PublisherProvided] is JsonObject publisher)
            {
                stripped = publisher.Remove("authentication") || stripped;
                if (publisher.Count == 0) meta.Remove(PublisherProvided);
            }
            if (stripped && meta.Count == 0) server.Remove("_meta");
        }
        return copy;
    }

    // Only merge our explicitly resource-bound shape. Other publishers' authentication objects remain opaque.
    private static Dictionary<string, JsonObject>? OAuthHints(JsonObject server)
    {
        if (server["_meta"] is not JsonObject meta || meta[PublisherProvided] is not JsonObject publisher ||
            publisher["authentication"] is not JsonObject authentication || Text(authentication["type"]) != "oauth2" ||
            Text(authentication["flow"]) != "authorization_code") return null;
        var remotes = Remotes(server).Where(remote => Text(remote["type"]) == "streamable-http")
            .Select(remote => Text(remote["url"])).ToHashSet(StringComparer.Ordinal);
        var hints = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        bool Add(JsonObject candidate, int count)
        {
            if (candidate.Count != count || Text(candidate["resource"]) is not { } resource || !remotes.Contains(resource) ||
                Text(candidate["resourceMetadataUrl"]) is not { } resourceMetadataUrl || Text(candidate["discoveryUrl"]) is not { } discoveryUrl)
                return false;
            return hints.TryAdd(resource, new JsonObject
            {
                ["resource"] = resource, ["resourceMetadataUrl"] = resourceMetadataUrl, ["discoveryUrl"] = discoveryUrl,
            });
        }
        if (authentication is { Count: 3 } && authentication["remotes"] is JsonArray { Count: > 0 } multiple)
            return multiple.All(node => node is JsonObject hint && Add(hint, 3)) ? hints : null;
        return Add(authentication, 5) ? hints : null;
    }

    private static IEnumerable<JsonObject> Remotes(JsonObject server) => (server["remotes"] as JsonArray)?.OfType<JsonObject>() ?? [];
    private static IEnumerable<string> Protected(JsonObject server) =>
        ((server["_meta"] as JsonObject)?[ProtectedRemotes] as JsonArray)?.Select(Text).OfType<string>() ?? [];
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
