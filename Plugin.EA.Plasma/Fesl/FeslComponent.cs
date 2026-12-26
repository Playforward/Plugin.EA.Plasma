using Plugin.EA.DirtySdk;
using Plugin.EA.DirtySdk.Accounts;
using Plugin.EA.Plasma.Accounts;
using Plugin.EA.Plasma.Packet;
using System.Globalization;

namespace Plugin.EA.Plasma.Fesl;

/// <summary>
/// The FESL ("Plasma") service over ProtoSSL: the opening handshake, PS3 login,
/// personas, entitlements, terms, ping sites, telemetry, stats and presence.
/// Transactions are named by the <c>TXN</c> field; the reply keeps the request's
/// packet type (<c>fsys</c>/<c>acct</c>/<c>rank</c>/<c>pres</c>/…) and id. Field
/// names are grounded in the BC2 EBOOT; values come from the session and title
/// data, never hard-coded per scenario. Tags: [S] EBOOT string, [A] what two
/// community servers for the same protocol agree on, [guess].
/// </summary>
public sealed class FeslComponent(EaPlasmaTitle title, PlasmaAccountStore accounts)
{
    /// <summary>More keys in one request than any game asks for.</summary>
    private const int MaxKeys = 2000;

    private readonly EaPlasmaTitle _title = title;

    /// <summary>The session, once login has created one. Theater reuses it via the login key.</summary>
    public EaSession? Session { get; private set; }

    public IEnumerable<PlasmaPacket> Handle(PlasmaPacket request, string publicHost)
    {
        return request.Txn switch
        {
            "Hello" => [Hello(request, publicHost)],
            "MemCheck" => [MemCheckAck(request)],
            "Ping" => [Ack(request)],
            "GetPingSites" => [GetPingSites(request, publicHost)],
            "NuGetTos" => [GetTos(request)],
            "NuPS3Login" or "NuPS3AddAccount" => [Login(request)],
            "NuGetPersonas" => [GetPersonas(request)],
            "NuLoginPersona" => [LoginPersona(request)],
            "NuGetEntitlements" => [GetEntitlements(request)],
            "GetTelemetryToken" => [GetTelemetryToken(request, publicHost)],
            "PresenceSubscribe" => [Ack(request)],
            "GetStats" or "GetStatsForOwners" => [GetStats(request)],
            "UpdateStats" => [UpdateStats(request)],
            "GetAssociations" => [GetAssociations(request)],
            "Goodbye" => Goodbye(request),
            _ => [Ack(request)],
        };
    }

    private PlasmaPacket Hello(PlasmaPacket request, string publicHost)
    {
        string theaterHost = string.IsNullOrEmpty(_title.TheaterHost) ? publicHost : _title.TheaterHost;
        string messengerHost = string.IsNullOrEmpty(_title.MessengerHost) ? publicHost : _title.MessengerHost;

        return request.Reply(new Dictionary<string, string>
        {
            ["TXN"] = "Hello",
            ["domainPartition.domain"] = "ps3",              // [S domainPartition.domain]
            ["domainPartition.subDomain"] = _title.Sku,       // [S domainPartition.subDomain]
            ["curTime"] = DateTimeOffset.UtcNow.ToString("MMM-dd-yyyy HH:mm:ss 'UTC'"),
            ["activityTimeoutSecs"] = "240",                  // [guess]
            ["theaterIp"] = theaterHost,                      // [S theaterIp]
            ["theaterPort"] = _title.TheaterPort.ToString(),  // [S theaterPort]
            ["messengerIp"] = messengerHost,                  // [S messengerIp]
            ["messengerPort"] = _title.MessengerPort.ToString(),
        });
    }

    // The server normally initiates MemCheck as a keep-alive; when the client echoes one we just acknowledge.
    private static PlasmaPacket MemCheckAck(PlasmaPacket request) =>
        request.Reply(new Dictionary<string, string> { ["TXN"] = "MemCheck" });

    private PlasmaPacket GetPingSites(PlasmaPacket request, string publicHost)
    {
        // QoS ping sites. One site (this server) for now; the list is data-driven, not a fixed scenario.
        var fields = new Dictionary<string, string>
        {
            ["TXN"] = "GetPingSites",
            ["minPingSitesToPing"] = "1",                     // [S minPingSitesToPing]
        };
        PlasmaFields.SetList(fields, "pingSite", []);
        fields["pingSite.[]"] = "1";
        fields["pingSite.0.addr"] = publicHost;
        fields["pingSite.0.type"] = "0";                      // [guess] QoS probe type
        fields["pingSite.0.name"] = "eu1";                    // [guess] region label
        return request.Reply(fields);
    }

    private PlasmaPacket GetTos(PlasmaPacket request)
    {
        // Terms of service: served from the title's ea/tos.txt if present, else a minimal placeholder.
        string path = Path.Combine(_title.Directory, "tos.txt");
        string tos = File.Exists(path) ? File.ReadAllText(path) : "Terms of service unavailable.";
        return request.Reply(new Dictionary<string, string>
        {
            ["TXN"] = "NuGetTos",
            ["version"] = "1.0",                              // [guess] confirm the version the client expects
            ["tos"] = tos,
        });
    }

    private PlasmaPacket Login(PlasmaPacket request)
    {
        // The NP ticket says who signs in; its signature is not checked. The session is what Theater pairs with.
        string name = TicketOf(request)?.OnlineId ?? request["name"] ?? request["nuid"] ?? request["consoleId"] ?? "player";
        EaAccount account = accounts.SignIn(_title.Descriptor.TitleId, name, origin: "ps3-ticket");
        Session = DirtySdkRuntime.Accounts.OpenSession(account, _title.Descriptor.TitleId);

        return request.Reply(new Dictionary<string, string>
        {
            ["TXN"] = request.Txn,
            ["nuid"] = account.Name,                          // [S nuid]
            ["lkey"] = Session.LoginKey,                      // [S lkey]
            ["profileId"] = account.Id.ToString(),
            ["userId"] = account.Id.ToString(),
        });
    }

    /// <summary><c>ticket=$&lt;hex&gt;</c> [A].</summary>
    private static NpTicket? TicketOf(PlasmaPacket request)
    {
        try { return request["ticket"] is { } text ? NpTicket.Parse(Convert.FromHexString(text.AsSpan().TrimStart('$'))) : null; }
        catch (FormatException) { return null; }
    }

    private PlasmaPacket GetPersonas(PlasmaPacket request)
    {
        EaAccount? account = Session?.Account;
        var names = account?.Personas.Select(p => p.Name).ToList() ?? [];
        var fields = new Dictionary<string, string> { ["TXN"] = "NuGetPersonas" };
        PlasmaFields.SetList(fields, "personas", names);
        return request.Reply(fields);
    }

    private PlasmaPacket LoginPersona(PlasmaPacket request)
    {
        string wanted = request["name"] ?? request["personaName"] ?? "";
        EaPersona? persona = Session?.Account.Personas.FirstOrDefault(p =>
            string.Equals(p.Name, wanted, StringComparison.Ordinal)) ?? Session?.Account.Personas.FirstOrDefault();
        if (Session is not null)
            Session.Persona = persona;

        return request.Reply(new Dictionary<string, string>
        {
            ["TXN"] = "NuLoginPersona",
            ["lkey"] = Session?.LoginKey ?? "",
            ["profileId"] = persona?.Id.ToString() ?? "0",
            ["userId"] = Session?.Account.Id.ToString() ?? "0",
            ["personaName"] = persona?.Name ?? "",            // [S personaName]
        });
    }

    private PlasmaPacket GetEntitlements(PlasmaPacket request)
    {
        // Entitlements the game checks (base game, DLC). Tags come from title data, not invented here.
        var fields = new Dictionary<string, string> { ["TXN"] = "NuGetEntitlements" };
        fields["entitlements.[]"] = _title.Entitlements.Count.ToString();
        for (int i = 0; i < _title.Entitlements.Count; i++)
        {
            fields[$"entitlements.{i}.entitlementTag"] = _title.Entitlements[i];   // [S entitlementTag]
            fields[$"entitlements.{i}.userId"] = Session?.Account.Id.ToString() ?? "0";
            fields[$"entitlements.{i}.status"] = "ACTIVE";                          // [guess]
        }
        return request.Reply(fields);
    }

    private PlasmaPacket GetTelemetryToken(PlasmaPacket request, string publicHost) =>
        request.Reply(new Dictionary<string, string>
        {
            ["TXN"] = "GetTelemetryToken",
            ["telemetryToken"] = Session?.LoginKey ?? "",     // opaque; the client just echoes it to telemetry
            ["enabled"] = "US",                               // [guess]
            ["ip"] = publicHost,
        });

    private PlasmaPacket GetStats(PlasmaPacket request)
    {
        // owner is left out for one's own [A]; owner type 1 is a player, 11 the game as a whole [A], which nobody counts here.
        // A stat that was never written is 0.
        var fields = new Dictionary<string, string> { ["TXN"] = request.Txn };
        int count = (int)Math.Clamp(ParseLong(request["keys.[]"]) ?? 0, 0, MaxKeys);
        long owner = ParseLong(request["owner"]) is { } asked and not 0 ? asked : Session?.Account.Id ?? 0;
        Dictionary<string, double> stats = (ParseLong(request["ownerType"]) ?? 1) == 1 ? accounts.Find(_title.Descriptor.TitleId, owner)?.Stats ?? [] : [];
        fields["stats.[]"] = count.ToString();
        for (int i = 0; i < count; i++)
        {
            string key = request[$"keys.{i}"] ?? "";
            fields[$"stats.{i}.key"] = key;
            fields[$"stats.{i}.value"] = stats.GetValueOrDefault(key).ToString("0.0##########", CultureInfo.InvariantCulture);
        }
        return request.Reply(fields);
    }

    /// <summary>
    /// <c>u.[]</c> owners, each <c>u.0.o</c> (id), <c>u.0.ot</c> (type) and <c>u.0.s.[]</c> stats, each <c>u.0.s.0.k</c> (key),
    /// <c>.ut</c> (<see cref="StatUpdateType"/>) and <c>.v</c> (value) [A]. A player's console may only write its own.
    /// </summary>
    private PlasmaPacket UpdateStats(PlasmaPacket request)
    {
        int owners = (int)Math.Clamp(ParseLong(request["u.[]"]) ?? 0, 0, MaxKeys);
        for (int o = 0; o < owners; o++)
        {
            long owner = ParseLong(request[$"u.{o}.o"]) ?? 0;
            if (Session is null || (owner != Session.Account.Id && Session.Account.Personas.All(p => p.Id != owner)))
            {
                Log.Warning("[ea/fesl] {Title}: {Name} sent stats of {Owner}, who is not them; not kept", _title, Session?.Account.Name ?? "nobody signed in", owner);
                continue;
            }
            List<StatUpdate> updates = [];
            int count = (int)Math.Clamp(ParseLong(request[$"u.{o}.s.[]"]) ?? 0, 0, MaxKeys);
            for (int i = 0; i < count; i++)
                if (request[$"u.{o}.s.{i}.k"] is { } key && double.TryParse(request[$"u.{o}.s.{i}.v"], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    updates.Add(new(key, (StatUpdateType)(ParseLong(request[$"u.{o}.s.{i}.ut"]) ?? 0), value));
            int taken = accounts.UpdateStats(Session.Account.Id, updates);
            Log.Information("[ea/fesl] {Title}: {Name} updated {Taken} of {Count} stats", _title, Session.Account.Name, taken, count);
        }
        return Ack(request);
    }

    private PlasmaPacket GetAssociations(PlasmaPacket request)
    {
        // Friends / mute / recent-players lists; empty until presence is implemented. Type comes from the request.
        var fields = new Dictionary<string, string>
        {
            ["TXN"] = "GetAssociations",
            ["type"] = request["type"] ?? "",                 // [S type]
            ["result.[]"] = "0",
            ["maxListSize"] = "100",                          // [guess]
        };
        return request.Reply(fields);
    }

    private IEnumerable<PlasmaPacket> Goodbye(PlasmaPacket request)
    {
        if (Session is not null)
        {
            DirtySdkRuntime.Accounts.CloseSession(Session.LoginKey);
            accounts.Seen(Session.Account.Id);
        }
        Session = null;
        return [request.Reply(new Dictionary<string, string> { ["TXN"] = "Goodbye" })];
    }

    private static PlasmaPacket Ack(PlasmaPacket request) =>
        request.Reply(new Dictionary<string, string> { ["TXN"] = request.Txn });

    private static long? ParseLong(string? value) =>
        long.TryParse(value, out long result) ? result : null;
}
