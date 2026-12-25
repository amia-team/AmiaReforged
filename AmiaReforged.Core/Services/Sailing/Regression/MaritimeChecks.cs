#if SAILING_REGRESSION
using System.Text.Json;
using AmiaReforged.Core.Models.Sailing;
using AmiaReforged.Core.Services.Sailing;
using Microsoft.EntityFrameworkCore;

static class MaritimeChecks
{
    sealed class Wallet : IMaritimeWallet
    {
        public string Account { get; init; } = "account-A";
        public string Character { get; init; } = "character-A";
        public long Gold { get; set; } = 5000;
        public bool IsValid { get; set; } = true;
        public int Calls;
        public bool ThrowAfterPayment;
        public string? Receipt { get; set; }
        public void ChangeGold(int delta, string? receipt = null)
        {
            if (!IsValid || Gold + delta < 0 || Gold + delta > uint.MaxValue) throw new InvalidOperationException("Invalid wallet.");
            Calls++; Gold += delta;
            if (ThrowAfterPayment) throw new InvalidOperationException("Ambiguous native result.");
            Receipt = receipt;
        }
    }
    sealed class Fixture : IDisposable
    {
        public readonly string Directory;
        public readonly MaritimeOptions Options = SmallMarkets();
        public readonly ShipRegistryService Registry = new();
        public readonly SailingFileStore Files;
        public readonly MaritimeLedgerService Ledger;
        public readonly ShipState Ship;
        public readonly SailingPersistenceContextFactory Factory;
        public Fixture(string? directory = null, SailingPersistenceBackend backend = SailingPersistenceBackend.Files)
        {
            Directory = directory ?? Path.Combine(Path.GetTempPath(), "amia-maritime-" + Guid.NewGuid().ToString("N"));
            var persistence = new ShipPersistenceOptions { Backend = backend, DataDirectory = Directory };
            Files = new(persistence);
            Factory = SailingPersistenceContextFactory.ForOptions(new DbContextOptionsBuilder<SailingPersistenceDbContext>()
                .UseInMemoryDatabase("maritime-" + Guid.NewGuid().ToString("N")).Options);
            Ledger = new(persistence, Files, Factory, Options);
            Ship = new() { ShipId = "test-cutter", ShipName = "Test Cutter", DefinitionId = CutterRentalFleet.DefinitionId, AllowsWeapons = false,
                WeaponResRef = "", DeckAreaResRef = "test_cut_deck", AreaResRef = "ship_ocean1",
                IsStored = true, StoredPortId = "southport", RentalPoolId = "southport", CargoCapacity = 50 };
            Registry.Register(Ship);
        }
        public Task Initialize() => Ledger.InitializeAsync(Registry, new IslandService());
        public void Dispose() { if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true); }
    }
    /// <summary>Fishing holds nothing up, old rentals are trimmed, and movement saves are spaced out.</summary>
    static async Task Performance(Action<bool, string> check)
    {
        using var f = new Fixture(); await f.Initialize();
        var saving = new TaskCompletionSource(); var release = new TaskCompletionSource();
        f.Ledger.SaveOverride = async s => { saving.TrySetResult(); await release.Task; await f.Files.SaveEconomy(s); };
        Task<MaritimeResult> Catch() => f.Ledger.ExecuteAsync([f.Ship], s => { MaritimeMarketEngine.AddCargo(s.Vessels[f.Ship.ShipId], "marlin", 1); return 0; },
            () => true, kind: "fishing", waitForGate: true, reserveShips: false);
        var fish = Catch(); await saving.Task;
        check(!f.Ship.IsEconomyBusy, "A catch being saved leaves its ship free to dock, set a course and be saved.");
        var trade = f.Ledger.ExecuteAsync([f.Ship], s => { MaritimeMarketEngine.AddCargo(s.Vessels[f.Ship.ShipId], "timber", 2); return 0; }, () => true);
        check(!trade.IsCompleted, "A trade made while a catch is saving waits instead of being refused.");
        release.SetResult();
        check((await fish).Success && (await trade).Success && f.Ship.Cargo.Single(c => c.ItemId == "marlin").Quantity == 1 &&
            f.Ship.Cargo.Single(c => c.ItemId == "timber").Quantity == 2, "Both the catch and the trade are kept.");
        f.Ledger.SaveOverride = null;

        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); var state = f.Ledger.Snapshot();
        ShipRentalRecord Old(int day, string ship, ShipRentalStatus status = ShipRentalStatus.Returned) => new() { ShipId = ship, RenterAccount = "a", PayerCharacter = "c",
            PortId = "southport", Status = status, StartedAt = start.AddDays(day), ReturnedAt = start.AddDays(day) };
        var oldOpen = Old(0, "open-ship", ShipRentalStatus.Active); var lastOfShip = Old(1, "rare-ship"); var unpaid = Old(2, "busy-ship");
        state.Rentals.AddRange([oldOpen, lastOfShip, unpaid]);
        for (int i = 0; i < 300; i++) state.Rentals.Add(Old(10 + i, "busy-ship"));
        state.PendingMoney.Add(new() { Account = "a", Character = "c", Kind = "rental-return", ShipId = "busy-ship", RentalId = unpaid.RentalId, GoldDelta = 1, BeforeGold = 1, AfterGold = 2 });
        var newest = state.Rentals.TakeLast(100).Select(r => r.RentalId).ToArray();
        MaritimeMarketEngine.TrimRentals(state); MaritimeMarketEngine.Validate(state);
        check(state.Rentals.Count == 103 && newest.All(id => state.Rentals.Any(r => r.RentalId == id)) &&
            new[] { oldOpen, lastOfShip, unpaid }.All(state.Rentals.Contains),
            "The newest 100 finished rentals are kept, plus open ones, unsettled ones and each ship's latest.");
        MaritimeMarketEngine.TrimRentals(state); check(state.Rentals.Count == 103, "Trimming again removes nothing more.");
        await f.Ledger.ExecuteAsync([f.Ship], s => { for (int i = 0; i < 150; i++) s.Rentals.Add(Old(i, "busy-ship")); return 0; }, () => true);
        check(f.Ledger.Snapshot().Rentals.Count == 100, "Any economy change trims the saved record.");
        check(f.Ledger.MarketSnapshot() is { Rentals.Count: 0, Vessels.Count: 0, Markets.Count: 2 } && f.Ledger.IslandOfMarket("driftwood") == "driftwood_isle" &&
            f.Ledger.MarketOnIsland("driftwood_isle") == "driftwood" && f.Ledger.IslandOfMarket("nowhere") == null, "Trade windows and range checks read only the markets.");
        f.Ledger.MarketSnapshot().Markets["southport"].Treasury = 1;
        check(f.Ledger.Snapshot().Markets["southport"].Treasury != 1, "The market copy cannot change the live economy.");

        var timer = new MovementSaveTimer(); var ship = f.Ship; int saves = 0;
        for (int s = 0; s < 60; s++) { timer.Moved(ship, start.AddSeconds(s)); if (timer.TakeDue(ship, start.AddSeconds(s))) saves++; }
        check(saves == 3, $"A minute of sailing saves every 15 seconds, not every second ({saves}).");
        var stopped = start.AddMinutes(5); timer.TakeDue(ship, stopped); timer.Moved(ship, stopped);
        check(!timer.TakeDue(ship, stopped.AddSeconds(14)), "Not before 15 seconds.");
        ship.IsDocking = true; check(!timer.TakeDue(ship, stopped.AddSeconds(15)), "A ship that cannot be saved yet waits."); ship.IsDocking = false;
        check(timer.TakeDue(ship, stopped.AddSeconds(16)) && !timer.TakeDue(ship, stopped.AddSeconds(60)), "A ship that has stopped still has its last position saved, once.");
    }
    static ShipRentalRecord Agreement(Fixture f, Wallet wallet) => new() { ShipId = f.Ship.ShipId,
        RenterAccount = wallet.Account, PayerCharacter = wallet.Character, PortId = "southport", Fee = 100, Deposit = 200,
        DamageRate = 2, CheckoutHull = f.Ship.Hull, Status = ShipRentalStatus.CheckoutPending };
    static async Task<MaritimeResult> Reserve(Fixture f, ShipRentalRecord record) => await f.Ledger.ExecuteAsync([f.Ship],
        state => ShipRentalRules.Reserve(state, f.Ship, record), () => true, kind: "rental-reserve");
    static async Task<MaritimeResult> Activate(Fixture f, ShipRentalRecord record, Wallet wallet) => await f.Ledger.ExecuteAsync([f.Ship],
        state => ShipRentalRules.Activate(state, record.RentalId, wallet.Account, DateTime.UtcNow), () => wallet.IsValid, wallet, "rental-checkout", record.RentalId);
    static bool Throws(Action action) { try { action(); return false; } catch (InvalidOperationException) { return true; } }
    public static async Task Run(Action<bool, string> check)
    {
        using var f = new Fixture(); await f.Initialize();
        check(f.Ledger.Ready && !f.Ledger.HasRecovery, "Fresh maritime store initializes validated markets and vessel economics.");
        // check(!f.Options.RentalsEnabled, "Paid rentals are opt-in until live transfer/resource validation; communal fleet is preserved by default.");
        check(f.Options.RentalsEnabled == (Environment.GetEnvironmentVariable("AMIA_SAILING_RENTALS_ENABLED") != "false"),
            "Paid rentals are on by default unless AMIA_SAILING_RENTALS_ENABLED is false.");
        var state = f.Ledger.Snapshot();
        check(state.Markets.Count == 2 && state.Markets["driftwood"].IslandId == "driftwood_isle", "Only verified configured markets are seeded, with explicit storage-island mapping.");
        check(MaritimeMarketEngine.Prices(state.Markets["southport"].Goods["grain"]).Buy == 8 &&
            MaritimeMarketEngine.Prices(state.Markets["southport"].Goods["timber"]).Sell == 18 &&
            MaritimeMarketEngine.Prices(state.Markets["driftwood"].Goods["timber"]).Buy == 10 &&
            MaritimeMarketEngine.Prices(state.Markets["driftwood"].Goods["grain"]).Sell == 15, "Initial supplier and destination prices preserve existing route trade prices.");
        foreach (var g in state.Markets.Values.SelectMany(m => m.Goods.Values))
            foreach (int testedStock in new[] { 0, g.TargetStock, g.MaximumStock })
            {
                var p = MaritimeMarketEngine.Prices(g, testedStock);
                check(p.Sell >= g.Floor && p.Buy <= g.Ceiling && p.Buy - p.Sell == g.Spread, "All configured price extremes retain bounded, positive spreads.");
            }
        DateTime now = DateTime.UtcNow;
        var adjusted = MaritimeMarketEngine.Copy(state.Markets["southport"]);
        adjusted.AdjustedAt = now.AddDays(-10); MaritimeMarketEngine.Adjust(adjusted, now, 300);
        check(adjusted.Goods["grain"].Stock == 200 && adjusted.Goods["timber"].Stock == 40, "Stock at its target stays there over long offline intervals.");
        adjusted.Goods["grain"].Stock = 400; adjusted.Goods["timber"].Stock = 0; adjusted.AdjustedAt = now.AddSeconds(-300); MaritimeMarketEngine.Adjust(adjusted, now, 300);
        check(adjusted.Goods["grain"].Stock == 300 && adjusted.Goods["timber"].Stock == 20, "Each period recovers half the gap, from a glut or a shortage.");
        adjusted.AdjustedAt = now.AddSeconds(-3600); MaritimeMarketEngine.Adjust(adjusted, now, 300);
        check(adjusted.Goods["grain"].Stock == 200 && adjusted.Goods["timber"].Stock == 40, "Recovery reaches the target exactly, also with an older negative supply setting.");
        var same = MaritimeMarketEngine.Copy(state); var vessel = same.Vessels[f.Ship.ShipId];
        long gold = 10000;
        int outflow = MaritimeMarketEngine.PortTrade(same, vessel, 50, "southport", "grain", 50, true, gold, now); gold += outflow;
        int inflow = MaritimeMarketEngine.PortTrade(same, vessel, 50, "southport", "grain", 50, false, gold, now); gold += inflow;
        check(gold < 10000 && vessel.Cargo.Count == 0 && same.Markets["southport"].Goods["grain"].Stock == 200,
            "Same-port buy/sell roundtrip loses the spread, preserves stock and cannot create infinite profit.");
        check(Throws(() => MaritimeMarketEngine.PortTrade(same, vessel, 50, "missing", "grain", 1, true, gold, now)) &&
            Throws(() => MaritimeMarketEngine.PortTrade(same, vessel, 50, "southport", "grain", -1, true, gold, now)), "Unknown ports and negative quantities are rejected.");
        check(Throws(() => MaritimeMarketEngine.PortTrade(same, vessel, 50, "southport", "grain", 51, true, gold, now)) &&
            Throws(() => MaritimeMarketEngine.PortTrade(same, vessel, 50, "southport", "grain", 1, true, 0, now)), "Capacity and insufficient gold reject purchases without publishing cargo.");
        long treasury = same.Markets["southport"].Treasury;
        check(treasury + gold == 60000, "Port treasury and player gold are conserved across both transaction directions.");
        var travel = MaritimeMarketEngine.Copy(state); var carrier = travel.Vessels[f.Ship.ShipId];
        int buy = MaritimeMarketEngine.PortTrade(travel, carrier, 50, "southport", "grain", 50, true, 5000, now);
        int sell = MaritimeMarketEngine.PortTrade(travel, carrier, 50, "driftwood", "grain", 50, false, 5000 + buy, now);
        check(buy + sell > 100, "A configured inter-port voyage can earn profit after the default fixed rental fee.");

        Wallet wallet = new(); var record = Agreement(f, wallet);
        check((await Reserve(f, record)).Success && f.Ship.Rental?.Status == ShipRentalStatus.CheckoutPending,
            "Rental reservation durably claims exactly one existing vessel without charging gold.");
        check(!(await Reserve(f, Agreement(f, new Wallet { Account = "account-B" }))).Success,
            "Concurrent/sequential competing renter cannot reserve an already claimed vessel.");
        Wallet poor = new() { Gold = 10 }; long original = wallet.Gold;
        check(!(await Activate(f, record, poor)).Success && poor.Gold == 10 && poor.Calls == 0,
            "Insufficient funds cannot activate or charge an agreement.");
        bool engineArrived = false, aboard = false; var frame = new TaskCompletionSource();
        Task<bool> checkout = ShipTransferTransaction.ExecuteAsync([
            (async () => { await frame.Task; engineArrived = true; }, () => { engineArrived = false; return Task.CompletedTask; },
                () => { if (!engineArrived) throw new InvalidOperationException("Not arrived."); })],
            () => { new ShipStorageService().RetrieveShip(f.Ship, "southport"); aboard = true; },
            prepareCommit: async () => { if (!(await Activate(f, record, wallet)).Success) throw new InvalidOperationException("Payment failed."); });
        check(!checkout.IsCompleted && !aboard && wallet.Gold == original && f.Ship.IsStored,
            "Deferred engine transfer leaves rental payment, storage and membership uncommitted.");
        frame.SetResult(); check(await checkout && aboard && !f.Ship.IsStored && wallet.Gold == original - 300 && wallet.Calls == 1,
            "Confirmed arrival activates the agreement and charges fee/deposit exactly once before transfer commit.");
        check(!(await Activate(f, record, wallet)).Success && wallet.Gold == original - 300 && wallet.Calls == 1,
            "Duplicate activation/click cannot charge an active rental again.");
        check(ShipAccessService.MayBoard(f.Ship, wallet.Account) && !ShipAccessService.MayBoard(f.Ship, "intruder") &&
            !ShipAccessService.MayCommand(f.Ship, "intruder"), "Account authorization protects rental boarding and command outside NUI handlers.");
        await f.Ledger.ExecuteAsync([f.Ship], st => { st.Rentals.Single(r => r.RentalId == record.RentalId).Guests.Add("guest"); return 0; }, () => true, kind: "boarding-consent");
        check(ShipAccessService.MayBoard(f.Ship, "guest") && !ShipAccessService.MayCommand(f.Ship, "guest"), "Explicitly invited passengers can board but cannot command or return a rental.");
        check(ShipAccessService.MayRecoverMembership(f.Ship, wallet.Account, true) &&
            ShipAccessService.MayRecoverMembership(f.Ship, "guest", true) && !ShipAccessService.MayRecoverMembership(f.Ship, "intruder", true) &&
            !ShipAccessService.MayRecoverMembership(f.Ship, wallet.Account, false),
            "Authorized existing rental occupants can recover deck membership for safe exits even when new economic actions are suspended.");
        check(!ShipRentalService.CanReturn(f.Ship, "guest", "southport", false) &&
            !ShipRentalService.CanReturn(f.Ship, wallet.Account, "southport", false), "Passenger and underway rental returns are rejected independently of disembarking.");
        using var persistence = new ShipStatePersistenceService(f.Factory, options: new ShipPersistenceOptions { DataDirectory = f.Directory });
        check(await persistence.TrySaveState(f.Ship), "Active retrieved rental checkpoints through the existing ship persistence infrastructure.");
        var restored = new ShipState { ShipId = f.Ship.ShipId, ShipName = "renamed", DefinitionId = CutterRentalFleet.DefinitionId, AllowsWeapons = false,
            DeckAreaResRef = "test_cut_deck", AreaResRef = "ship_ocean1" };
        check(ShipSnapshotCodec.TryRestore(restored, (await persistence.LoadState(f.Ship.ShipId))!, out _) && !restored.IsStored &&
            restored.Rental?.RenterAccount == wallet.Account && restored.Rental.RentalId == record.RentalId,
            "Ship restart restoration keeps active storage state, stable rental identity and account even with changed display name.");
        var rebootRegistry = new ShipRegistryService(); rebootRegistry.Register(restored);
        var reboot = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = f.Directory }, f.Files, f.Factory, f.Options);
        await reboot.InitializeAsync(rebootRegistry);
        check(reboot.Ready && restored.Rental?.Status == ShipRentalStatus.Active && restored.Rental.Guests.Contains("guest") && wallet.Calls == 1,
            "Restart restores rental economics without recreating ships or replaying payment.");
        f.Ship.IsStored = true; f.Ship.StoredPortId = "southport"; f.Ship.Hull = 85;
        f.Ship.Cargo.Add(new() { ItemId = "grain", Quantity = 1 });
        check(!ShipRentalService.CanReturn(f.Ship, wallet.Account, "southport", false), "Cargo must be settled explicitly; rental return never destroys cargo.");
        f.Ship.Cargo.Clear();
        var settlement = ShipRentalService.Settlement(f.Ship.Rental!, f.Ship.Hull);
        check(settlement == (30, 170) && ShipRentalService.Settlement(f.Ship.Rental!, 0) == (200, 0), "Damage settlement is conservative, agreement-priced and capped by the deposit.");
        check(!ShipRentalService.CanReturn(f.Ship, wallet.Account, "southport", true), "Rental return waits for all aboard memberships to leave through docking.");
        var returned = await f.Ledger.ExecuteAsync([f.Ship], s => ShipRentalRules.Return(s, f.Ship, wallet.Account, "southport", false, now),
            () => true, wallet, "rental-return", record.RentalId);
        check(returned.Success && wallet.Gold == original - 130 && f.Ship.Rental == null && f.Ship.Hull == 85 && f.Ship.IsStored,
            "Successful return refunds only the remaining deposit, preserves hull, and ends only this rental.");
        check(ShipRentalService.Available(f.Ship, "southport") && !ShipAccessService.MayBoard(f.Ship, wallet.Account),
            "Returned vessel becomes rentable again and is no longer freely retrievable by its previous renter.");
        check(!f.Ledger.Snapshot().Rentals.Any(r => MaritimeMarketEngine.IsOpen(r.Status)), "Returned agreement remains in history without an outstanding obligation.");

        using var rollback = new Fixture(); await rollback.Initialize(); Wallet payer = new(); var reserved = Agreement(rollback, payer);
        await Reserve(rollback, reserved);
        int writes = 0; rollback.Ledger.SaveOverride = async s => { if (++writes == 2) throw new IOException("Injected final write failure."); await rollback.Files.SaveEconomy(s); };
        var failed = await Activate(rollback, reserved, payer);
        check(!failed.Success && payer.Gold == 5000 && payer.Calls == 2 && rollback.Ship.Rental?.Status == ShipRentalStatus.CheckoutPending,
            "Failed checkout persistence reverses its exact debit and preserves the original rental/ship state.");
        check(!rollback.Ledger.HasRecovery && rollback.Ledger.Ready, "Successful compensation clears the durable prepared-payment journal.");
        rollback.Ledger.SaveOverride = null;
        bool moved = false, committed = false;
        var failedArrival = await ShipTransferTransaction.ExecuteAsync([
            (() => Task.FromException(new TimeoutException("Missing deck/deferred arrival")), () => { moved = false; return Task.CompletedTask; }, () => { })],
            () => committed = true, prepareCommit: async () => { moved = true; await Activate(rollback, reserved, payer); },
            abortCommit: async () => { await rollback.Ledger.ExecuteAsync([rollback.Ship], s => ShipRentalRules.Cancel(s, reserved.RentalId, false, now), () => true); });
        check(!failedArrival && !moved && !committed && payer.Gold == 5000 && rollback.Ship.IsStored,
            "Missing/deferred destination never reaches payment preparation and cancels the uncharged reservation safely.");
        using var concurrent = new Fixture(); await concurrent.Initialize(); concurrent.Ledger.GateWait = TimeSpan.FromMilliseconds(50); var started = new TaskCompletionSource(); var unblock = new TaskCompletionSource();
        concurrent.Ledger.SaveOverride = async s => { started.TrySetResult(); await unblock.Task; await concurrent.Files.SaveEconomy(s); };
        Task<MaritimeResult> first = Reserve(concurrent, Agreement(concurrent, new Wallet())); await started.Task;
        var second = await Reserve(concurrent, Agreement(concurrent, new Wallet { Account = "second" }));
        check(!second.Success && concurrent.Ship.IsEconomyBusy, "Concurrent economic attempts give up after a short wait while the first durable reservation is pending.");
        unblock.SetResult(); check((await first).Success && !concurrent.Ship.IsEconomyBusy, "Successful reservation releases the economic gate once.");
        await Performance(check);
        // Economic rollback cleanup waits asynchronously for a different vessel's writer.
        var cancellationStarted = new TaskCompletionSource(); var cancellationUnblock = new TaskCompletionSource();
        concurrent.Ledger.SaveOverride = async st => { cancellationStarted.TrySetResult(); await cancellationUnblock.Task; await concurrent.Files.SaveEconomy(st); };
        Task<MaritimeResult> unrelated = concurrent.Ledger.ExecuteAsync([concurrent.Ship], _ => 0, () => true);
        await cancellationStarted.Task;
        string pendingId = concurrent.Ship.Rental!.RentalId;
        Task<MaritimeResult> cleanup = concurrent.Ledger.ExecuteAsync([concurrent.Ship], st => ShipRentalRules.Cancel(st, pendingId, false, now), () => true,
            kind: "rental-cancel", waitForGate: true);
        check(!cleanup.IsCompleted, "Rollback cleanup waits asynchronously for the economic writer instead of stranding an uncharged reservation.");
        cancellationUnblock.SetResult(); await unrelated;
        check((await cleanup).Success && concurrent.Ship.Rental == null, "Queued cleanup cancels only its own uncharged agreement after the writer releases.");
        using var ambiguous = new Fixture(); await ambiguous.Initialize(); Wallet uncertain = new() { ThrowAfterPayment = true }; var agreement = Agreement(ambiguous, uncertain);
        await Reserve(ambiguous, agreement); var unknown = await Activate(ambiguous, agreement, uncertain);
        check(!unknown.Success && ambiguous.Ledger.Ready && ambiguous.Ledger.IsFrozen(ambiguous.Ship) && ambiguous.Ledger.Snapshot().PendingMoney.Count == 1,
            "Ambiguous native payment keeps a durable intent for its own character and vessel without stopping the economy.");
        var afterCrash = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = ambiguous.Directory }, ambiguous.Files, ambiguous.Factory, ambiguous.Options);
        await afterCrash.InitializeAsync(ambiguous.Registry);
        check(afterCrash.HasRecovery && !(await afterCrash.ExecuteAsync([ambiguous.Ship], _ => -300, () => true, uncertain)).Success && uncertain.Calls == 1,
            "Restart with an unresolved payment never recharges, refunds or duplicates an active checkout automatically.");

        using var marketFixture = new Fixture(); await marketFixture.Initialize(); Wallet trader = new(); marketFixture.Ship.RentalPoolId = null;
        int stock = marketFixture.Ledger.Snapshot().Markets["southport"].Goods["grain"].Stock;
        var purchased = await marketFixture.Ledger.ExecuteAsync([marketFixture.Ship], s => MaritimeMarketEngine.PortTrade(s, s.Vessels[marketFixture.Ship.ShipId], 50,
            "southport", "grain", 20, true, trader.Gold, now), () => true, trader);
        check(purchased.Success && marketFixture.Ship.Cargo.Single().Quantity == 20 && trader.Gold == 4840 &&
            marketFixture.Ledger.Snapshot().Markets["southport"].Goods["grain"].Stock == stock - 20,
            "Actual ledger purchase commits quantity, native-wallet payment, vessel cargo and port stock together.");
        var economicReload = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = marketFixture.Directory }, marketFixture.Files, marketFixture.Factory, marketFixture.Options);
        await economicReload.InitializeAsync(marketFixture.Registry);
        check(economicReload.Snapshot().Markets["southport"].Goods["grain"].Stock == stock - 20 && marketFixture.Ship.Cargo.Single().Quantity == 20,
            "Market inventories and ship cargo survive an economic restart without default resets.");
        var merchantState = marketFixture.Ledger.Snapshot();
        var merchant = new ShipState { ShipId = "Golden Gull", ShipName = "Golden Gull", ShipType = ShipType.Merchant, DeckAreaResRef = "ship_gg_d",
            AreaResRef = "ship_ocean1", CargoCapacity = 120, MerchantGold = 1000, IsInPort = true, CurrentTradePortId = "southport", PortDepartureTime = now.AddSeconds(30) };
        merchant.Cargo.Add(new() { ItemId = "timber", Quantity = 50 }); merchantState.Vessels[merchant.ShipId] = MaritimeMarketEngine.Capture(merchant);
        int beforeTimber = merchantState.Markets["southport"].Goods["timber"].Stock;
        check(MerchantTradeService.NpcArrival(merchantState, merchant, "southport", "driftwood", 1, now, f.Options), "NPC merchant processes a new, explicit route arrival.");
        var merchantEconomics = merchantState.Vessels[merchant.ShipId]; int tradeCount = merchantState.RecentTrades.Count;
        check(merchantEconomics.MerchantGold == 1500 && merchantEconomics.Cargo.Single().ItemId == "grain" && merchantEconomics.Cargo.Single().Quantity == 50 &&
            merchantState.Markets["southport"].Goods["timber"].Stock == beforeTimber + 50, "Golden Gull sells actual timber, buys grain for its next destination and changes the port market.");
        check(!MerchantTradeService.NpcArrival(merchantState, merchant, "southport", "driftwood", 1, now, f.Options) && merchantState.RecentTrades.Count == tradeCount,
            "Repeated/reloaded arrival identifier cannot duplicate merchant cargo, gold or transactions.");
        var merchantReload = MaritimeMarketEngine.Copy(merchantState); MaritimeMarketEngine.Apply(merchant, merchantReload.Vessels[merchant.ShipId]);
        check(merchant.IsInPort && merchant.MerchantArrivalSequence == 1 && merchant.MerchantGold == 1500 && merchant.PortDepartureTime == now.AddSeconds(30),
            "Merchant ledger restoration preserves completed arrival, port stay, cargo and gold.");
        check(Throws(() => MerchantTradeService.NpcArrival(merchantReload, merchant, "missing", "driftwood", 2, now, f.Options)), "Missing NPC port market is explicit failure, not a fabricated trade.");
        var emptyMerchant = new VesselEconomics { ShipId = "seller", MerchantGold = 1000, Cargo = [new() { ItemId = "grain", Quantity = 10 }] };
        var playerShip = new VesselEconomics { ShipId = "buyer", MerchantGold = 0 };
        int delta = MerchantTradeService.MerchantExchange(merchantReload, playerShip, emptyMerchant, 50, 120, 100000, "southport", "grain", 4, true, 1000, now);
        check(delta == -32 && playerShip.Cargo.Single().Quantity == 4 && emptyMerchant.Cargo.Single().Quantity == 6 && emptyMerchant.MerchantGold == 1032,
            "Explicit merchant exchange moves real cargo and gold between the captured ships.");
        check(Throws(() => MerchantTradeService.MerchantExchange(merchantReload, playerShip, emptyMerchant, 50, 120, 100000, "southport", "grain", 7, true, 1000, now)),
            "Merchant quantity cannot exceed actual cargo stock.");
        int reverse = MerchantTradeService.MerchantExchange(merchantReload, playerShip, emptyMerchant, 50, 120, 100000, "southport", "grain", 4, false, 968, now);
        check(delta + reverse < 0 && playerShip.Cargo.Count == 0, "Merchant resale also retains the spread and cannot manufacture profit.");

        check(ShipRentalRules.ResourcesValid(true, true, true, true, true, true), "Existing complete rental mappings pass the shared resource gate.");
        for (int missing = 0; missing < 6; missing++)
        {
            bool[] resources = [true, true, true, true, true, true]; resources[missing] = false;
            check(!ShipRentalRules.ResourcesValid(resources[0], resources[1], resources[2], resources[3], resources[4], resources[5]),
                "Missing physical/deck/cabin/helm/exit or ambiguous deck rejects paid checkout before any money operation.");
        }
        using var durable = new Fixture(); await durable.Initialize(); Wallet durablePayer = new(); var durableAgreement = Agreement(durable, durablePayer);
        var oldStoredSnapshot = ShipSnapshotCodec.Capture(durable.Ship);
        await Reserve(durable, durableAgreement); await Activate(durable, durableAgreement, durablePayer);
        var staleShip = new ShipState { ShipId = durable.Ship.ShipId, ShipName = durable.Ship.ShipName, DeckAreaResRef = durable.Ship.DeckAreaResRef, AreaResRef = "ship_ocean1" };
        ShipSnapshotCodec.TryRestore(staleShip, oldStoredSnapshot, out _);
        var staleRegistry = new ShipRegistryService(); staleRegistry.Register(staleShip);
        var recovered = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = durable.Directory }, durable.Files, durable.Factory, durable.Options);
        await recovered.InitializeAsync(staleRegistry);
        check(recovered.Ready && !staleShip.IsStored && staleShip.Rental?.Status == ShipRentalStatus.Active,
            "Committed checkout journal restores active vessel storage even when the independent ship checkpoint was not saved.");
        var activeSnapshot = ShipSnapshotCodec.Capture(staleShip);
        durable.Ship.IsStored = true; durable.Ship.StoredPortId = "southport"; durable.Ship.Hull = 90;
        await durable.Ledger.ExecuteAsync([durable.Ship], st => ShipRentalRules.Return(st, durable.Ship, durablePayer.Account, "southport", false, now),
            () => true, durablePayer, "rental-return", durableAgreement.RentalId);
        ShipSnapshotCodec.TryRestore(staleShip, activeSnapshot, out _);
        var restoredReturn = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = durable.Directory }, durable.Files, durable.Factory, durable.Options);
        await restoredReturn.InitializeAsync(staleRegistry);
        check(restoredReturn.Ready && staleShip.IsStored && staleShip.StoredPortId == "southport" && staleShip.Hull == staleShip.MaximumHull && staleShip.Rental == null &&
            restoredReturn.Snapshot().Rentals.Single(r => r.RentalId == durableAgreement.RentalId) is { ReturnHull: 90, DamageSettlement: 20, DepositRefund: 180 },
            "Committed return journal charges the damage, then restores storage and a repaired hull over an older active checkpoint without resurrecting the rental.");
        staleShip.RentalStorageRevision += 100;
        var outdated = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = durable.Directory }, durable.Files, durable.Factory, durable.Options);
        await outdated.InitializeAsync(staleRegistry);
        check(!outdated.Ready && staleShip.RentalStorageRevision > restoredReturn.Snapshot().Revision,
            "An older economy backup is rejected instead of downgrading a newer ship rental transition.");

        using var lateFailure = new Fixture(); await lateFailure.Initialize(); Wallet lateWallet = new(); var lateRecord = Agreement(lateFailure, lateWallet);
        await Reserve(lateFailure, lateRecord); int validation = 0, teleports = 0, reversals = 0; bool lateMembership = false;
        bool late = await ShipTransferTransaction.ExecuteAsync([
            (() => { teleports++; return Task.CompletedTask; }, () => { reversals++; return Task.CompletedTask; },
                () => { if (++validation == 2) throw new InvalidOperationException("Actor changed after economic prepare."); })],
            () => lateMembership = true,
            prepareCommit: async () => { if (!(await Activate(lateFailure, lateRecord, lateWallet)).Success) throw new Exception("Payment."); },
            abortCommit: async () => { await lateFailure.Ledger.ExecuteAsync([lateFailure.Ship], st => ShipRentalRules.Cancel(st, lateRecord.RentalId, true, now),
                () => true, lateWallet, "rental-cancel", lateRecord.RentalId); });
        check(!late && !lateMembership && lateWallet.Gold == 5000 && lateWallet.Calls == 2 && teleports == 1 && reversals == 1 && lateFailure.Ship.Rental == null,
            "Late transfer validation failure refunds this exact checkout, cancels its agreement and rolls back the single attempted movement.");
        check(lateFailure.Ship.IsStored && lateFailure.Ledger.Snapshot().Rentals.Single().Status == ShipRentalStatus.Cancelled,
            "Late checkout rollback preserves the stored vessel and an auditable cancelled agreement.");
        using var externalGold = new Fixture(); await externalGold.Initialize(); Wallet externalWallet = new(); var externalRecord = Agreement(externalGold, externalWallet);
        await Reserve(externalGold, externalRecord); int externalWrites = 0;
        externalGold.Ledger.SaveOverride = async st =>
        {
            if (++externalWrites == 2) { externalWallet.Gold += 7; throw new IOException("Final save failed while unrelated reward arrived."); }
            await externalGold.Files.SaveEconomy(st);
        };
        await Activate(externalGold, externalRecord, externalWallet);
        check(externalWallet.Gold == 5007, "Payment compensation reverses only its own debit, preserving unrelated gold awarded during the asynchronous write.");
        using var merchantFixture = new Fixture(); await merchantFixture.Initialize();
        merchantFixture.Registry.Register(merchant);
        var actualNpc = await merchantFixture.Ledger.ExecuteAsync([merchant], st =>
        { MerchantTradeService.NpcArrival(st, merchant, "driftwood", "southport", 2, now, merchantFixture.Options); return 0; }, () => true, kind: "npc-arrival");
        check(actualNpc.Success && merchant.MerchantArrivalSequence == 2 && merchant.Cargo.Any(c => c.ItemId == "timber") && merchant.MerchantGold >= 0,
            "Second route arrival executes through the real durable ledger and buys reciprocal cargo.");
        var npcReload = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = merchantFixture.Directory }, merchantFixture.Files, merchantFixture.Factory, merchantFixture.Options);
        await npcReload.InitializeAsync(merchantFixture.Registry);
        check(npcReload.Ready && merchant.MerchantArrivalSequence == 2 && merchant.Cargo.Any(c => c.ItemId == "timber"),
            "NPC merchant cargo, gold and completed arrival survive the actual file-store restart.");

        using var owed = new Fixture(); await owed.Initialize(); Wallet owedPayer = new(); var owedAgreement = Agreement(owed, owedPayer);
        await Reserve(owed, owedAgreement); await Activate(owed, owedAgreement, owedPayer);
        var recovery = await owed.Ledger.ExecuteAsync([owed.Ship], st => ShipRentalRules.RequireRecovery(st, owedAgreement.RentalId, 300, "Payer disconnected before rollback refund."), () => true);
        check(recovery.Success && owed.Ledger.HasRecovery && owed.Ship.Rental?.GoldOwed == 300 && !ShipAccessService.MayCommand(owed.Ship, owedPayer.Account),
            "Known failed checkout refund records a durable recovery obligation and suspends command/new transactions.");
        check(ShipAccessService.MayRecoverMembership(owed.Ship, owedPayer.Account, true), "A recovery-frozen renter already on the deck can still recover membership to leave safely.");
        var owedReboot = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = owed.Directory }, owed.Files, owed.Factory, owed.Options);
        await owedReboot.InitializeAsync(owed.Registry);
        check(owedReboot.Ready && owedReboot.HasRecovery && owed.Ship.IsStored && owed.Ship.Rental?.GoldOwed == 300,
            "Restart preserves the refund obligation and stored recovery state without replaying a charge/refund.");
        var wealthy = new ShipState { ShipId = "wealthy", ShipName = "wealthy", ShipType = ShipType.Merchant,
            DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", CargoCapacity = 120, MerchantGold = int.MaxValue - 9 };
        wealthy.Cargo.Add(new() { ItemId = "timber", Quantity = 50 });
        var wealthState = f.Ledger.Snapshot(); wealthState.Vessels[wealthy.ShipId] = MaritimeMarketEngine.Capture(wealthy);
        MerchantTradeService.NpcArrival(wealthState, wealthy, "southport", "driftwood", 1, now, f.Options);
        check(wealthState.Vessels[wealthy.ShipId].MerchantGold + (long)wealthState.Markets["southport"].Treasury == int.MaxValue - 9L + f.Ledger.Snapshot().Markets["southport"].Treasury &&
            wealthState.Markets["southport"].Treasury == 100000 &&
            MaritimeMarketEngine.Cargo(wealthState.Vessels[wealthy.ShipId], "timber") == 50,
            "Legacy large merchant balances neither overflow nor lose unsold cargo while respecting the configured credit limit; banking conserves gold and stops at twice the target.");
        await RecoveryChecks(check);
        await MarketSettingsChecks(check);
        DefaultMarketChecks(check);
        await CargoClaimChecks(check);

        await CrewChecks(check);
        using var dbFixture = new Fixture(backend: SailingPersistenceBackend.PostgreSql); await dbFixture.Initialize();
        check(dbFixture.Ledger.Ready, "Maritime database integration roundtrips through the isolated sailing-only EF model.");
        using (var db = dbFixture.Factory.CreateDbContext()) check(await db.MaritimeEconomy.CountAsync() == 1, "A single durable aggregate row is written; no unrelated Amia table is used.");
        using (var pg = new SailingPersistenceDbContext(new DbContextOptionsBuilder<SailingPersistenceDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused").Options))
        {
            string generated = pg.Database.GenerateCreateScript();
            check(generated.Contains("CREATE TABLE saved_maritime_economy (") && generated.Contains("\"PK_saved_maritime_economy\" PRIMARY KEY (id)"),
                "Actual Npgsql provider confirms the additive economy table and primary key offline, without connecting or executing SQL.");
        }
        using var corrupt = new Fixture(); System.IO.Directory.CreateDirectory(Path.Combine(corrupt.Directory, "economy"));
        string path = Path.Combine(corrupt.Directory, "economy", "maritime-v1.json"); await File.WriteAllTextAsync(path, "{broken"); await corrupt.Initialize();
        check(!corrupt.Ledger.Ready && await File.ReadAllTextAsync(path) == "{broken", "Invalid economic persistence disables transactions and preserves every original byte.");
        using var absent = new Fixture(); await absent.Initialize();
        check(!ShipRentalService.Available(absent.Ship, "missing") && new IslandService().GetIslandByShipyardTag("driftwood_shipyard")?.Id == "driftwood_isle",
            "Invalid rental ports fail eligibility; Driftwood has its own shipyard.");
        var ports = new IslandService().GetIslands().ToDictionary(i => i.Id);
        ShipState communal = new() { ShipId = "communal", ShipName = "communal", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1" };
        ShipState cutter = new() { ShipId = "cutter", ShipName = "cutter", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1",
            DefinitionId = CutterRentalFleet.DefinitionId, RentalPoolId = "southport" };
        check(ports.Values.All(p => ShipPortService.AcceptsStorage(communal, p)), "Communal ships can dock at both ports.");
        check(CutterRentalFleet.IsCutter(cutter) && ports.Values.All(p => ShipPortService.AcceptsStorage(cutter, p)),
            "Rental cutters can dock at both ports.");
    }
    /// <summary>Fixed small numbers for exact transaction checks, independent of balance changes to the live defaults.</summary>
    internal static MaritimeOptions SmallMarkets()
    {
        static MarketCommodity Good(string id, int price, int floor, int ceiling, int stock, int supply) => new()
        { Id = id, BasePrice = price, Floor = floor, Ceiling = ceiling, Stock = stock, TargetStock = stock, PeriodSupply = supply };
        return new() { MerchantPurchaseQuantity = 50, MerchantWorkingGold = 5000, Markets = [
            new() { PortId = "southport", IslandId = "southport", Goods = new() { ["grain"] = Good("grain", 7, 4, 16, 200, 20), ["timber"] = Good("timber", 19, 10, 28, 40, -10) } },
            new() { PortId = "driftwood", IslandId = "driftwood_isle", Goods = new() { ["grain"] = Good("grain", 16, 9, 24, 40, -10), ["timber"] = Good("timber", 9, 4, 18, 200, 20) } }] };
    }
    static async Task CargoClaimChecks(Action<bool, string> check)
    {
        DateTime now = DateTime.UtcNow;
        bool May(ShipState ship, string account, double hours = 0) => MerchantTradeService.MayTradeCargo(ship, account, now.AddHours(hours), 24);
        using var f = new Fixture(); await f.Initialize();
        var shared = new ShipState { ShipId = "shared", ShipName = "shared", DeckAreaResRef = "shared_deck", AreaResRef = "ship_ocean1", CargoCapacity = 50 };
        f.Registry.Register(shared); Wallet wallet = new();
        async Task Trade(int quantity, bool buys) => check((await f.Ledger.ExecuteAsync([shared], s =>
        {
            int delta = MaritimeMarketEngine.PortTrade(s, s.Vessels["shared"], 50, "southport", "grain", quantity, buys, wallet.Gold, now);
            MerchantTradeService.ClaimCargo(s.Vessels["shared"], wallet.Account, now); return delta;
        }, () => true, wallet)).Success, "Shared ship trade completes.");
        check(May(shared, "A") && May(shared, "B"), "Anyone can start trading with an empty shared ship.");
        await Trade(20, true);
        check(May(shared, wallet.Account) && !May(shared, "thief") && !May(shared, "thief", 23.9) && May(shared, "thief", 24), "Only the buyer can trade the cargo until the claim runs out.");
        var restarted = new ShipState { ShipId = "shared", ShipName = "shared", DeckAreaResRef = "shared_deck", AreaResRef = "ship_ocean1", CargoCapacity = 50 };
        var registry = new ShipRegistryService(); registry.Register(restarted);
        var reboot = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = f.Directory }, f.Files, f.Factory, f.Options); await reboot.InitializeAsync(registry);
        check(restarted.Cargo.Single().Quantity == 20 && !May(restarted, "thief") && May(restarted, wallet.Account), "The claim survives a restart with its cargo.");
        await Trade(5, false); check(!May(shared, "thief"), "Selling part of the cargo keeps the claim.");
        await Trade(15, false); check(shared.CargoOwner == null && May(shared, "B"), "An empty hold is free for the next player.");
        shared.Cargo.Add(new() { ItemId = "grain", Quantity = 1 }); check(May(shared, "B"), "Cargo saved before claims existed is not locked.");
        shared.ShipType = ShipType.Merchant; check(!May(shared, "B"), "A player cannot sell an NPC merchant's cargo as their own.");
        var lease = Agreement(f, wallet); await Reserve(f, lease); await Activate(f, lease, wallet);
        check(May(f.Ship, wallet.Account) && !May(f.Ship, "guest") && !May(f.Ship, "guest", 1000), "Rental cargo is always for the renter only.");
    }
    static void DefaultMarketChecks(Action<bool, string> check)
    {
        var options = new MaritimeOptions();
        foreach (var g in options.Markets.SelectMany(m => m.Goods.Values))
            check(g.Spread > 60 / (2 * g.UnitsPerPriceStep), "The spread exceeds the price a full hold can move, so ports and Golden Gull cannot be played against each other.");
        // Ships shuttle both cargoes, one minute per leg, sharing the route with Golden Gull for six hours.
        double Income(int ships, out int lowest)
        {
            var state = new MaritimeEconomyState { Markets = options.Markets.ToDictionary(m => m.PortId, MaritimeMarketEngine.Copy) };
            var gull = new ShipState { ShipId = "gull", ShipName = "gull", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", ShipType = ShipType.Merchant, CargoCapacity = 120 };
            state.Vessels["gull"] = new() { ShipId = "gull", MerchantGold = 1000 };
            for (int i = 0; i < ships; i++) state.Vessels["p" + i] = new() { ShipId = "p" + i };
            DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); long gold = 0; lowest = int.MaxValue;
            for (int leg = 0; leg < 360; leg++)
            {
                var now = start.AddMinutes(leg); string Port(int n) => n % 2 == 0 ? "southport" : "driftwood";
                MerchantTradeService.NpcArrival(state, gull, Port(leg), Port(leg + 1), leg + 1, now, options);
                for (int i = 0; i < ships; i++)
                {
                    string port = Port(leg + i), sells = port == "southport" ? "timber" : "grain", buys = port == "southport" ? "grain" : "timber";
                    var ship = state.Vessels["p" + i]; MaritimeMarketEngine.Adjust(state.Markets[port], now, options.MarketAdjustmentSeconds);
                    int aboard = MaritimeMarketEngine.Cargo(ship, sells);
                    if (aboard > 0) gold += MaritimeMarketEngine.PortTrade(state, ship, 50, port, sells, aboard, false, 1000000, now);
                    gold += MaritimeMarketEngine.PortTrade(state, ship, 50, port, buys, 50, true, 1000000, now);
                }
                lowest = Math.Min(lowest, state.Markets.Values.Min(m => m.Treasury));
            }
            return gold / 6.0 / ships;
        }
        double one = Income(1, out int oneLowest), three = Income(3, out int threeLowest), five = Income(5, out int fiveLowest);
        Console.WriteLine($"Trade income per ship-hour: 1 ship {one:0}, 3 ships {three:0}, 5 ships {five:0}.");
        check(one is > 370000 and < 430000, "One ship trading steadily earns about 400,000 gp an hour.");
        check(three < one && five < three && five > 200000, "Sharing the route lowers income per ship gradually, without a collapse.");
        check(Math.Min(oneLowest, Math.Min(threeLowest, fiveLowest)) > 1000000, "Port gold keeps up with five trading ships.");
    }
    static async Task MarketSettingsChecks(Action<bool, string> check)
    {
        using var f = new Fixture(); await f.Initialize(); f.Ship.RentalPoolId = null; Wallet buyer = new();
        await f.Ledger.ExecuteAsync([f.Ship], s => MaritimeMarketEngine.PortTrade(s, s.Vessels[f.Ship.ShipId], 50, "southport", "grain", 20, true, 5000, DateTime.UtcNow), () => true, buyer);
        var live = f.Ledger.Snapshot().Markets["southport"];
        async Task<MaritimeLedgerService> Restart(MaritimeOptions options)
        {
            var ledger = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = f.Directory }, f.Files, f.Factory, options);
            await ledger.InitializeAsync(f.Registry, new IslandService()); return ledger;
        }
        string Json(MaritimeLedgerService ledger) => JsonSerializer.Serialize(ledger.Snapshot().Markets);
        check(Json(await Restart(SmallMarkets())) == Json(f.Ledger), "Unchanged settings leave a saved economy exactly as it was.");

        var tuned = SmallMarkets(); var port = tuned.Markets.Single(m => m.PortId == "southport");
        port.TargetTreasury = 80000; port.TreasuryPerPeriod = 250; port.Treasury = 1;
        port.Goods["grain"].BasePrice = 9; port.Goods["grain"].PeriodSupply = 5; port.Goods["grain"].Stock = 1;
        port.Goods["timber"].MaximumStock = 30; port.Goods["timber"].TargetStock = 20;
        port.Goods["iron"] = new() { Id = "iron", BasePrice = 30, Floor = 20, Ceiling = 50, Stock = 60, TargetStock = 60 };
        tuned.Markets.Add(new() { PortId = "newport", IslandId = "southport", Goods = new() { ["iron"] = MaritimeMarketEngine.Copy(port.Goods["iron"]) } });
        var restarted = await Restart(tuned); var now = restarted.Snapshot().Markets["southport"];
        check(restarted.Ready && now.TargetTreasury == 80000 && now.TreasuryPerPeriod == 250 && now.Goods["grain"].BasePrice == 9 && now.Goods["grain"].PeriodSupply == 5,
            "Changed prices, supply and port gold settings apply to an already saved economy.");
        check(now.Treasury == live.Treasury && now.Goods["grain"].Stock == live.Goods["grain"].Stock && now.AdjustedAt == live.AdjustedAt && f.Ship.Cargo.Single().Quantity == 20,
            "Live treasury, stock, timing and ship cargo are not reset by configured starting values.");
        check(now.Goods["timber"].Stock == 30 && now.Goods["iron"].Stock == 60 && restarted.Snapshot().Markets.ContainsKey("newport"),
            "Stock respects a lowered limit, and new goods and ports appear with their starting values.");
        await restarted.ExecuteAsync([f.Ship], _ => 0, () => true);
        var original = await Restart(SmallMarkets());
        check(original.Ready && original.Snapshot().Markets["southport"].Goods["iron"].Stock == 60 && original.Snapshot().Markets.ContainsKey("newport") &&
            original.Snapshot().Markets["southport"].Goods["grain"].BasePrice == 7, "Goods and ports missing from the configuration are kept, so their cargo stays sellable.");
    }
    static async Task RecoveryChecks(Action<bool, string> check)
    {
        DateTime now = DateTime.UtcNow;
        MaritimeMarket Port(int treasury) { var m = MaritimeMarketEngine.Copy(SmallMarkets().Markets[0]); m.Treasury = treasury; m.AdjustedAt = now.AddSeconds(-600); return m; }
        foreach (var (start, expected) in new[] { (0, 200), (49900, 50000), (50000, 50000), (50100, 50000), (80000, 79800) })
        { var m = Port(start); MaritimeMarketEngine.Adjust(m, now, 300); check(m.Treasury == expected, $"Treasury {start} moves toward its target without overshooting."); }
        var old = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(Port(14)))!.AsObject(); old.Remove("TargetTreasury"); old.Remove("TreasuryPerPeriod");
        var legacy = old.Deserialize<MaritimeMarket>()!; MaritimeMarketEngine.Adjust(legacy, now, 300);
        check(legacy.Treasury == 214, "An already drained economy saved before this change also recovers.");

        // Crash after the journal write: 'applied' says whether the character was saved with the payment.
        foreach (bool applied in new[] { true, false })
        foreach (bool receiptSaved in new[] { true, false })
        {
            using var f = new Fixture(); await f.Initialize(); f.Ship.RentalPoolId = null;
            Wallet payer = new(); int writes = 0;
            f.Ledger.SaveOverride = async s => { if (++writes > 1) throw new IOException("Server died."); await f.Files.SaveEconomy(s); };
            int Buy(MaritimeEconomyState s) => MaritimeMarketEngine.PortTrade(s, s.Vessels[f.Ship.ShipId], 50, "southport", "grain", 20, true, 5000, now);
            await f.Ledger.ExecuteAsync([f.Ship], Buy, () => true, payer);
            var reboot = new MaritimeLedgerService(new ShipPersistenceOptions { DataDirectory = f.Directory }, f.Files, f.Factory, f.Options);
            await reboot.InitializeAsync(f.Registry);
            var intent = reboot.Snapshot().PendingMoney.Single();
            Wallet back = new() { Gold = applied ? intent.AfterGold : 5000, Receipt = applied && receiptSaved ? intent.Id + ":APPLIED" : null };
            check(!(await reboot.ExecuteAsync([f.Ship], Buy, () => true, back)).Success && back.Calls == 0, "The affected character cannot trade until the payment is settled.");
            Wallet other = new() { Account = "B", Character = "character-B" };
            check((await reboot.ExecuteAsync([f.Ship], Buy, () => true, other)).Success && other.Gold == 4840, "One interrupted payment no longer stops anyone else trading.");
            check(await reboot.ReconcileAsync(other, f.Registry.GetShip) == null && reboot.HasRecovery, "Another character cannot settle the payment.");
            check(await reboot.ReconcileAsync(back, f.Registry.GetShip) != null && back.Gold == 5000 && !reboot.HasRecovery,
                "Login restores exactly the interrupted amount, with or without a saved receipt.");
            int calls = back.Calls;
            check(await reboot.ReconcileAsync(back, f.Registry.GetShip) == null && back.Calls == calls && f.Ship.Cargo.Single().Quantity == 20, "Settlement happens once and leaves cargo alone.");
        }
        // Payer disconnects while the final save fails; later the settlement's own save fails too.
        using var drop = new Fixture(); await drop.Initialize(); drop.Ship.RentalPoolId = null; Wallet gone = new(); int saves = 0;
        drop.Ledger.SaveOverride = async s => { if (++saves == 2) { gone.IsValid = false; throw new IOException("Save failed."); } await drop.Files.SaveEconomy(s); };
        await drop.Ledger.ExecuteAsync([drop.Ship], s => MaritimeMarketEngine.PortTrade(s, s.Vessels[drop.Ship.ShipId], 50, "southport", "grain", 20, true, 5000, now), () => true, gone);
        check(drop.Ledger.Ready && drop.Ledger.HasRecovery && gone.Gold == 4840, "A disconnect during rollback no longer shuts the economy down.");
        gone.IsValid = true; drop.Ledger.SaveOverride = _ => throw new IOException("Settlement save failed.");
        await drop.Ledger.ReconcileAsync(gone, drop.Registry.GetShip);
        check(gone.Gold == 5000 && drop.Ledger.HasRecovery, "A failed settlement save keeps the journal entry.");
        drop.Ledger.SaveOverride = null; await drop.Ledger.ReconcileAsync(gone, drop.Registry.GetShip);
        check(gone.Gold == 5000 && !drop.Ledger.HasRecovery, "Retrying a settlement never refunds twice.");
        // Interrupted rental checkout: refund and free the vessel.
        using var rent = new Fixture(); await rent.Initialize(); Wallet renter = new() { ThrowAfterPayment = true }; var lease = Agreement(rent, renter);
        await Reserve(rent, lease); await Activate(rent, lease, renter); renter.ThrowAfterPayment = false;
        await rent.Ledger.ReconcileAsync(renter, rent.Registry.GetShip);
        check(renter.Gold == 5000 && rent.Ship.Rental == null && !rent.Ledger.IsFrozen(rent.Ship) && ShipRentalService.Available(rent.Ship, "southport"),
            "An interrupted rental checkout is refunded and its cutter can be rented again.");
    }
    static async Task CrewChecks(Action<bool, string> check)
    {
        var ship = new ShipState { ShipId = "A", ShipName = "A", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1",
            HelmsmanPCKey = "captain", Underway = true, IsNavigating = true };
        Dictionary<string, HashSet<string>> aboard = new() { ["A"] = ["captain", "passenger", "crew", "other-passenger"] };
        check(!ShipCrewLifecycle.ReleaseOwnHelm(ship, "passenger") && ship.HelmsmanPCKey == "captain" && ship.Underway,
            "Passenger/crew departure cannot release another player's helm or stop ship navigation.");
        bool exit = await ShipTransferTransaction.ExecuteAsync([(Task.CompletedTask.AsFunc(), Task.CompletedTask.AsFunc(), () => { })],
            () => ShipCrewLifecycle.TransferMembership(aboard, "A", null, "passenger"));
        check(exit && aboard["A"].SetEquals(["captain", "crew", "other-passenger"]) && ship.HelmsmanPCKey == "captain" && ship.Underway && ship.IsNavigating,
            "Only the departing passenger's membership changes after successful transfer; captain, other crew and route remain intact.");
        bool failed = await ShipTransferTransaction.ExecuteAsync([( () => Task.FromException(new TimeoutException()), Task.CompletedTask.AsFunc(), () => { })],
            () => { ShipCrewLifecycle.TransferMembership(aboard, "A", null, "crew"); ShipCrewLifecycle.ReleaseOwnHelm(ship, "crew"); });
        check(!failed && aboard["A"].Contains("crew") && ship.HelmsmanPCKey == "captain", "Failed exit preserves membership and cannot clear another player's helm.");
        check(ShipCrewLifecycle.ReleaseOwnHelm(ship, "captain") && aboard["A"].Contains("captain"), "LEAVE HELM releases only ownership and keeps the captain physically aboard.");
        ship.HelmsmanPCKey = "captain";
        await ShipTransferTransaction.ExecuteAsync([(Task.CompletedTask.AsFunc(), Task.CompletedTask.AsFunc(), () => { })],
            () => { ShipCrewLifecycle.TransferMembership(aboard, "A", null, "captain"); ShipCrewLifecycle.ReleaseOwnHelm(ship, "captain"); });
        check(ship.HelmsmanPCKey == null && !aboard["A"].Contains("captain") && aboard["A"].Contains("crew"), "Captain disembark releases their own helm, preserving remaining crew.");
        ShipCrewLifecycle.TransferMembership(aboard, "A", "B", "crew"); ShipCrewLifecycle.TransferMembership(aboard, "B", null, "crew");
        check(!aboard["A"].Contains("crew") && !aboard.ContainsKey("B"), "Boarding transfer followed by disembarking leaves no stale membership on either ship.");
        check(ShipCrewLifecycle.MatchesExit("A", "A", "deck", "deck", "deck", "cabin") &&
            !ShipCrewLifecycle.MatchesExit("B", "A", "deck", "deck", "deck", "cabin") &&
            !ShipCrewLifecycle.MatchesExit("A", "A", "deck", "unrelated", "deck", "cabin"), "Exit context checks membership, current deck/cabin and clicked object's area instead of selecting the first duplicated tag.");
        var combat = new ShipTargetSelection(); var sailing = new ShipTargetSelection();
        var target = new ShipState { ShipId = "B", ShipName = "B", DeckAreaResRef = "other", AreaResRef = "ship_ocean1" };
        combat.Refresh("captain", ship, [target]); combat.Select("captain", ship, 0, [target]);
        combat.Refresh("passenger", ship, [target]); combat.Select("passenger", ship, 0, [target]);
        sailing.Refresh("captain", ship, [target]); sailing.Select("captain", ship, 0, [target]);
        check(combat.ClearForSource("passenger", "A") && combat.GetSelected("captain", ship, [target]) == target && sailing.GetSelected("captain", ship, [target]) == target,
            "Passenger window/selection cleanup preserves other players and independently owned Sailing/Combat selections.");
        check(!combat.ClearForSource("captain", "stale-ship") && combat.GetSelected("captain", ship, [target]) == target,
            "A stale departure callback cannot clear the captain's selection for a different ship.");
        var reservations = new ShipTransferReservations(); using var first = reservations.TryReserve(["passenger"]);
        using var second = reservations.TryReserve(["other-passenger"]);
        check(first != null && second != null && reservations.TryReserve(["passenger"]) == null,
            "Independent passenger transfers can proceed while duplicate exit clicks cannot queue another jump.");
    }
    static Func<Task> AsFunc(this Task task) => () => task;
}
#endif
