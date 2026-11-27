// The scan worker as a process of its own. NOT IMPLEMENTED YET: this stub exists so that the tests of the split (ScannerRoleTests) compile and fail first.
using Microsoft.Extensions.Hosting;

namespace Portico.Api.Features.Scanning;

public static class ScannerHost
{
    public static IHost Build(string[] args, IEnumerable<KeyValuePair<string, string?>>? settings = null, string? environment = null) => throw new NotImplementedException();

    public static Task<int> RunAsync(string[] args) => throw new NotImplementedException();
}
