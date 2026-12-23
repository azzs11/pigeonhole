using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Relay.Domain;
using Shouldly;

namespace Relay.IntegrationTests.Gauntlet;

/// <summary>
/// One tenant tries to read or change everything another tenant owns. The list of endpoints comes from
/// the API contract, so a new endpoint fails here until it is attacked too.
/// </summary>
[Collection(RelayTestGroup.Name)]
public class IsolationAttacks(RelayFixture fixture)
{
    /// <summary>Endpoints with nothing of a tenant's to reach: public, or creating something for the caller.</summary>
    private static readonly HashSet<string> NothingToSteal =
    [
        "GET /v1/providers", "GET /v1/sandbox", "POST /v1/sandbox/demo-key", "GET /v1/sandbox/switches", "PUT /v1/sandbox/switches",
        "POST /v1/sandbox/batch", "POST /v1/messages", "POST /v1/messages/bulk", "POST /v1/agent-runs", "POST /v1/agent/messages",
        "POST /v1/agent/approvals", "POST /v1/webhooks/resend", "POST /v1/webhooks/ses",
    ];

    [Fact]
    public async Task No_endpoint_lets_a_tenant_reach_another_tenants_data()
    {
        await using var api = new RelayApiFactory(fixture.ConnectionString, new Dictionary<string, string?> { ["Relay:Sandbox:Enabled"] = "true" });
        var (victimTenant, attackerTenant) = (await fixture.CreateTenantAsync(), await fixture.CreateTenantAsync());
        var victim = Client(api, victimTenant.Key);
        var suppressed = $"gone-{Guid.NewGuid():N}@example.test";

        // What the victim owns: a message, a suppressed address, and an agent run with one sent and one held message.
        var message = await IdAsync(await victim.PostAsJsonAsync("/v1/messages", Mail("victim@example.test")), "id");
        await fixture.WithDbAsync(async db =>
        {
            db.Suppressions.Add(Suppression.Create(Guid.CreateVersion7(), victimTenant.TenantId, suppressed, SuppressionReason.HardBounce, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        });
        var (victimAgent, run) = await StartRunAsync(api, victim);
        var agentMessage = await IdAsync(await victimAgent.PostAsJsonAsync("/v1/agent/messages", Mail("trusted@example.test")), "messageId");
        var approval = await IdAsync(await victimAgent.PostAsJsonAsync("/v1/agent/messages", Mail("stranger@example.test")), "approvalId");
        string[] secrets = [message, agentMessage, approval, run, suppressed];

        var attacker = Client(api, attackerTenant.Key);
        var (attackerAgent, _) = await StartRunAsync(api, attacker);
        // A second run of the victim's own tenant is a stranger to the first run as well.
        var (siblingAgent, _) = await StartRunAsync(api, victim);

        var contract = JsonNode.Parse(await attacker.GetStringAsync("/openapi/v1.json"))!["paths"]!.AsObject();
        foreach (var (path, operations) in contract)
        {
            foreach (var method in operations!.AsObject().Select(o => o.Key.ToUpperInvariant()))
            {
                if (NothingToSteal.Contains($"{method} {path}"))
                {
                    continue;
                }

                var target = path.Replace("{address}", Uri.EscapeDataString(suppressed), StringComparison.Ordinal)
                    .Replace("{runId}", run, StringComparison.Ordinal)
                    .Replace("{id}", path.Contains("approvals", StringComparison.Ordinal) ? approval
                        : path.Contains("/agent/", StringComparison.Ordinal) ? agentMessage : message, StringComparison.Ordinal);
                HttpClient[] attackers = path.StartsWith("/v1/agent/", StringComparison.Ordinal) ? [attackerAgent, siblingAgent] : [attacker];
                foreach (var client in attackers)
                {
                    using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(target, UriKind.Relative));
                    var response = await client.SendAsync(request);
                    var body = await response.Content.ReadAsStringAsync();

                    var what = $"{method} {path} answered {(int)response.StatusCode}";
                    ((int)response.StatusCode).ShouldBeLessThan(500, what);
                    secrets.ShouldAllBe(s => !body.Contains(s, StringComparison.OrdinalIgnoreCase), what);
                    if (path.Contains('{', StringComparison.Ordinal) && path != "/v1/agent-runs/{runId}/audit")
                    {
                        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, what);
                    }
                }
            }
        }

        // Nothing was changed either: still suppressed, still waiting for approval, still not bounced.
        (await victim.GetStringAsync("/v1/suppressions")).ShouldContain(suppressed);
        (await victim.GetStringAsync("/v1/approvals")).ShouldContain(approval);
        await fixture.WithDbAsync(async db =>
            (await db.Messages.SingleAsync(m => m.Id == Guid.Parse(message))).Status.ShouldBe(MessageStatus.Accepted));
    }

    private static object Mail(string to) => new { to = new[] { to }, subject = "Private", text = "For one tenant only." };

    private static HttpClient Client(RelayApiFactory api, string key)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);
        return client;
    }

    private static async Task<(HttpClient Agent, string RunId)> StartRunAsync(RelayApiFactory api, HttpClient owner)
    {
        var response = await owner.PostAsJsonAsync("/v1/agent-runs", new { name = "run", trustedRecipients = new[] { "trusted@example.test" } });
        using var run = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (Client(api, run.RootElement.GetProperty("token").GetString()!), run.RootElement.GetProperty("runId").GetString()!);
    }

    private static async Task<string> IdAsync(HttpResponseMessage response, string property)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty(property).GetString()!;
    }
}
