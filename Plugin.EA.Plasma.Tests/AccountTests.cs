using Plugin.EA.Plasma.Accounts;
using Plugin.EA.Plasma.Fesl;
using Plugin.EA.Plasma.Packet;
using ServerShared.Titles;

namespace Plugin.EA.Plasma.Tests;

public sealed class AccountTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("account-tests").FullName;
    private string File_ => Path.Combine(_dir, "data", "accounts.json");
    private PlasmaAccountStore Open() => new(Path.Combine(_dir, "data"));
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>An NP ticket as RPCN makes one, laid out by hand.</summary>
    internal static byte[] Ticket(string onlineId, ulong user)
    {
        static byte[] Item(ushort type, byte[] content) => [(byte)(type >> 8), (byte)type, (byte)(content.Length >> 8), (byte)content.Length, .. content];
        byte[] id = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(id, user);
        byte[] body = Item(0x3000, [.. Item(8, new byte[20]), .. Item(1, [0, 0, 1, 0]), .. Item(7, new byte[8]), .. Item(7, new byte[8]),
            .. Item(2, id), .. Item(4, System.Text.Encoding.ASCII.GetBytes(onlineId.PadRight(32, '\0'))), .. Item(8, new byte[4])]);
        return [0x21, 0x01, 0, 0, 0, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }

    [Fact]
    public void Tickets_and_what_is_none()
    {
        Assert.Equal(new NpTicket(77, "anna_1"), NpTicket.Parse(Ticket("anna_1", 77)));
        Assert.Equal(new NpTicket(77, "anna_1"), NpTicket.Parse([.. Ticket("anna_1", 77), 1, 2, 3, 4, 5]));
        Assert.Null(NpTicket.Parse(Ticket("<script>", 77)));
        Assert.Null(NpTicket.Parse(Ticket("", 77)));
        byte[] whole = Ticket("anna_1", 77);
        for (int cut = 0; cut < whole.Length; cut++)
            Assert.Null(NpTicket.Parse(whole.AsSpan(0, cut)));
        Random random = new(1);
        for (int i = 0; i < 2000; i++)
        {
            byte[] broken = [.. whole];
            broken[random.Next(8, broken.Length)] = (byte)random.Next(256);
            NpTicket.Parse(broken);     // no exception
        }
    }

    private static readonly EaPlasmaTitle Title = new() { Descriptor = new TitleDescriptor { TitleId = "bad-company-2" }, Sku = "bfbc2-ps3" };

    private static PlasmaPacket Send(FeslComponent fesl, string type, string txn, params (string, string)[] fields) =>
        fesl.Handle(new PlasmaPacket(type, PlasmaTransmission.Request, 1, fields.Append(("TXN", txn)).ToDictionary(f => f.Item1, f => f.Item2)), "h").Single();

    private static FeslComponent SignedIn(PlasmaAccountStore store, string name, ulong user = 7)
    {
        FeslComponent fesl = new(Title, store);
        Send(fesl, "acct", "NuPS3Login", ("ticket", "$" + Convert.ToHexString(Ticket(name, user)).ToLowerInvariant()), ("macAddr", "$001122334455"));
        return fesl;
    }

    private static string[] Stats(FeslComponent fesl, long? owner, params string[] keys)
    {
        PlasmaPacket reply = Send(fesl, "rank", "GetStats", [("keys.[]", $"{keys.Length}"), .. keys.Select((k, i) => ($"keys.{i}", k)), .. owner is { } o ? new[] { ("owner", $"{o}"), ("ownerType", "1") } : []]);
        return [.. keys.Select((_, i) => reply[$"stats.{i}.value"]!)];
    }

    [Fact]
    public void The_same_player_after_a_restart()
    {
        long id, persona;
        using (PlasmaAccountStore store = Open())
        {
            FeslComponent fesl = SignedIn(store, "anna");
            SignedIn(store, "bo", 8);
            (id, persona) = (fesl.Session!.Account.Id, fesl.Session.Account.Personas.Single().Id);
            Assert.Equal("anna", Send(fesl, "acct", "NuGetPersonas")["personas.0"]);
        }
        Assert.DoesNotContain("001122334455", File.ReadAllText(File_));
        using (PlasmaAccountStore store = Open())
        {
            Assert.Equal(2, store.Count);
            FeslComponent fesl = SignedIn(store, "ANNA");      // the case does not matter
            Assert.Equal((id, persona, "anna"), (fesl.Session!.Account.Id, fesl.Session.Account.Personas.Single().Id, fesl.Session.Account.Name));
            Assert.Equal(id + 2, SignedIn(store, "cy", 9).Session!.Account.Id);
            PlasmaAccount kept = store.Find("bad-company-2", id)!;
            Assert.Equal((2, "bad-company-2"), (kept.SignIns, kept.TitleId));
            Assert.InRange(kept.LastSeenUtc, kept.CreatedUtc, DateTime.UtcNow);
        }
    }

    [Fact]
    public void Signed_in_twice_is_one_account_with_two_sessions()
    {
        using PlasmaAccountStore store = Open();
        FeslComponent one = SignedIn(store, "anna"), two = SignedIn(store, "anna");
        Assert.Equal(one.Session!.Account.Id, two.Session!.Account.Id);
        Assert.NotEqual(one.Session.LoginKey, two.Session.LoginKey);
        Assert.Equal(1, store.Count);
        Assert.Equal(2, store.Find("bad-company-2", one.Session.Account.Id)!.SignIns);
        store.SignIn("another-game", "anna", "test");
        Assert.Equal(2, store.Count);
    }

    [Fact]
    public void Stats_are_kept_and_only_ones_own_can_be_written()
    {
        long id;
        using (PlasmaAccountStore store = Open())
        {
            FeslComponent fesl = SignedIn(store, "anna");
            long persona = fesl.Session!.Account.Personas[0].Id;
            id = fesl.Session.Account.Id;
            Assert.Equal(["0.0", "0.0"], Stats(fesl, null, "score", "kills"));
            (string, string)[] Update(long owner, params (string Key, int Type, string Value)[] s) =>
                [("u.[]", "1"), ("u.0.o", $"{owner}"), ("u.0.ot", "1"), ("u.0.s.[]", $"{s.Length}"), .. s.SelectMany((x, i) => new[] { ($"u.0.s.{i}.k", x.Key), ($"u.0.s.{i}.ut", $"{x.Type}"), ($"u.0.s.{i}.t", ""), ($"u.0.s.{i}.v", x.Value) })];
            Assert.Equal("UpdateStats", Send(fesl, "rank", "UpdateStats", Update(persona, ("score", 0, "100"), ("kills", 3, "4.0000"), ("best", 1, "9"), ("low", 2, "-2"), ("ammo", 4, "3"))).Txn);
            Send(fesl, "rank", "UpdateStats", Update(id, ("score", 0, "150.5"), ("kills", 3, "2"), ("best", 1, "5"), ("low", 2, "1"), ("ammo", 4, "1"), ("bad", 0, "NaN"), ("worse", 0, "x"), ("", 0, "1")));
            Assert.Equal(["150.5", "6.0", "9.0", "-2.0", "-4.0", "0.0"], Stats(fesl, null, "score", "kills", "best", "low", "ammo", "bad"));

            FeslComponent other = SignedIn(store, "bo", 8);
            Send(other, "rank", "UpdateStats", Update(id, ("score", 0, "1")));
            Assert.Equal(["150.5"], Stats(other, persona, "score"));      // seen by others, and unchanged
            Send(new FeslComponent(Title, store), "rank", "UpdateStats", Update(id, ("score", 0, "2")));
            Send(fesl, "rank", "UpdateStats", ("u.[]", "2147483647"), ("u.0.s.[]", "99999999999"));
        }
        using PlasmaAccountStore again = Open();
        Assert.Equal(["150.5", "6.0"], Stats(SignedIn(again, "anna"), id, "score", "kills"));
    }

    [Fact]
    public void A_file_does_not_grow_without_end()
    {
        using PlasmaAccountStore store = Open();
        long id = store.SignIn("t", "anna", "test").Id;
        Assert.Equal(PlasmaAccountStore.MaxStats, store.UpdateStats(id, Enumerable.Range(0, PlasmaAccountStore.MaxStats + 50).Select(i => new StatUpdate($"k{i}", StatUpdateType.Set, i))));
        Assert.Equal(1, store.UpdateStats(id, [new("k1", StatUpdateType.Set, 5), new(new string('x', 64), StatUpdateType.Set, 5)]));
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_put_aside_and_not_lost()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        File.WriteAllText(File_, "{ not a list");
        using (var store = Open())
        {
            Assert.Equal(0, store.Count);
            store.SignIn("t", "anna", "test");
        }
        Assert.Equal("{ not a list", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(File_)!, "*unreadable*"))));
        using var again = Open();
        Assert.Equal(1, again.Count);
    }

    [Fact]
    public async Task A_change_is_written_without_being_asked_for()
    {
        using var store = Open();
        store.SignIn("t", "anna", "test");
        for (int i = 0; i < 100 && !File.Exists(File_); i++)
            await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Contains("anna", File.ReadAllText(File_));
        Assert.False(File.Exists(File_ + ".tmp"));
    }

    [Fact]
    public void Many_at_once()
    {
        using (var store = Open())
        {
            Parallel.For(0, 400, i =>
            {
                store.UpdateStats(store.SignIn("t", $"p{i % 20}", "test").Id, [new("n", StatUpdateType.Add, 1)]);
                if (i % 50 == 0) store.Flush();
            });
            Assert.Equal(20, store.Count);
        }
        using var again = Open();
        Assert.Equal(20, again.Count);
        Assert.All(Enumerable.Range(1, 20), i => Assert.Equal((20, 20.0), again.Find("t", 1_000_000 + i) is { } a ? (a.SignIns, a.Stats["n"]) : default));
    }
}
