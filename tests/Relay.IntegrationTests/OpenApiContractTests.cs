using System.Text.Json.Nodes;
using Shouldly;

namespace Relay.IntegrationTests;

/// <summary>
/// web/openapi/relay.json is the published contract and the source of the dashboard's typed client.
/// The API must still produce exactly that document, so a change to the contract is always a
/// deliberate edit in the diff. Needs no database.
/// </summary>
public sealed class OpenApiContractTests
{
    [Fact]
    public async Task The_api_still_serves_the_committed_contract()
    {
        await using var factory = new RelayApiFactory(
            "Host=unused.invalid", new Dictionary<string, string?> { ["Relay:Sandbox:Enabled"] = "true" });
        using var client = factory.CreateClient();

        var served = Parse(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative)));
        var committed = Parse(await File.ReadAllTextAsync(ContractPath()));

        var changes = Differences(committed, served, "#").Take(20).ToList();
        changes.ShouldBeEmpty("The API contract changed. If that is intended, start the API and run web/scripts/gen-api.sh.");
    }

    private static JsonNode Parse(string json)
    {
        var document = JsonNode.Parse(json)!;
        document.AsObject().Remove("servers"); // the address it happens to be served from
        return document;
    }

    private static IEnumerable<string> Differences(JsonNode? committed, JsonNode? served, string path)
    {
        switch (committed, served)
        {
            case (JsonObject a, JsonObject b):
                foreach (var key in a.Select(p => p.Key).Union(b.Select(p => p.Key)))
                {
                    var at = $"{path}/{key}";
                    if (!b.ContainsKey(key))
                    {
                        yield return $"{at} was removed";
                    }
                    else if (!a.ContainsKey(key))
                    {
                        yield return $"{at} was added";
                    }
                    else
                    {
                        foreach (var difference in Differences(a[key], b[key], at))
                        {
                            yield return difference;
                        }
                    }
                }

                break;
            case (JsonArray a, JsonArray b) when a.Count == b.Count:
                for (var i = 0; i < a.Count; i++)
                {
                    foreach (var difference in Differences(a[i], b[i], $"{path}/{i}"))
                    {
                        yield return difference;
                    }
                }

                break;
            default:
                if (!JsonNode.DeepEquals(committed, served))
                {
                    yield return $"{path} was {committed?.ToJsonString() ?? "null"}, is {served?.ToJsonString() ?? "null"}";
                }

                break;
        }
    }

    private static string ContractPath()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Relay.slnx")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("Relay.slnx not found above the test output.");
        }

        return Path.Combine(folder.FullName, "web", "openapi", "relay.json");
    }
}
