// STUB (review round 1): replaced by the allow-listed projection.
using System.Text.Json;

namespace Portico.Api.Features.Public;

public static class PublicFormProjection
{
    public static JsonElement Build(FormSchema schema) => JsonSerializer.Deserialize<JsonElement>(schema.Json);
}
