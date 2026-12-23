using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Relay.Application;
using Relay.Domain;
using Relay.Infrastructure;
using Relay.Infrastructure.Delivery;
using Relay.Infrastructure.Observability;
using Relay.Infrastructure.Persistence;

const string Usage = """
    Usage:
      relay db migrate
      relay keys create --tenant <name> [--name <key name>] [--scopes messages:send,messages:read]
      relay keys revoke --prefix <rly_xxxxxxxx>
      relay tenants quota --tenant <name> --daily <recipients per UTC day>
      relay tenants pause --tenant <name> --reason <text>
      relay tenants resume --tenant <name>
      relay messages send-test --tenant <name> --to <address> [--from <address>] [--wait <seconds>]
      relay messages dead --tenant <name> [--limit 50]
      relay messages replay --tenant <name> --id <message id> [--allow-duplicate]
      relay messages replay --tenant <name> --all [--limit 50]
      relay runs create --tenant <name> --trusted a@x.test,b@y.test [--allowed-domains example.com] [--ttl 120]

    Connection string: ConnectionStrings__Relay environment variable, else appsettings.json.
    """;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
var connectionString = builder.Configuration.GetConnectionString("Relay")
    ?? throw new InvalidOperationException("ConnectionStrings:Relay is not configured.");
builder.Services.AddRelayCore(
    connectionString, builder.Configuration.GetSection(MessagingOptions.Section).Get<MessagingOptions>() ?? new MessagingOptions());
using var host = builder.Build();
await using var scope = host.Services.CreateAsyncScope();
var services = scope.ServiceProvider;

// A command-line tool has no background services, so each command that writes times reads the shared clock first.
Task UseDatabaseClockAsync() => services.GetRequiredService<DatabaseClock>().SyncAsync(CancellationToken.None);

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

switch (args)
{
    case ["db", "migrate", ..]:
        await services.GetRequiredService<RelayDbContext>().Database.MigrateAsync();
        Console.WriteLine("Database is up to date.");
        return 0;

    case ["keys", "create", ..] when Option("--tenant") is { } tenant:
        var scopes = Option("--scopes")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? [.. Scopes.All];
        var issued = await services.GetRequiredService<ApiKeyService>()
            .IssueAsync(tenant, Option("--name") ?? "default", scopes, CancellationToken.None);
        Console.WriteLine($"Tenant:  {tenant}");
        Console.WriteLine($"Prefix:  {issued.Key.Prefix}");
        Console.WriteLine($"Scopes:  {string.Join(", ", issued.Key.Scopes)}");
        Console.WriteLine($"API key: {issued.Plaintext}");
        Console.WriteLine("Store this key now. It is not stored and cannot be shown again.");
        return 0;

    case ["keys", "revoke", ..] when Option("--prefix") is { } prefix:
        var revoked = await services.GetRequiredService<ApiKeyService>().RevokeAsync(prefix, CancellationToken.None);
        Console.WriteLine(revoked ? $"Revoked {prefix}." : $"No key with prefix {prefix}.");
        return revoked ? 0 : 1;

    case ["runs", "create", ..] when Option("--tenant") is { } runTenant:
        await UseDatabaseClockAsync();
        var runDb = services.GetRequiredService<RelayDbContext>();
        var owner = await runDb.Tenants.SingleOrDefaultAsync(t => t.Name == runTenant);
        if (owner is null)
        {
            await Console.Error.WriteLineAsync($"No tenant named {runTenant}. Create one with `relay keys create --tenant {runTenant}`.");
            return 1;
        }

        string[] Csv(string name) => Option(name)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var (created, runErrors) = await services.GetRequiredService<Relay.Guard.AgentGuardService>().CreateRunAsync(owner.Id,
            new Relay.Guard.CreateRunRequest
            {
                Name = Option("--name") ?? "cli run",
                TrustedRecipients = Csv("--trusted"),
                Policy = new Relay.Guard.GuardPolicy { AllowedDomains = Csv("--allowed-domains") },
                TtlMinutes = int.TryParse(Option("--ttl"), out var ttl) ? ttl : 120,
            }, CancellationToken.None);
        if (created is null)
        {
            await Console.Error.WriteLineAsync(string.Join("; ", runErrors!.SelectMany(e => e.Value)));
            return 1;
        }

        var mcpProject = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Relay.Mcp"));
        Console.WriteLine($"Run:      {created.Run.Id} (expires {created.Run.ExpiresAt:u})");
        Console.WriteLine($"Token:    {created.Token}");
        Console.WriteLine("Shown once. Add the MCP server to Claude Code with:");
        Console.WriteLine();
        Console.WriteLine($"  claude mcp add relay --env RELAY_URL=http://localhost:5238/ --env RELAY_RUN_TOKEN={created.Token} -- dotnet run --project {mcpProject}");
        return 0;

    case ["messages", var verb, ..] when Option("--tenant") is { } mailTenant && verb is "send-test" or "dead" or "replay":
        await UseDatabaseClockAsync();
        var sender = await services.GetRequiredService<RelayDbContext>().Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Name == mailTenant);
        if (sender is null)
        {
            await Console.Error.WriteLineAsync($"No tenant named {mailTenant}.");
            return 1;
        }

        if (!int.TryParse(Option("--limit") ?? "50", out var limit) || limit is < 1 or > 1000
            || !int.TryParse(Option("--wait") ?? "30", out var wait) || wait is < 0 or > 600)
        {
            await Console.Error.WriteLineAsync("--limit must be 1-1000 and --wait 0-600.");
            return 2;
        }

        switch (verb)
        {
            case "send-test" when Option("--to") is { } to:
                return await SendTestAsync(sender.Id, to, Option("--from"), TimeSpan.FromSeconds(wait));
            case "dead":
                return await ListDeadAsync(sender.Id, limit);
            case "replay" when Guid.TryParse(Option("--id"), out var messageId) && !args.Contains("--all"):
                return await ReplayAsync(sender.Id, messageId, args.Contains("--allow-duplicate"));
            case "replay" when args.Contains("--all") && !args.Contains("--id") && !args.Contains("--allow-duplicate"):
                var all = await services.GetRequiredService<DeadLetterOffice>().ReplayAllAsync(sender.Id, limit, CancellationToken.None);
                Console.WriteLine($"Queued {all.Queued}; left {all.Skipped} that may already have been sent or had moved on.");
                return 0;
            default:
                await Console.Error.WriteLineAsync(Usage);
                return 2;
        }

    case ["tenants", var action, ..] when Option("--tenant") is { } name && action is "quota" or "pause" or "resume":
        await UseDatabaseClockAsync();
        var db = services.GetRequiredService<RelayDbContext>();
        var found = await db.Tenants.SingleOrDefaultAsync(t => t.Name == name);
        if (found is null)
        {
            await Console.Error.WriteLineAsync($"No tenant named {name}.");
            return 1;
        }

        switch (action)
        {
            case "quota" when int.TryParse(Option("--daily"), out var daily):
                found.SetDailyQuota(daily);
                break;
            case "pause":
                found.PauseSending(Option("--reason") ?? "Paused by an operator.", services.GetRequiredService<TimeProvider>().GetUtcNow());
                break;
            case "resume":
                found.ResumeSending();
                break;
            default:
                await Console.Error.WriteLineAsync(Usage);
                return 2;
        }

        await db.SaveChangesAsync();
        Console.WriteLine($"{name}: quota {found.DailyQuota}/day, {(found.IsSendingPaused ? $"paused ({found.PauseReason})" : "sending")}.");
        return 0;

    default:
        await Console.Error.WriteLineAsync(Usage);
        return 2;
}

// Goes through the normal path (validation, quota, outbox, worker), so it tests what a real send uses.
async Task<int> SendTestAsync(Guid tenantId, string to, string? from, TimeSpan wait)
{
    var outcome = await services.GetRequiredService<SendMessageHandler>().HandleAsync(tenantId, new SendMessageRequest
    {
        From = from,
        To = [to],
        Subject = "Pigeonhole test message",
        Text = "If you can read this, Pigeonhole can deliver to this address.",
    }, idempotencyKey: null, CancellationToken.None);
    if (outcome is not SendAccepted accepted)
    {
        await Console.Error.WriteLineAsync(outcome switch
        {
            SendInvalid invalid => string.Join("; ", invalid.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}"))),
            SendSuppressed => "Not accepted: the address is on the suppression list.",
            SendQuotaExceeded => "Not accepted: the tenant's daily quota is used up.",
            SendPaused paused => $"Not accepted: sending is paused ({paused.Reason}).",
            _ => $"Not accepted: {outcome.GetType().Name}.",
        });
        return 1;
    }

    var id = accepted.Message.Id;
    Console.WriteLine($"Accepted {id}. Waiting up to {wait.TotalSeconds:0} s for a worker.");
    var messages = services.GetRequiredService<IMessageRepository>();
    var deadline = DateTimeOffset.UtcNow + wait;
    while (true)
    {
        var message = (await messages.FindAsync(tenantId, id, CancellationToken.None))!;
        var settled = message.Status is not (MessageStatus.Accepted or MessageStatus.Sending);
        if (settled || DateTimeOffset.UtcNow >= deadline)
        {
            var explanation = MessageExplainer.Explain(message);
            Console.WriteLine($"{message.Status}: {explanation.Summary}");
            if (message.Status is MessageStatus.Sent or MessageStatus.Delivered)
            {
                return 0;
            }

            Console.WriteLine(EmailMaskingEnricher.Mask(explanation.Steps[^1].Explanation));
            return 1;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(500));
    }
}

async Task<int> ListDeadAsync(Guid tenantId, int limit)
{
    var letters = await services.GetRequiredService<DeadLetterOffice>().ListAsync(tenantId, limit, CancellationToken.None);
    foreach (var letter in letters)
    {
        // Provider replies often quote the recipient; mask addresses as the logs do.
        Console.WriteLine($"{letter.Id}  {letter.DeadLetteredAt:u}  {letter.Recipients} recipient(s)"
            + $"{(letter.MayHaveBeenSent ? "  MAY HAVE BEEN SENT" : string.Empty)}  {EmailMaskingEnricher.Mask(letter.Reason ?? string.Empty)}");
    }

    Console.WriteLine(letters.Count == limit ? $"First {limit}, oldest first; raise --limit for more." : $"{letters.Count} dead letter(s).");
    return 0;
}

async Task<int> ReplayAsync(Guid tenantId, Guid messageId, bool allowDuplicate)
{
    ReplayResult result;
    try
    {
        result = await services.GetRequiredService<DeadLetterOffice>().ReplayAsync(tenantId, messageId, allowDuplicate, CancellationToken.None);
    }
    catch (DbUpdateConcurrencyException)
    {
        await Console.Error.WriteLineAsync("The message changed while it was being replayed. Look at it again before retrying.");
        return 1;
    }

    var (text, code) = result switch
    {
        ReplayResult.Queued => ($"Queued {messageId}.", 0),
        ReplayResult.NotFound => ("No such message for this tenant.", 1),
        ReplayResult.NotReplayable => ("Not a dead letter, or already back in the queue.", 1),
        ReplayResult.MayHaveBeenSent => ("An earlier attempt may have been sent. Check with the provider first; "
            + "to resend anyway and accept a possible duplicate, add --allow-duplicate.", 1),
        _ => throw new InvalidOperationException($"Unhandled result {result}."),
    };
    await (code == 0 ? Console.Out : Console.Error).WriteLineAsync(text);
    return code;
}
