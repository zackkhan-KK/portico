// A ceiling per business account on /api/business/** and on the account pages' form posts (stub: no ceiling yet).
namespace Portico.Api.Infrastructure.Http;

public sealed class BusinessRequestLimiter(IConfiguration configuration, TimeProvider? clock = null, IHostEnvironment? environment = null)
{
    public bool TryAcquire(Guid accountId, out int retryAfterSeconds) { retryAfterSeconds = 0; return true; }
}
