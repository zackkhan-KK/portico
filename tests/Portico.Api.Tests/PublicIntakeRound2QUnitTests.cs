// Round 2 section Q, unit level (docs/reviews/W2.1-round2.md). No database.
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class PublicIntakeRound2QUnitTests
{
    [Fact]
    public void Q3_the_form_value_count_limit_is_the_one_we_set_not_the_framework_default()
    {
        var services = new ServiceCollection().AddOptions().AddLogging().AddDataProtection().Services;
        services.AddPorticoWeb();

        var limit = services.BuildServiceProvider().GetRequiredService<IOptions<FormOptions>>().Value.ValueCountLimit;

        Assert.Equal(256, limit);
        Assert.Equal(WebServices.FormValueCountLimit, limit);
        Assert.NotEqual(new FormOptions().ValueCountLimit, limit);       // 1024, so a 300-field post is refused only by us
    }
}
