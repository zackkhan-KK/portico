using System.Text.Json;

namespace Portico.Api.Features.Public;

// STUB for the red run: passes the stored schema straight through.
public static class PublicFormProjection
{
    public static JsonElement Build(FormSchema schema) => JsonSerializer.Deserialize<JsonElement>(schema.Json);
}
