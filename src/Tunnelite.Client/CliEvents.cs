using System.Text.Json.Serialization;

namespace Tunnelite.Client;

internal sealed class CliTunnelEvent
{
    public string Event { get; set; } = "";
    public string? Url { get; set; }
    public string? Subdomain { get; set; }
    public string? Name { get; set; }
    public string? Inspector { get; set; }
}

// Profile files use CliJsonContext, which indents. These events stay one object per line.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CliTunnelEvent))]
internal partial class CliEventJsonContext : JsonSerializerContext;
