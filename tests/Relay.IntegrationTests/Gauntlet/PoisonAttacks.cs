using System.Net;
using System.Net.Http.Json;
using System.Text;
using Shouldly;

namespace Relay.IntegrationTests.Gauntlet;

/// <summary>Requests built to break something. Each one is refused with a 4xx, never a 5xx.</summary>
[Collection(RelayTestGroup.Name)]
public class PoisonAttacks(RelayFixture fixture)
{
    private static object Mail(string text = "Body", string? html = null, string subject = "Poison") =>
        new { to = new[] { "to@example.test" }, subject, text, html };

    [Fact]
    public async Task Nul_characters_are_refused_wherever_text_is_stored()
    {
        var tenant = await fixture.CreateTenantAsync();
        const string Nul = "a\0b";
        (string Path, object Body)[] attacks =
        [
            ("/v1/messages", Mail(text: Nul)),
            ("/v1/messages", Mail(html: Nul)),
            ("/v1/messages", Mail(subject: Nul)),
            ("/v1/messages/bulk", new { recipients = new[] { "to@example.test" }, subject = "s", text = Nul }),
            ("/v1/agent-runs", new { name = Nul, trustedRecipients = new[] { "to@example.test" } }),
            ("/v1/agent-runs", new { trustedRecipients = new[] { "to@example.test" }, policy = new { allowedDomains = new[] { Nul } } }),
        ];

        foreach (var (path, body) in attacks)
        {
            (await tenant.Http.PostAsJsonAsync(path, body)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"{path} {body}");
        }

        (await tenant.Http.GetAsync("/v1/suppressions?after=%00")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await tenant.Http.GetStringAsync("/v1/messages")).ShouldContain("\"items\":[]");
    }

    [Fact]
    public async Task Oversized_and_malformed_requests_are_refused()
    {
        var tenant = await fixture.CreateTenantAsync();
        var crowd = Enumerable.Range(0, 10_000).Select(i => $"u{i}@example.test").ToArray();

        (await tenant.Http.PostAsJsonAsync("/v1/messages", new { to = crowd, subject = "s", text = "t" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await tenant.Http.PostAsJsonAsync("/v1/messages/bulk", new { recipients = crowd, subject = "s", text = "t" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await tenant.Http.PostAsJsonAsync("/v1/messages", Mail(new string('x', 12_000_000)))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        foreach (var json in new[] { "null", "[]", "{", "{\"to\":[null],\"subject\":\"s\",\"text\":\"t\"}", "{\"to\":[\"a@example.test\"],\"subject\":\"s\",\"text\":\"\\ud800\"}" })
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            (await tenant.Http.PostAsync(new Uri("/v1/messages", UriKind.Relative), content)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, json);
        }
    }

    [Theory]
    [InlineData("/v1/messages", HttpStatusCode.Unauthorized, false)]
    [InlineData("/v1/agent/messages", HttpStatusCode.Forbidden, true)]
    [InlineData("/v1/suppressions?after=%00", HttpStatusCode.BadRequest, true)]
    public async Task A_client_that_accepts_no_json_still_gets_the_right_status(string path, HttpStatusCode expected, bool signedIn)
    {
        var client = signedIn ? (await fixture.CreateTenantAsync()).Http : fixture.ClientWithKey(null);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/xml");

        (await client.GetAsync(path)).StatusCode.ShouldBe(expected);
    }

    [Fact]
    public async Task Sandbox_switches_accept_a_missing_list()
    {
        await using var sandbox = new RelayApiFactory(await fixture.CreateFreshDatabaseAsync(),
            new Dictionary<string, string?> { ["Relay:Sandbox:Enabled"] = "true", ["Database:MigrateOnStartup"] = "true" });
        var visitor = sandbox.CreateClient();
        var issued = await visitor.PostAsync(new Uri("/v1/sandbox/demo-key", UriKind.Relative), null);
        var key = (await issued.Content.ReadFromJsonAsync<DemoKey>())!.Key;
        visitor.DefaultRequestHeaders.Authorization = new("Bearer", key);

        var response = await visitor.PutAsJsonAsync("/v1/sandbox/switches", new { downProviders = (string[]?)null, delayMilliseconds = 0, crashRate = 0 });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain("\"downProviders\":[]");
    }

    private sealed record DemoKey(string Key);
}
