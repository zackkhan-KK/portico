// W2.2 round 4 (W6's bin/count-probe.sh): the app writes the two settings the e2e specs rely on to its own log at startup, so the probe can verify them against what the
// specs count instead of trusting that the runner and the app agree: "Attachments:RootPath=<dir>" and "Intake:BodyDeadlineSeconds=<n>".
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round4StartupLogTests(PorticoFixture fx)
{
    [Fact]
    public void The_host_logs_its_attachment_root_and_its_body_deadline_in_the_form_the_count_probe_reads()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Intake:BodyDeadlineSeconds"] = "17" });
        host.CreateClient();

        var logs = host.CapturedLogs();
        var root = host.Services.GetRequiredService<IAttachmentStore>().Root;

        Assert.Contains(logs, l => l.Contains($"Attachments:RootPath={root} ") || l.Contains($"Attachments:RootPath={root}\n") || Regex.IsMatch(l, "Attachments:RootPath=" + Regex.Escape(root) + @"(\s|$)"));
        Assert.Contains(logs, l => Regex.IsMatch(l, @"Intake:BodyDeadlineSeconds=17(\s|$)"));
    }

    [Fact]
    public void Without_a_configured_deadline_the_log_says_the_default_300()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        host.CreateClient();

        Assert.Contains(host.CapturedLogs(), l => Regex.IsMatch(l, @"Intake:BodyDeadlineSeconds=300(\s|$)"));
    }
}
