using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Relay.Application;
using Relay.Domain;
using Relay.Infrastructure;
using Relay.Infrastructure.Delivery;
using Shouldly;

namespace Relay.IntegrationTests.Gauntlet;

/// <summary>
/// Input that tries to add recipients or headers. Checked at the far end: what a real SMTP server
/// received has exactly the recipients and headers that were asked for.
/// </summary>
[Collection(RelayTestGroup.Name)]
public class InjectionAttacks(RelayFixture fixture)
{
    [Theory]
    [InlineData("to@example.test\r\nBcc: spy@evil.test")]
    [InlineData("to@example.test\nBcc: spy@evil.test")]
    [InlineData("to@example.test, spy@evil.test")]
    [InlineData("to@example.test; spy@evil.test")]
    [InlineData("Boss <to@example.test>")]
    [InlineData("<spy@evil.test>")]
    public async Task Extra_recipients_in_an_address_are_refused(string address)
    {
        var tenant = await fixture.CreateTenantAsync();
        foreach (object body in new object[]
        {
            new { to = new[] { address }, subject = "s", text = "t" },
            new { to = new[] { "to@example.test" }, cc = new[] { address }, subject = "s", text = "t" },
            new { to = new[] { "to@example.test" }, bcc = new[] { address }, subject = "s", text = "t" },
            new { to = new[] { "to@example.test" }, from = address, subject = "s", text = "t" },
        })
        {
            (await tenant.Http.PostAsJsonAsync("/v1/messages", body)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"{body}");
        }
    }

    [Fact]
    public async Task Odd_but_valid_input_reaches_only_the_recipient_that_was_named()
    {
        // Valid under RFC 5321/6531, and each one has misled a mail program that parsed it loosely.
        string[] addresses = ["\"spy@evil.test\"@example.test", "\"a,spy\"@example.test", "\"a b\"@example.test", "用户@example.test", "to@bücher.test"];
        // U+2028 is a line break to JavaScript but not a control character, so it passes validation.
        const string Subject = "Hi\u2028Bcc: spy@evil.test";
        const string Html = "<script>alert(1)</script>\r\n.\r\nMAIL FROM:<spy@evil.test>";
        await using var h = await DeliveryHarness.CreateAsync(fixture, new DeliveryOptions(), s => s.AddRelayProviders([new()
        {
            Name = "mailpit",
            Type = ProviderType.Smtp,
            Smtp = new SmtpSettings { Host = fixture.MailpitHost, Port = fixture.MailpitSmtpPort, Security = SmtpSecurity.None },
        }]), fakeTime: false);
        using var inbox = new HttpClient { BaseAddress = fixture.MailpitApi };

        foreach (var address in addresses)
        {
            var id = await h.AcceptAsync(Subject, address, Html);
            await h.Engine.RunOnceAsync(default);

            var (message, _) = await h.LoadAsync(id);
            message.Status.ShouldBe(MessageStatus.Sent, address);
            var received = await FindAsync(inbox, message.InternetMessageId);
            // Mailpit lists an envelope recipient under Bcc when its spelling differs from the header (quotes,
            // punycode), so compare who was mailed, not under which heading.
            string[] mailed = [.. new[] { "To", "Cc", "Bcc" }
                .SelectMany(field => received.GetProperty(field).EnumerateArray())
                .Select(r => Canonical(r.GetProperty("Address").GetString()!)).Distinct()];
            mailed.ShouldBe([Canonical(address)]);
            received.GetProperty("Subject").GetString().ShouldBe(Subject);
            received.GetProperty("HTML").GetString()!.ShouldContain("MAIL FROM", customMessage: "the body must arrive as text, not end the message early");
        }
    }

    private static string Canonical(string address)
    {
        var at = address.LastIndexOf('@');
        return address[..(at + 1)] + new IdnMapping().GetAscii(address[(at + 1)..]);
    }

    private static async Task<JsonElement> FindAsync(HttpClient inbox, string messageId)
    {
        using var search = JsonDocument.Parse(await inbox.GetStringAsync(
            $"api/v1/search?query={Uri.EscapeDataString($"message-id:\"{messageId.Trim('<', '>')}\"")}"));
        var id = search.RootElement.GetProperty("messages").EnumerateArray().ShouldHaveSingleItem().GetProperty("ID").GetString();
        using var message = JsonDocument.Parse(await inbox.GetStringAsync($"api/v1/message/{id}"));
        return message.RootElement.Clone();
    }
}
