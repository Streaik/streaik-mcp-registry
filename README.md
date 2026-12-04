# streaik-mcp-registry

A read-only [MCP](https://modelcontextprotocol.io/) registry backed by Azure Blob Storage. It combines administrator-managed listings into a single server directory at `/v0.1/servers`. The registry lists servers; it does not host them or handle their sign-in.

## Quick start

Put a registry listing with a `servers` array under the `admin/` prefix in your Blob container. Set `Storage__ConnectionString` and, if using a container other than `mcp-registry`, `Storage__Container`.

```bash
dotnet run --project samples/Streaik.Mcp.Registry.NoAuth -- --urls http://localhost:5000
```

Open http://localhost:5000/v0.1/servers to view the listing.


