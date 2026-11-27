// Reads the `data` object of a JSON submission into the (name, value) pairs the validator takes.
//
// JsonElement.GetString() and the property-name reader throw InvalidOperationException on a string
// holding an unpaired surrogate (for example the escape "\ud800"). Left alone, that is a 500 an
// anonymous caller can trigger at will, so it is caught here and reported as a malformed request.
using System.Text.Json;

namespace Portico.Api.Features.Public;

/// <param name="Malformed">The body held text that is not valid Unicode; answer 400, do not look further.</param>
public sealed record JsonRead(List<KeyValuePair<string, string?>> Pairs, List<FieldError> Invalid, bool Malformed);

public static class SubmissionJson
{
    public static JsonRead Read(JsonElement data)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        var invalid = new List<FieldError>();
        try
        {
            foreach (var p in data.EnumerateObject())
            {
                var name = p.Name;
                switch (p.Value.ValueKind)
                {
                    case JsonValueKind.String: pairs.Add(new(name, p.Value.GetString())); break;
                    case JsonValueKind.Number: pairs.Add(new(name, p.Value.GetRawText())); break;
                    case JsonValueKind.True: pairs.Add(new(name, "true")); break;
                    case JsonValueKind.False: pairs.Add(new(name, "false")); break;
                    case JsonValueKind.Null: pairs.Add(new(name, null)); break;
                    default: invalid.Add(new(FormValidator.Clip(name), "Must be a string, number or boolean.")); break;
                }
            }
        }
        catch (InvalidOperationException)
        {
            return new JsonRead([], [], Malformed: true);
        }
        return new JsonRead(pairs, invalid, false);
    }
}
