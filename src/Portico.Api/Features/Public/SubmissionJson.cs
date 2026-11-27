using System.Text.Json;

namespace Portico.Api.Features.Public;

public sealed record JsonRead(List<KeyValuePair<string, string?>> Pairs, List<FieldError> Invalid, bool Malformed);

// STUB for the red run: the round-0 loop, with no protection against a lone surrogate.
public static class SubmissionJson
{
    public static JsonRead Read(JsonElement data)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        var invalid = new List<FieldError>();
        foreach (var p in data.EnumerateObject())
            switch (p.Value.ValueKind)
            {
                case JsonValueKind.String: pairs.Add(new(p.Name, p.Value.GetString())); break;
                case JsonValueKind.Number: pairs.Add(new(p.Name, p.Value.GetRawText())); break;
                case JsonValueKind.True: pairs.Add(new(p.Name, "true")); break;
                case JsonValueKind.False: pairs.Add(new(p.Name, "false")); break;
                case JsonValueKind.Null: pairs.Add(new(p.Name, null)); break;
                default: invalid.Add(new(p.Name, "Must be a string, number or boolean.")); break;
            }
        return new JsonRead(pairs, invalid, false);
    }
}
