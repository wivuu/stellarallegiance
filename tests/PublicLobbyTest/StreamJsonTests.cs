using System.Text.Json;
using PublicLobby;
using StellarAllegiance.Shared.Lobby;

static partial class Suite
{
    // Pure logic, no Docker: the SSE feeds and /servers/ws moved from reflection-based JSON to the
    // source-generated contexts in public-lobby/StreamJson.cs. Browsers, launchers and older game
    // servers parse these bytes, so each shape must serialize exactly as the reflection path did:
    // camelCase options for the SSE payloads, default options over the anonymous objects for the
    // outbound socket frames. Inbound frames must still bind case-insensitively.
    static Task RunStreamJsonTestsAsync()
    {
        Console.WriteLine("[stream-json] source-generated SSE + /servers/ws shapes");
        var camel = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var t0 = new DateTimeOffset(2026, 11, 10, 20, 15, 30, TimeSpan.Zero);
        var full = new ServerEntry(
            "sess-1",
            "Carina",
            "carina.example:443",
            t0,
            t0.AddSeconds(42),
            [new IceServer(["stun:stun.example:3478"]), new IceServer(["turn:t.example"], "u", "c")],
            Players: 2,
            MaxPlayers: 32,
            State: "in-progress",
            ProtocolVersion: 45,
            Verified: true,
            GameServerId: Guid.Parse("01a1a7c3-0e84-71fc-93e4-6badaaeda78e"),
            OperatorName: "Op \"quoted\" <tag> é",
            Roster:
            [
                new LobbyRosterEntry("Dev Pilot", 0, true, true, Guid.Parse("01a07d18-b013-7c4a-88a5-59d5a2db62e6")),
                new LobbyRosterEntry("Anon", 1),
            ],
            Protected: true,
            Game: new ListingGame(
                "Kestrel Cross",
                [
                    new ListingSector("Kestrel", 5000f, -1f, 0.25f, 0, 1, 80, 0.4f, 0xFFD9A0, 0x4C5C80, 0x332B24),
                    new ListingSector("Middle", 3600f),
                ],
                [0, 1],
                t0,
                new ListingRules("Conquest", 10_000, Fog: true)
            )
        );
        var bare = new ServerEntry("sess-2", "Vela", null, t0, t0, []);

        Same(
            JsonSerializer.Serialize<object?>(full, camel),
            JsonSerializer.Serialize(full, LobbyStreamJson.Default.ServerEntry),
            "ServerEntry (every field set)"
        );
        Same(
            JsonSerializer.Serialize<object?>(bare, camel),
            JsonSerializer.Serialize(bare, LobbyStreamJson.Default.ServerEntry),
            "ServerEntry (defaults and nulls)"
        );
        Same(
            JsonSerializer.Serialize<object?>(null, camel),
            JsonSerializer.Serialize(null, LobbyStreamJson.Default.ServerEntry),
            "null entry"
        );

        IReadOnlyCollection<ServerEntry> list = [full, bare];
        Same(
            JsonSerializer.Serialize<object?>(list, camel),
            JsonSerializer.Serialize(list, LobbyStreamJson.Default.IReadOnlyCollectionServerEntry),
            "snapshot list"
        );
        IReadOnlyCollection<ServerEntry> none = [];
        Same(
            JsonSerializer.Serialize<object?>(none, camel),
            JsonSerializer.Serialize(none, LobbyStreamJson.Default.IReadOnlyCollectionServerEntry),
            "empty snapshot"
        );

        var strip = PublicServerStrip.From([full, bare], 1); // More = 1: the computed property must come along
        Same(
            JsonSerializer.Serialize<object?>(strip, camel),
            JsonSerializer.Serialize(strip, LobbyStreamJson.Default.PublicServerStrip),
            "public strip (with More)"
        );

        Same(
            JsonSerializer.Serialize<object?>(new { version = "0.0.20" }, camel),
            JsonSerializer.Serialize(new SseRelease("0.0.20"), LobbyStreamJson.Default.SseRelease),
            "release event"
        );
        Same(
            JsonSerializer.Serialize<object?>(new { version = (string?)null }, camel),
            JsonSerializer.Serialize(new SseRelease(null), LobbyStreamJson.Default.SseRelease),
            "release event (null)"
        );
        Same(
            JsonSerializer.Serialize<object?>(new { sessionId = "sess-1" }, camel),
            JsonSerializer.Serialize(new SseRemoved("sess-1"), LobbyStreamJson.Default.SseRemoved),
            "removed event"
        );

        // Outbound socket frames used to be anonymous objects serialized with DEFAULT options.
        Same(
            JsonSerializer.Serialize<object>(new { type = "ok" }),
            JsonSerializer.Serialize(new WsOkFrame("ok"), LobbyStreamJson.Default.WsOkFrame),
            "ws ok frame"
        );
        Same(
            JsonSerializer.Serialize<object>(
                new
                {
                    type = "offer",
                    ticket = "t1",
                    sdpOffer = "v=0\r\no=- 1 1 IN IP4 0.0.0.0",
                }
            ),
            JsonSerializer.Serialize(
                new WsOfferFrame("offer", "t1", "v=0\r\no=- 1 1 IN IP4 0.0.0.0"),
                LobbyStreamJson.Default.WsOfferFrame
            ),
            "ws offer frame (member order, escaping)"
        );
        Same(
            JsonSerializer.Serialize<object>(new { type = "release", version = "0.0.20" }),
            JsonSerializer.Serialize(new WsReleaseFrame("release", "0.0.20"), LobbyStreamJson.Default.WsReleaseFrame),
            "ws release frame"
        );

        // Inbound: the game server writes PascalCase records (server/Net/ServerJson.cs, default options).
        var auth = JsonSerializer.Deserialize(
            """{"Type":"auth","SessionId":"sess-1","Secret":"s3"}""",
            LobbyWsInboundJson.Default.WsAuthMsg
        );
        Eq(("auth", "sess-1", "s3"), (auth?.Type, auth?.SessionId, auth?.Secret), "inbound auth frame binds PascalCase");
        var upd = JsonSerializer.Deserialize(
            """{"Type":"update","Players":1,"MaxPlayers":32,"State":"lobby","Roster":[{"Name":"Dev Pilot","Team":0,"Ready":true,"Flying":false,"PlayerId":"01a07d18-b013-7c4a-88a5-59d5a2db62e6"}]}""",
            LobbyWsInboundJson.Default.WsServerMsg
        );
        Eq(
            ("update", 1, 32, "lobby"),
            (upd?.Type, upd?.Players, upd?.MaxPlayers, upd?.State),
            "inbound update frame fields"
        );
        Eq(
            new LobbyRosterEntry("Dev Pilot", 0, true, false, Guid.Parse("01a07d18-b013-7c4a-88a5-59d5a2db62e6")),
            upd?.Roster?.Single(),
            "inbound roster entry"
        );
        Eq(null, upd?.Game, "an update without a game says nothing about it");
        var withGame = JsonSerializer.Deserialize(
            """{"type":"update","players":0,"maxPlayers":32,"state":"lobby","roster":[],"game":{"map":"Kestrel Cross","sectors":[{"name":"Kestrel","radius":5000,"x":-1,"y":0,"home":0}],"links":[],"startedAt":null,"rules":{"win":"Conquest","credits":10000,"fog":true,"drones":false}}}""",
            LobbyWsInboundJson.Default.WsServerMsg
        );
        Eq("Kestrel Cross", withGame?.Game?.Map, "inbound update binds the game's map");
        Eq(new ListingSector("Kestrel", 5000f, -1f, 0f, 0), withGame?.Game?.Sectors?.Single(), "…its sectors");
        Eq(new ListingRules("Conquest", 10_000, true), withGame?.Game?.Rules, "…and its rules");
        RunListingGameTests();
        var ping = JsonSerializer.Deserialize("""{"type":"ping"}""", LobbyWsInboundJson.Default.WsServerMsg);
        Eq("ping", ping?.Type, "inbound camelCase still binds (case-insensitive)");
        return Task.CompletedTask;

        // The lobby hands a server's words on to every browser, so it caps them; and it tells browsers only
        // about real changes.
        static void RunListingGameTests()
        {
            Eq(null, ListingGames.Clean(null), "no game in, no game out");
            var rough = ListingGames.Clean(
                new ListingGame(
                    new string('M', 200),
                    [
                        new ListingSector("A\n", float.NaN, 99f, -99f, 7, -4, 1_000_000, 5f, 0xFF112233),
                        new ListingSector("B", 100f, 0.5f),
                        null!,
                    ],
                    [0, 1, 1, 1, 2, 9, 1],
                    Rules: new ListingRules("Conquest", -5)
                )
            );
            Eq(40, rough?.Map?.Length, "map name is capped");
            Eq(
                new ListingSector("A", 1f, 10f, -10f, null, 0, 10_000, 1f, 0x112233),
                rough?.Sectors?[0],
                "a sector's numbers are brought into range"
            );
            Eq(null, rough?.Sectors?[1].X, "half a place is no place");
            Eq("?", rough?.Sectors?[2].Name, "a missing sector keeps its index");
            Eq("0,1", string.Join(',', rough?.Links ?? []), "links to nowhere, to itself and half a link are dropped");
            Eq(0, rough?.Rules?.Credits, "credits are never below zero");
            var huge = ListingGames.Clean(new ListingGame("Big", new ListingSector[500], [0, 1]));
            Eq((true, true), (huge?.Sectors is null, huge?.Links is null), "too large a map keeps only its name");
            string Sides(int count) =>
                string.Join(
                    ',',
                    ListingGames
                        .Clean(new ListingGame("Sides", Teams: [.. Enumerable.Range(0, count).Select(i => $"S{i}")]))
                        ?.Teams
                        ?? ["none"]
                );
            Eq(
                ("none", "S0,S1", "S0,S1,S2,S3,S4,S5", "none"),
                (Sides(1), Sides(2), Sides(6), Sides(7)),
                "a game names two to six sides"
            );
            Eq(
                (5, null),
                (
                    ListingGames.Clean(new ListingGame("Homes", [new ListingSector("A", 1f, Home: 5)]))?.Sectors?[0].Home,
                    ListingGames.Clean(new ListingGame("Homes", [new ListingSector("A", 1f, Home: 6)]))?.Sectors?[0].Home
                ),
                "a sector is home to one of six sides"
            );

            var bus = new LobbyEventBus();
            using var subscription = bus.Subscribe(out var events);
            var registry = new InMemoryServerRegistry([], bus);
            ListingGame Game(string map) => new(map, [new ListingSector("A", 1000f)], []);
            var id = registry
                .Register(new RegisterRequest("Test", 1, null, Game: Game("One")), null, null)!
                .Server.SessionId;
            registry.Heartbeat(id, new HeartbeatRequest());
            Eq("One", registry.Get(id)?.Game?.Map, "an update without a game keeps the known one");
            registry.Heartbeat(id, new HeartbeatRequest(Game: Game("One")));
            registry.Heartbeat(id, new HeartbeatRequest(Game: Game("Two")));
            Eq("Two", registry.Get(id)?.Game?.Map, "a new game replaces it");
            int heard = 0;
            while (events.TryRead(out _))
                heard++;
            Eq(2, heard, "browsers hear of the registration and the real change only");
        }

        static void Same(string reflection, string generated, string what)
        {
            if (reflection == generated)
                Console.WriteLine($"  ok   {what}");
            else
            {
                _failures++;
                Console.WriteLine($"  FAIL {what}:\n       reflection {reflection}\n       generated  {generated}");
            }
        }
    }
}
