using System.Globalization;
using System.Text;
using System.Text.Json;
using AmiaReforged.PwEngine.Database;
using AmiaReforged.PwEngine.Database.Entities.Economy.Shops;
using AmiaReforged.PwEngine.Database.Entities.Economy.Treasuries;
using AmiaReforged.PwEngine.Features.NwObjectHelpers;
using AmiaReforged.PwEngine.Features.Player.PlayerTools.Services;
using AmiaReforged.PwEngine.Features.WorldEngine.SharedKernel.Commands;
using AmiaReforged.PwEngine.Features.WorldEngine.SharedKernel.Personas;
using AmiaReforged.PwEngine.Features.WorldEngine.SharedKernel.ValueObjects;
using AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Characters.Runtime;
using AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Economy.Implementation.Accounts;
using AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Economy.Implementation.Shops.PlayerStalls.Commands;
using Anvil.API;
using Anvil.Services;
using NLog;
using NWN.Core;
using NWN.Core.NWNX;

namespace AmiaReforged.PwEngine.Features.WorldEngine.Subsystems.Economy.Implementation.Shops.PlayerStalls;

/// <summary>
/// Coordinates real-time stall updates between presenters and backend workflows.
/// </summary>
[ServiceBinding(typeof(PlayerStallEventManager))]
[ServiceBinding(typeof(IPlayerStallEventBroadcaster))]
public sealed class PlayerStallEventManager : IPlayerStallEventBroadcaster
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private const int LedgerEntryLimit = 25;

    private readonly IPlayerShopRepository _shops;
    private readonly RuntimeCharacterService _characters;
    private readonly IPlayerStallService _stallService;
    private readonly ICoinhouseRepository _coinhouses;
    private readonly IRenameItemService _renameService;
    private readonly IWorldEngineFacade _worldEngine;
    private readonly ReeveLockupService _lockupService;
    private readonly Dictionary<Guid, BuyerSubscription> _buyerSessions = new();
    private readonly Dictionary<long, HashSet<Guid>> _stallBuyers = new();
    private readonly Dictionary<Guid, SellerSubscription> _sellerSessions = new();
    private readonly Dictionary<long, HashSet<Guid>> _stallSellers = new();
    private readonly object _syncRoot = new();

    public PlayerStallEventManager(
        IPlayerShopRepository shops,
        RuntimeCharacterService characters,
        IPlayerStallService stallService,
        ICoinhouseRepository coinhouses,
        IRenameItemService renameService,
        IWorldEngineFacade worldEngine,
        ReeveLockupService lockupService)
    {
        _shops = shops ?? throw new ArgumentNullException(nameof(shops));
        _characters = characters ?? throw new ArgumentNullException(nameof(characters));
        _stallService = stallService ?? throw new ArgumentNullException(nameof(stallService));
        _coinhouses = coinhouses ?? throw new ArgumentNullException(nameof(coinhouses));
        _renameService = renameService ?? throw new ArgumentNullException(nameof(renameService));
        _worldEngine = worldEngine ?? throw new ArgumentNullException(nameof(worldEngine));
        _lockupService = lockupService ?? throw new ArgumentNullException(nameof(lockupService));
    }

    /// <summary>
    /// Registers a buyer session for stall update notifications.
    /// </summary>
    public Guid RegisterBuyerSession(long stallId, PersonaId persona, PlayerStallBuyerEventCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(callbacks);

        Guid sessionId = Guid.NewGuid();

        lock (_syncRoot)
        {
            _buyerSessions[sessionId] = new BuyerSubscription(stallId, persona, callbacks);

            if (!_stallBuyers.TryGetValue(stallId, out HashSet<Guid>? sessions))
            {
                sessions = new HashSet<Guid>();
                _stallBuyers[stallId] = sessions;
            }

            sessions.Add(sessionId);
        }

        return sessionId;
    }

    /// <summary>
    /// Unregisters a buyer session.
    /// </summary>
    public void UnregisterBuyerSession(Guid sessionId)
    {
        lock (_syncRoot)
        {
            if (!_buyerSessions.Remove(sessionId, out BuyerSubscription? subscription) || subscription is null)
            {
                return;
            }

            if (_stallBuyers.TryGetValue(subscription.StallId, out HashSet<Guid>? sessions))
            {
                sessions.Remove(sessionId);
                if (sessions.Count == 0)
                {
                    _stallBuyers.Remove(subscription.StallId);
                }
            }
        }
    }

    /// <summary>
    /// Registers a seller session for stall update notifications.
    /// </summary>
    public Guid RegisterSellerSession(long stallId, PersonaId persona, PlayerStallSellerEventCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(callbacks);

        Guid sessionId = Guid.NewGuid();

        lock (_syncRoot)
        {
            _sellerSessions[sessionId] = new SellerSubscription(stallId, persona, callbacks);

            if (!_stallSellers.TryGetValue(stallId, out HashSet<Guid>? sessions))
            {
                sessions = new HashSet<Guid>();
                _stallSellers[stallId] = sessions;
            }

            sessions.Add(sessionId);
        }

        return sessionId;
    }

    /// <summary>
    /// Unregisters a seller session.
    /// </summary>
    public void UnregisterSellerSession(Guid sessionId)
    {
        lock (_syncRoot)
        {
            if (!_sellerSessions.Remove(sessionId, out SellerSubscription? subscription) || subscription is null)
            {
                return;
            }

            if (_stallSellers.TryGetValue(subscription.StallId, out HashSet<Guid>? sessions))
            {
                sessions.Remove(sessionId);
                if (sessions.Count == 0)
                {
                    _stallSellers.Remove(subscription.StallId);
                }
            }
        }
    }

    /// <summary>
    /// Dispatches an updated snapshot to every buyer viewing the specified stall.
    /// </summary>
    public Task PublishSnapshotAsync(long stallId, PlayerStallBuyerSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        List<Func<PlayerStallBuyerSnapshot, Task>> callbacks = CollectSnapshotCallbacks(stallId);
        return InvokeSnapshotCallbacksAsync(callbacks, snapshot);
    }

    /// <summary>
    /// Sends a purchase result to a specific buyer session.
    /// </summary>
    public Task PublishPurchaseResultAsync(Guid sessionId, PlayerStallPurchaseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        Func<PlayerStallPurchaseResult, Task>? callback = null;

        lock (_syncRoot)
        {
            if (_buyerSessions.TryGetValue(sessionId, out BuyerSubscription? subscription) && subscription is not null)
            {
                callback = subscription.Callbacks.OnPurchaseResult;
            }
        }

        return callback is null ? Task.CompletedTask : SafeInvokeAsync(callback, result);
    }

    /// <summary>
    /// Handles a purchase request raised by a buyer presenter.
    /// </summary>
    public async Task<PlayerStallPurchaseResult> RequestPurchaseAsync(PlayerStallPurchaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        bool foundSubscription;
        BuyerSubscription? subscription;
        lock (_syncRoot)
        {
            foundSubscription = _buyerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (!foundSubscription || subscription is null)
        {
            return PlayerStallPurchaseResult.Fail("Your stall session is no longer valid.", ColorConstants.Orange);
        }

        if (subscription.StallId != request.StallId)
        {
            return PlayerStallPurchaseResult.Fail("Your stall session is no longer valid.", ColorConstants.Orange);
        }

        if (subscription.Persona != request.BuyerPersona)
        {
            return PlayerStallPurchaseResult.Fail("We couldn't verify your stall session identity.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.BuyerPersona, out Guid personaGuid))
        {
            return PlayerStallPurchaseResult.Fail("We couldn't verify your persona for that purchase.",
                ColorConstants.Orange);
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            return PlayerStallPurchaseResult.Fail("You must be logged in as that persona to make purchases.",
                ColorConstants.Orange);
        }

        NwCreature? buyerCreature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (buyerCreature is null)
        {
            return PlayerStallPurchaseResult.Fail("You must be possessing your character to make purchases.",
                ColorConstants.Orange);
        }

        PlayerStall? stall = _shops.GetShopById(request.StallId);
        if (stall is null)
        {
            return PlayerStallPurchaseResult.Fail("This stall is no longer available.", ColorConstants.Orange);
        }

        if (!IsStallOpen(stall))
        {
            return PlayerStallPurchaseResult.Fail("This stall is currently closed for business.",
                ColorConstants.Orange);
        }

        StallProduct? product = _shops.GetProductById(request.StallId, request.ProductId);
        if (product is null || !product.IsActive)
        {
            return PlayerStallPurchaseResult.Fail("That item is no longer for sale.", ColorConstants.Orange);
        }

        int quantity = Math.Max(request.Quantity, 1);
        if (quantity > product.Quantity)
        {
            return PlayerStallPurchaseResult.Fail("Another buyer just claimed the last one.", ColorConstants.Orange);
        }


        int unitPrice = Math.Max(product.Price, 0);
        int totalPrice = unitPrice * quantity;
        bool productWillBeDepleted = product.Quantity - quantity <= 0;

        bool paymentCaptured = false;

        if (totalPrice > 0)
        {
            if (!await TryWithdrawGoldAsync(buyerCreature, totalPrice).ConfigureAwait(false))
            {
                return PlayerStallPurchaseResult.Fail("You cannot afford that purchase.", ColorConstants.Orange);
            }

            paymentCaptured = true;
        }

        NwItem? deliveredItem = null;

        try
        {
            deliveredItem = await StallProductRestorer.RestoreItemAsync(product, buyerCreature, quantity).ConfigureAwait(false);
            if (deliveredItem is null)
            {
                if (paymentCaptured)
                {
                    await RefundGoldAsync(buyerCreature, totalPrice).ConfigureAwait(false);
                }

                return PlayerStallPurchaseResult.Fail("The stallkeeper cannot produce that item right now.",
                    ColorConstants.Orange);
            }

            DateTime now = DateTime.UtcNow;
            int saleProceeds = totalPrice;
            int escrowPortion = 0;
            int depositPortion = 0;
            Guid? depositAccountId = null;
            bool localEscrowUpdated = false;

            bool updated = _shops.UpdateStallAndProduct(stall.Id, product.Id, (persistedStall, persistedProduct) =>
            {
                if (!persistedProduct.IsActive || persistedProduct.Quantity < quantity)
                {
                    return false;
                }

                persistedProduct.Quantity -= quantity;
                if (persistedProduct.Quantity <= 0)
                {
                    persistedProduct.Quantity = 0;
                    persistedProduct.SoldOutUtc ??= now;
                }

                persistedStall.LifetimeGrossSales += totalPrice;
                persistedStall.LifetimeNetEarnings += totalPrice;
                persistedStall.CurrentTenureGrossSales += totalPrice;
                persistedStall.CurrentTenureNetEarnings += totalPrice;

                if (persistedStall.HoldEarningsInStall || !persistedStall.CoinHouseAccountId.HasValue)
                {
                    escrowPortion = saleProceeds;
                    persistedStall.EscrowBalance += saleProceeds;
                }
                else
                {
                    depositPortion = saleProceeds;
                    depositAccountId = persistedStall.CoinHouseAccountId;
                }

                return true;
            });

            if (!updated)
            {
                if (paymentCaptured)
                {
                    await RefundGoldAsync(buyerCreature, totalPrice).ConfigureAwait(false);
                }

                if (deliveredItem is not null)
                {
                    await DestroyItemAsync(deliveredItem).ConfigureAwait(false);
                }

                return PlayerStallPurchaseResult.Fail("Another buyer just claimed that item.", ColorConstants.Orange);
            }

            if (depositPortion > 0 && depositAccountId is Guid accountId)
            {
                int attemptedDeposit = depositPortion;
                bool depositSucceeded = await TryDepositToCoinhouseAccountAsync(stall, accountId, attemptedDeposit)
                    .ConfigureAwait(false);

                if (!depositSucceeded)
                {
                    bool escrowPersisted = _shops.UpdateShop(stall.Id,
                        persisted => { persisted.EscrowBalance += attemptedDeposit; });

                    if (!escrowPersisted)
                    {
                        Log.Error(
                            "Failed to move stall proceeds into escrow after coinhouse deposit failure for stall {StallId}.",
                            stall.Id);
                    }
                    else
                    {
                        escrowPortion += attemptedDeposit;
                        stall.EscrowBalance += attemptedDeposit;
                        localEscrowUpdated = true;
                    }

                    depositPortion = 0;
                }
            }

            if (escrowPortion > 0 && !localEscrowUpdated)
            {
                stall.EscrowBalance += escrowPortion;
                localEscrowUpdated = true;
            }

            stall.LifetimeGrossSales += totalPrice;
            stall.LifetimeNetEarnings += totalPrice;
            stall.CurrentTenureGrossSales += totalPrice;
            stall.CurrentTenureNetEarnings += totalPrice;

            // Resolve both the display name (potentially disguised) and original name (for DM auditing)
            string buyerDisplayName = await ResolveBuyerDisplayNameAsync(buyerCreature, player).ConfigureAwait(false);
            string buyerOriginalName = await ResolveBuyerOriginalNameAsync(buyerCreature, player).ConfigureAwait(false);

            StallTransaction transaction = new()
            {
                StallId = stall.Id,
                StallProductId = product.Id,
                BuyerPersonaId = request.BuyerPersona.ToString(),
                BuyerDisplayName = buyerDisplayName,
                Quantity = quantity,
                GrossAmount = totalPrice,
                EscrowAmount = escrowPortion,
                DepositAmount = depositPortion,
                FeeAmount = 0,
                OccurredAtUtc = now
            };

            _shops.SaveTransaction(transaction);

            PlayerStallLedgerEntry saleLedgerEntry = BuildSaleLedgerEntry(
                stall.Id,
                stall.OwnerCharacterId,
                stall.OwnerPersonaId,
                product,
                transaction,
                request.BuyerPersona,
                buyerOriginalName,
                quantity,
                totalPrice,
                escrowPortion,
                depositPortion,
                now);

            _shops.AddLedgerEntry(saleLedgerEntry);

            if (productWillBeDepleted)
            {
                _shops.RemoveProductFromShop(stall.Id, product.Id);
            }

            PlayerStall? refreshedStall = _shops.GetShopWithMembers(stall.Id) ?? stall;
            List<StallProduct> refreshedProducts = _shops.ProductsForShop(stall.Id) ?? new List<StallProduct>();

            PlayerStallBuyerSnapshot snapshot = await BuildSnapshotAsync(
                refreshedStall,
                refreshedProducts,
                request.BuyerPersona,
                player,
                buyerCreature).ConfigureAwait(false);

            await PublishSellerSnapshotsAsync(
                stall.Id,
                refreshedStall,
                refreshedProducts).ConfigureAwait(false);

            string message = BuildSuccessMessage(product, totalPrice);
            return PlayerStallPurchaseResult.Ok(snapshot, message, ColorConstants.Lime);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled error completing stall purchase for stall {StallId}, product {ProductId}.",
                request.StallId,
                request.ProductId);

            if (paymentCaptured)
            {
                await RefundGoldAsync(buyerCreature, totalPrice).ConfigureAwait(false);
            }

            if (deliveredItem is not null)
            {
                await DestroyItemAsync(deliveredItem).ConfigureAwait(false);
            }

            return PlayerStallPurchaseResult.Fail("We couldn't complete that purchase.", ColorConstants.Orange);
        }
    }

    /// <summary>
    /// Returns a fresh seller snapshot for the specified session.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestSellerSnapshotAsync(Guid sessionId)
    {
        SellerSubscription? subscription;

        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(sessionId, out subscription);
        }

        if (subscription is null)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        PlayerStall? stall = _shops.GetShopWithMembers(subscription.StallId);
        if (stall is null)
        {
            return PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);
        }

        List<StallProduct> products = _shops.ProductsForShop(subscription.StallId) ?? new List<StallProduct>();
        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            stall,
            products,
            subscription.Persona,
            null).ConfigureAwait(false);

        return PlayerStallSellerOperationResult.Ok(snapshot);
    }

    /// <summary>
    /// Handles seller price update requests raised by the presenter.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestUpdatePriceAsync(PlayerStallSellerPriceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        UpdateStallProductPriceRequest serviceRequest = new(
            request.StallId,
            request.ProductId,
            request.SellerPersona,
            request.NewPrice);

        PlayerStallServiceResult serviceResult = await _stallService
            .UpdateProductPriceAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to update stall product price.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.SellerPersona,
            request.ProductId).ConfigureAwait(false);
        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            "Price updated.",
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to change how stall rent is funded.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestUpdateRentSourceAsync(
        PlayerStallRentSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        Guid? coinhouseAccountId = null;

        if (request.RentFromCoinhouse)
        {
            if (!TryResolveCoinhouseTag(stall, out CoinhouseTag coinhouseTag))
            {
                PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                    "This stall is not linked to a coinhouse; rent can only use stall earnings.",
                    ColorConstants.Orange);

                await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure)
                    .ConfigureAwait(false);
                return failure;
            }

            Guid accountId = PersonaAccountId.ForCoinhouse(request.SellerPersona, coinhouseTag);
            CoinhouseAccountDto? account = await _coinhouses
                .GetAccountForAsync(accountId, CancellationToken.None)
                .ConfigureAwait(false);

            if (account is null)
            {
                PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                    "Open or join a coinhouse account in this settlement to enable automatic rent payments.",
                    ColorConstants.Orange);

                await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure)
                    .ConfigureAwait(false);
                return failure;
            }

            coinhouseAccountId = account.Id;
        }

        bool holdEarningsInStall = stall.HoldEarningsInStall;

        UpdateStallRentSettingsRequest serviceRequest = new(
            request.StallId,
            request.SellerPersona,
            coinhouseAccountId,
            holdEarningsInStall);

        PlayerStallServiceResult serviceResult = await _stallService
            .UpdateRentSettingsAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to update stall rent settings.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.SellerPersona,
            null).ConfigureAwait(false);

        string message = request.RentFromCoinhouse
            ? "Rent will now use your coinhouse account."
            : "Rent will now use stall earnings.";

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to update whether stall earnings are retained in escrow.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestUpdateHoldEarningsAsync(
        PlayerStallHoldEarningsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        string personaId = request.SellerPersona.ToString();

        bool canConfigure = string.Equals(stall.OwnerPersonaId, personaId, StringComparison.OrdinalIgnoreCase);

        if (!canConfigure && stall.Members is not null)
        {
            foreach (PlayerStallMember member in stall.Members.Where(m => m is not null))
            {
                if (member.RevokedUtc.HasValue)
                {
                    continue;
                }

                if (!string.Equals(member.PersonaId, personaId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                canConfigure = member.CanConfigureSettings;
                break;
            }
        }

        if (!canConfigure)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You do not have permission to change how this stall handles earnings.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        Guid? coinhouseAccountId = stall.CoinHouseAccountId;

        if (!request.HoldEarningsInStall)
        {
            if (!TryResolveCoinhouseTag(stall, out CoinhouseTag coinhouseTag))
            {
                PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                    "This stall is not linked to a coinhouse; profits must remain in escrow.",
                    ColorConstants.Orange);

                await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure)
                    .ConfigureAwait(false);
                return failure;
            }

            Guid accountId = PersonaAccountId.ForCoinhouse(request.SellerPersona, coinhouseTag);
            CoinhouseAccountDto? account = await _coinhouses
                .GetAccountForAsync(accountId, CancellationToken.None)
                .ConfigureAwait(false);

            if (account is null)
            {
                PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                    "Open or join a coinhouse account in this settlement to automatically deposit profits.",
                    ColorConstants.Orange);

                await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure)
                    .ConfigureAwait(false);
                return failure;
            }

            coinhouseAccountId = account.Id;
        }

        UpdateStallRentSettingsRequest serviceRequest = new(
            request.StallId,
            request.SellerPersona,
            coinhouseAccountId,
            request.HoldEarningsInStall);

        PlayerStallServiceResult serviceResult = await _stallService
            .UpdateRentSettingsAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to update stall earnings handling.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.SellerPersona,
            null).ConfigureAwait(false);

        string message = request.HoldEarningsInStall
            ? "Stall profits will now remain in escrow until you withdraw them."
            : "Stall profits will now deposit to your coinhouse account as sales complete.";

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to rename the stall.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestRenameStallAsync(
        PlayerStallRenameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        RenameStallRequest serviceRequest = new(
            request.StallId,
            request.SellerPersona,
            request.CustomDisplayName,
            stall.AreaResRef,
            stall.Tag);

        PlayerStallServiceResult serviceResult = await _stallService
            .RenameStallAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to rename the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.SellerPersona,
            null).ConfigureAwait(false);

        string displayedName = string.IsNullOrWhiteSpace(request.CustomDisplayName)
            ? $"{stall.OwnerDisplayName}'s Stall"
            : request.CustomDisplayName;

        string message = string.IsNullOrWhiteSpace(request.CustomDisplayName)
            ? "Stall name has been reset to default."
            : $"Stall has been renamed to '{displayedName}'.";

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to withdraw stall earnings.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestWithdrawEarningsAsync(PlayerStallWithdrawRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwCreature? sellerCreature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (sellerCreature is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be possessing your character to withdraw earnings.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        string personaId = request.SellerPersona.ToString();
        bool canCollect = string.Equals(stall.OwnerPersonaId, personaId, StringComparison.OrdinalIgnoreCase);

        if (!canCollect && stall.Members is not null)
        {
            foreach (PlayerStallMember member in stall.Members.Where(m => m is not null))
            {
                if (member.RevokedUtc.HasValue)
                {
                    continue;
                }

                if (!string.Equals(member.PersonaId, personaId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                canCollect = member.CanCollectEarnings;
                break;
            }
        }

        if (!canCollect)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You do not have permission to withdraw stall earnings.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (request.RequestedAmount is int requestedAmount && requestedAmount <= 0)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "Withdrawal amount must be greater than zero.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        WithdrawStallEarningsRequest serviceRequest = new(
            request.StallId,
            request.SellerPersona,
            request.RequestedAmount);

        PlayerStallServiceResult serviceResult = await _stallService
            .WithdrawEarningsAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to withdraw stall earnings.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (serviceResult.Data is not { } data ||
            !data.TryGetValue("amount", out object? amountObject) ||
            amountObject is not int amount ||
            amount <= 0)
        {
            Log.Warn("Withdrawal response for stall {StallId} did not include a valid amount.", request.StallId);

            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't determine how much gold to withdraw.",
                ColorConstants.Red);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        bool wasPartial = data.TryGetValue("partial", out object? partialObject) && partialObject is bool partial &&
                          partial;

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        await RefundGoldAsync(sellerCreature, amount).ConfigureAwait(false);

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.SellerPersona,
            null).ConfigureAwait(false);

        string message = wasPartial
            ? string.Format(CultureInfo.InvariantCulture, "Withdrew {0:n0} gp (limited to available stall earnings).",
                amount)
            : string.Format(CultureInfo.InvariantCulture, "Withdrew {0:n0} gp from stall earnings.", amount);

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to deposit gold into stall escrow for rent payment.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestDepositRentAsync(PlayerStallDepositRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.DepositorPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.DepositorPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwCreature? depositorCreature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (depositorCreature is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be possessing your character to deposit rent.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (request.DepositAmount <= 0)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "Deposit amount must be greater than zero.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        // Check if player has enough gold
        int playerGold = (int)Math.Min(depositorCreature.Gold, int.MaxValue);
        if (playerGold < request.DepositAmount)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                $"You only have {playerGold:N0} gp, but tried to deposit {request.DepositAmount:N0} gp.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        // Validate with domain aggregate
        PlayerStallAggregate aggregate = PlayerStallAggregate.FromEntity(stall);
        string personaId = request.DepositorPersona.ToString();
        PlayerStallDomainResult<PlayerStallDeposit> domainResult =
            aggregate.TryDepositToEscrow(personaId, request.DepositAmount);

        if (!domainResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                domainResult.ErrorMessage ?? "Deposit validation failed.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        // Deduct gold from player
        depositorCreature.Gold -= (uint)request.DepositAmount;

        // Execute deposit command
        DepositStallRentCommand command = DepositStallRentCommand.Create(
            request.StallId,
            request.DepositAmount,
            personaId,
            request.DepositorDisplayName,
            DateTime.UtcNow);

        CommandResult commandResult = await _worldEngine.ExecuteAsync(command).ConfigureAwait(false);

        if (!commandResult.Success)
        {
            // Refund the gold if command failed
            depositorCreature.Gold += (uint)request.DepositAmount;

            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                commandResult.ErrorMessage ?? "Failed to record deposit.",
                ColorConstants.Red);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        // Refresh stall data
        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.DepositorPersona,
            null).ConfigureAwait(false);

        string message = string.Format(CultureInfo.InvariantCulture,
            "Deposited {0:N0} gp to stall escrow. New balance: {1:N0} gp.",
            request.DepositAmount,
            updatedStall.EscrowBalance);

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to list an inventory item for sale.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestListInventoryItemAsync(
        PlayerStallSellerListItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (request.Price <= 0)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "Listing price must be greater than zero.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwCreature? sellerCreature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (sellerCreature is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be possessing your character to list items.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (string.IsNullOrWhiteSpace(request.ItemObjectId))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't locate that inventory item.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwItem? item;
        await NwTask.SwitchToMainThread();
        try
        {
            item = NWScript.StringToObject(request.ItemObjectId).ToNwObject<NwItem>();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to hydrate inventory item {ObjectId} for stall listing.", request.ItemObjectId);
            item = null;
        }

        if (item is null || !item.IsValid)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "That inventory item is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (!IsItemOwnedByCreature(item, sellerCreature))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must hold the item to list it for sale.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (!PlayerStallInventoryPolicy.IsItemAllowed(item))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "That item cannot be listed for sale.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        string resRef = item.ResRef?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(resRef))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "That item is missing a valid resource reference.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }


        string? description = string.IsNullOrWhiteSpace(item.Description) ? null : item.Description.Trim();

        // Append item properties to description
        List<string> itemProperties = ItemPropertyHelper.ItemPropertyLabelsFor(item);
        if (itemProperties.Count > 0)
        {
            StringBuilder descBuilder = new();
            if (!string.IsNullOrWhiteSpace(description))
            {
                descBuilder.AppendLine(description);
                descBuilder.AppendLine();
            }
            descBuilder.AppendLine("Properties:");
            foreach (string property in itemProperties)
            {
                descBuilder.AppendLine($"  • {property}");
            }
            description = descBuilder.ToString().Trim();
        }

        int quantity = Math.Max(item.StackSize, 1);
        int? baseItemType = item.BaseItem is null ? null : (int)item.BaseItem.ItemType;

        // Capture original item name using rename service
        string? originalName = _renameService.GetOriginalName(item);
        string displayName = string.IsNullOrWhiteSpace(originalName) ? item.Name : originalName.Trim();

        // Serialize as JSON (consistent with NPC shop system and legacy records).
        // Avoids the native GFF binary format which can crash the engine when
        // legacy JSON records are later fed into NwItem.Deserialize.
        Json serialized = NWScript.ObjectToJson(item);
        string payload = serialized.Dump();
        byte[] itemData = Encoding.UTF8.GetBytes(payload);

        List<StallProduct> existingProducts = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();
        int sortOrder = existingProducts.Count == 0 ? 0 : existingProducts.Max(p => p.SortOrder) + 1;
        string consignorDisplayName = ResolveSellerDisplayName(stall, request.SellerPersona);
        DateTime timestamp = DateTime.UtcNow;


        ListStallProductRequest serviceRequest = new(
            request.StallId,
            resRef,
            originalName!,
            description,
            request.Price,
            quantity,
            baseItemType,
            itemData,
            request.SellerPersona,
            consignorDisplayName,
            null,
            sortOrder,
            true,
            timestamp,
            timestamp,
            originalName);

        PlayerStallServiceResult serviceResult = await _stallService
            .ListProductAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to list that item.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        long? newProductId = null;
        if (serviceResult.Data is not null && serviceResult.Data.TryGetValue("productId", out object? productIdObj))
        {
            try
            {
                newProductId = Convert.ToInt64(productIdObj, CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to parse new product id after listing item on stall {StallId}.", request.StallId);
            }
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> updatedProducts = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        await NwTask.SwitchToMainThread();
        if (item.IsValid)
        {
            item.Destroy();
        }

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            updatedProducts,
            request.SellerPersona,
            newProductId).ConfigureAwait(false);
        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            string.Format(
                CultureInfo.InvariantCulture,
                "Listed {0} for {1:n0} gp.",
                displayName,
                request.Price),
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            updatedProducts,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to reclaim an existing listing.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestRetrieveProductAsync(
        PlayerStallSellerRetrieveProductRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be logged in as that persona to manage the stall.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        StallProduct? product = _shops.GetProductById(request.StallId, request.ProductId);
        if (product is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "That listing is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStallAggregate aggregate = PlayerStallAggregate.FromEntity(stall);
        PlayerStallDomainResult<bool> domainResult =
            aggregate.TryReclaimProduct(request.SellerPersona.ToString(), product);
        if (!domainResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                domainResult.ErrorMessage ?? "You cannot manage that listing.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        if (product.Quantity <= 0)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "That listing no longer has any stock to reclaim.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        NwCreature? sellerCreature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (sellerCreature is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "You must be possessing your character to reclaim listings.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        bool flagged = _shops.UpdateStallAndProduct(request.StallId, product.Id, (persistedStall, persistedProduct) =>
        {
            PlayerStallAggregate updateAggregate = PlayerStallAggregate.FromEntity(persistedStall);
            PlayerStallDomainResult<bool> updateResult =
                updateAggregate.TryReclaimProduct(request.SellerPersona.ToString(), persistedProduct);

            if (!updateResult.Success)
            {
                return false;
            }

            if (persistedProduct.Quantity <= 0)
            {
                return false;
            }

            if (!persistedProduct.IsActive)
            {
                return false;
            }

            persistedProduct.IsActive = false;
            return true;
        });

        if (!flagged)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't update that listing just yet.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        product.IsActive = false;

        NwItem? restoredItem =
            await StallProductRestorer.RestoreItemAsync(product, sellerCreature, product.Quantity).ConfigureAwait(false);
        if (restoredItem is null)
        {
            bool reverted = _shops.UpdateStallAndProduct(request.StallId, product.Id,
                (persistedStall, persistedProduct) =>
                {
                    if (persistedProduct.Id != product.Id || persistedProduct.StallId != request.StallId)
                    {
                        return false;
                    }

                    persistedProduct.IsActive = true;
                    return true;
                });

            if (reverted)
            {
                product.IsActive = true;
            }

            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "We couldn't return that item right now.",
                ColorConstants.Red);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        await ApplyReclaimedItemMetadataAsync(restoredItem, stall, product).ConfigureAwait(false);

        _shops.RemoveProductFromShop(request.StallId, product.Id);

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId) ?? stall;
        List<StallProduct> updatedProducts = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            updatedProducts,
            request.SellerPersona,
            null).ConfigureAwait(false);

        string productName = string.IsNullOrWhiteSpace(product.Name) ? product.ResRef : product.Name;
        string message = string.Format(CultureInfo.InvariantCulture, "Returned {0} to your inventory.", productName);

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            updatedProducts,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to add a member to the stall.
    /// Only the stall owner can add members.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestAddMemberAsync(PlayerStallAddMemberRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.RequestorPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        AddStallMemberRequest serviceRequest = new(
            request.StallId,
            request.RequestorPersona,
            request.MemberPersona,
            request.MemberDisplayName);

        PlayerStallServiceResult serviceResult = await _stallService
            .AddMemberAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to add member.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.RequestorPersona,
            null).ConfigureAwait(false);

        string message = string.Format(CultureInfo.InvariantCulture, "{0} has been added as a stall member.", request.MemberDisplayName);

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            message,
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to remove a member from the stall.
    /// Only the stall owner can remove members.
    /// </summary>
    public async Task<PlayerStallSellerOperationResult> RequestRemoveMemberAsync(PlayerStallRemoveMemberRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.RequestorPersona)
        {
            return PlayerStallSellerOperationResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        RemoveStallMemberRequest serviceRequest = new(
            request.StallId,
            request.RequestorPersona,
            PersonaId.Parse(request.MemberPersonaId));

        PlayerStallServiceResult serviceResult = await _stallService
            .RemoveMemberAsync(serviceRequest)
            .ConfigureAwait(false);

        if (!serviceResult.Success)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                serviceResult.ErrorMessage ?? "Failed to remove member.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        PlayerStall? updatedStall = _shops.GetShopWithMembers(request.StallId);
        if (updatedStall is null)
        {
            PlayerStallSellerOperationResult failure = PlayerStallSellerOperationResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);

            await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, failure).ConfigureAwait(false);
            return failure;
        }

        List<StallProduct> products = _shops.ProductsForShop(request.StallId) ?? new List<StallProduct>();

        PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
            updatedStall,
            products,
            request.RequestorPersona,
            null).ConfigureAwait(false);

        PlayerStallSellerOperationResult result = PlayerStallSellerOperationResult.Ok(
            snapshot,
            "Member has been removed from the stall.",
            ColorConstants.Lime);

        await PublishSellerOperationAsync(subscription.Callbacks.OnOperationResult, result).ConfigureAwait(false);

        await PublishSellerSnapshotsAsync(
            request.StallId,
            updatedStall,
            products,
            request.SessionId).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Handles seller requests to close the stall and retrieve all items.
    /// Items that do not fit in the player's inventory are sent to the Market Reeve lockup.
    /// Escrow balance is withdrawn directly to the player's gold.
    /// </summary>
    public async Task<PlayerStallCloseAndRetrieveAllResult> RequestCloseStallAndRetrieveAllAsync(
        PlayerStallCloseAndRetrieveAllRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        SellerSubscription? subscription;
        lock (_syncRoot)
        {
            _sellerSessions.TryGetValue(request.SessionId, out subscription);
        }

        if (subscription is null || subscription.StallId != request.StallId ||
            subscription.Persona != request.SellerPersona)
        {
            return PlayerStallCloseAndRetrieveAllResult.Fail(
                "Your stall session is no longer valid.",
                ColorConstants.Orange);
        }

        if (!TryResolvePersonaGuid(request.SellerPersona, out Guid personaGuid))
        {
            return PlayerStallCloseAndRetrieveAllResult.Fail(
                "We couldn't verify your persona for that action.",
                ColorConstants.Orange);
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            return PlayerStallCloseAndRetrieveAllResult.Fail(
                "You must be logged in as that persona to close the stall.",
                ColorConstants.Orange);
        }

        NwCreature? sellerCreature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (sellerCreature is null)
        {
            return PlayerStallCloseAndRetrieveAllResult.Fail(
                "You must be possessing your character to close the stall.",
                ColorConstants.Orange);
        }

        PlayerStall? stall = _shops.GetShopWithMembers(request.StallId);
        if (stall is null)
        {
            return PlayerStallCloseAndRetrieveAllResult.Fail(
                "This stall is no longer available.",
                ColorConstants.Orange);
        }

        // Only the owner can close the stall
        string personaId = request.SellerPersona.ToString();
        bool isOwner = string.Equals(stall.OwnerPersonaId, personaId, StringComparison.OrdinalIgnoreCase);

        if (!isOwner)
        {
            return PlayerStallCloseAndRetrieveAllResult.Fail(
                "Only the stall owner can close the stall and retrieve all items.",
                ColorConstants.Orange);
        }

        // Get all products with stock
        List<StallProduct>? allProducts = _shops.ProductsForShop(request.StallId);
        List<StallProduct> productsToRetrieve = allProducts?
            .Where(p => p.Quantity > 0)
            .ToList() ?? new List<StallProduct>();

        int itemsReturned = 0;
        int itemsSentToReeve = 0;
        List<StallProduct> productsReturned = new();
        List<StallProduct> productsSentToReeve = new();

        // Try to restore each product to the player's inventory
        foreach (StallProduct product in productsToRetrieve)
        {
            // First, flag the product as inactive
            bool flagged = _shops.UpdateStallAndProduct(request.StallId, product.Id, (persistedStall, persistedProduct) =>
            {
                if (persistedProduct.Quantity <= 0 || !persistedProduct.IsActive)
                {
                    return false;
                }

                persistedProduct.IsActive = false;
                return true;
            });

            if (!flagged)
            {
                continue;
            }

            product.IsActive = false;

            // Try to restore item to player's inventory
            NwItem? restoredItem = await StallProductRestorer.RestoreItemAsync(product, sellerCreature, product.Quantity)
                .ConfigureAwait(false);

            if (restoredItem is not null)
            {
                // Successfully returned to player
                await ApplyReclaimedItemMetadataAsync(restoredItem, stall, product).ConfigureAwait(false);
                _shops.RemoveProductFromShop(request.StallId, product.Id);
                productsReturned.Add(product);
                itemsReturned += product.Quantity;
            }
            else
            {
                // Could not fit in inventory - send to reeve lockup
                productsSentToReeve.Add(product);
                itemsSentToReeve += product.Quantity;
            }
        }

        // Send overflow items to the reeve lockup
        if (productsSentToReeve.Count > 0)
        {
            int storedCount = await _lockupService.StoreSuspendedInventoryAsync(stall, productsSentToReeve)
                .ConfigureAwait(false);

            foreach (StallProduct product in productsSentToReeve)
            {
                _shops.RemoveProductFromShop(request.StallId, product.Id);
            }

            Log.Info(
                "Transferred {Count} overflow items to reeve lockup during stall closure for stall {StallId}.",
                storedCount,
                request.StallId);
        }

        // Withdraw escrow balance to player
        int goldWithdrawn = 0;
        if (stall.EscrowBalance > 0)
        {
            WithdrawStallEarningsRequest withdrawRequest = new(
                request.StallId,
                request.SellerPersona,
                null); // null means withdraw all

            PlayerStallServiceResult withdrawResult = await _stallService
                .WithdrawEarningsAsync(withdrawRequest)
                .ConfigureAwait(false);

            if (withdrawResult.Success &&
                withdrawResult.Data is { } data &&
                data.TryGetValue("amount", out object? amountObj) &&
                amountObj is int withdrawnAmount &&
                withdrawnAmount > 0)
            {
                await RefundGoldAsync(sellerCreature, withdrawnAmount).ConfigureAwait(false);
                goldWithdrawn = withdrawnAmount;
            }
        }

        // Release the stall
        ReleasePlayerStallRequest releaseRequest = new(
            request.StallId,
            request.SellerPersona,
            Force: false,
            ReleasedUtc: DateTime.UtcNow,
            AreaResRef: stall.AreaResRef,
            PlaceableTag: stall.Tag);

        PlayerStallServiceResult releaseResult = await _stallService
            .ReleaseAsync(releaseRequest)
            .ConfigureAwait(false);

        if (!releaseResult.Success)
        {
            Log.Warn(
                "Failed to release stall {StallId} after retrieving items: {Error}",
                request.StallId,
                releaseResult.ErrorMessage);

            return PlayerStallCloseAndRetrieveAllResult.Fail(
                releaseResult.ErrorMessage ?? "The stall could not be closed. Please try again.", ColorConstants.Orange);
        }

        // Build success message
        List<string> messageParts = new();

        if (itemsReturned > 0)
        {
            messageParts.Add(string.Format(CultureInfo.InvariantCulture, "{0:n0} item(s) returned to your inventory", itemsReturned));
        }

        if (itemsSentToReeve > 0)
        {
            messageParts.Add(string.Format(CultureInfo.InvariantCulture, "{0:n0} item(s) sent to the Market Reeve", itemsSentToReeve));
        }

        if (goldWithdrawn > 0)
        {
            messageParts.Add(string.Format(CultureInfo.InvariantCulture, "{0:n0} gp withdrawn", goldWithdrawn));
        }

        string message = messageParts.Count > 0
            ? "Stall closed. " + string.Join(", ", messageParts) + "."
            : "Stall closed.";

        return PlayerStallCloseAndRetrieveAllResult.Ok(
            itemsReturned,
            itemsSentToReeve,
            goldWithdrawn,
            message,
            ColorConstants.Lime);
    }

    private List<Func<PlayerStallBuyerSnapshot, Task>> CollectSnapshotCallbacks(long stallId)
    {
        List<Func<PlayerStallBuyerSnapshot, Task>> callbacks = new();

        lock (_syncRoot)
        {
            if (!_stallBuyers.TryGetValue(stallId, out HashSet<Guid>? sessions))
            {
                return callbacks;
            }

            foreach (Guid sessionId in sessions)
            {
                if (_buyerSessions.TryGetValue(sessionId, out BuyerSubscription? subscription) &&
                    subscription is not null)
                {
                    callbacks.Add(subscription.Callbacks.OnSnapshot);
                }
            }
        }

        return callbacks;
    }

    private static async Task InvokeSnapshotCallbacksAsync(
        IEnumerable<Func<PlayerStallBuyerSnapshot, Task>> callbacks,
        PlayerStallBuyerSnapshot snapshot)
    {
        foreach (Func<PlayerStallBuyerSnapshot, Task> callback in callbacks)
        {
            try
            {
                await callback(snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Buyer snapshot callback threw an exception.");
            }
        }
    }

    private static async Task SafeInvokeAsync(
        Func<PlayerStallPurchaseResult, Task> callback,
        PlayerStallPurchaseResult result)
    {
        try
        {
            await callback(result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Buyer purchase-result callback threw an exception.");
        }
    }

    private static async Task PublishSellerOperationAsync(
        Func<PlayerStallSellerOperationResult, Task> callback,
        PlayerStallSellerOperationResult result)
    {
        try
        {
            await callback(result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Seller operation callback threw an exception.");
        }
    }

    private static bool TryResolvePersonaGuid(PersonaId persona, out Guid guid)
    {
        try
        {
            guid = PersonaId.ToGuid(persona);
            return true;
        }
        catch (Exception)
        {
            guid = Guid.Empty;
            return false;
        }
    }

    private static bool IsStallOpen(PlayerStall stall)
    {
        return stall.IsActive && stall.SuspendedUtc is null;
    }

    private async Task<NwPlayer?> ResolvePlayerAsync(Guid personaGuid)
    {
        await NwTask.SwitchToMainThread();
        return _characters.TryGetPlayer(personaGuid, out NwPlayer? player) ? player : null;
    }

    private static async Task<NwCreature?> ResolveActiveCreatureAsync(NwPlayer player)
    {
        await NwTask.SwitchToMainThread();

        NwCreature? creature = player.ControlledCreature ?? player.LoginCreature;
        if (creature is null || !creature.IsValid)
        {
            return null;
        }

        return creature;
    }

    private static async Task<bool> TryWithdrawGoldAsync(NwCreature buyer, int amount)
    {
        if (amount <= 0)
        {
            return true;
        }

        await NwTask.SwitchToMainThread();

        if (buyer is not { IsValid: true })
        {
            return false;
        }

        uint required = (uint)amount;
        if (buyer.Gold < required)
        {
            return false;
        }

        buyer.Gold -= required;

        // Provide feedback to player
        NwPlayer? player = buyer.ControllingPlayer;
        if (player != null && player.IsValid)
        {
            player.SendServerMessage($"You pay {amount:N0} gp.", ColorConstants.Yellow);
        }

        return true;
    }

    private static async Task RefundGoldAsync(NwCreature buyer, int amount)
    {
        if (amount <= 0)
        {
            return;
        }

        await NwTask.SwitchToMainThread();

        if (buyer is not { IsValid: true })
        {
            return;
        }

        buyer.Gold += (uint)amount;

        // Provide feedback to player
        NwPlayer? player = buyer.ControllingPlayer;
        if (player != null && player.IsValid)
        {
            player.SendServerMessage($"You receive {amount:N0} gp back.", ColorConstants.Lime);
        }
    }

    private static async Task<NwItem?> TryCreateItemAsync(StallProduct product, NwCreature owner)
    {
        await NwTask.SwitchToMainThread();

        if (owner is not { IsValid: true })
        {
            return null;
        }

        Location? location = owner.Location;
        if (location is null)
        {
            return null;
        }

        try
        {
            NwItem? restored = DeserializeItem(product.ItemData, location);
            if (restored is { IsValid: true })
            {
                owner.AcquireItem(restored);
            }
            return restored;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to restore player stall item for product {ProductId}.", product.Id);
            return null;
        }
    }

    private static async Task DestroyItemAsync(NwItem item)
    {
        await NwTask.SwitchToMainThread();

        if (item.IsValid)
        {
            item.Destroy();
        }
    }

    /// <summary>
    /// Deserializes an item using its detected format. JSON is the standard format for
    /// both new and legacy records; binary GFF is supported for records written
    /// during the brief transition window when the stall system used <c>item.Serialize()</c>.
    /// </summary>
    /// <param name="itemData">The serialized item data.</param>
    /// <param name="location">The location where the item should be created.</param>
    /// <returns>The deserialized item, or null if deserialization failed.</returns>
    internal static NwItem? DeserializeItem(byte[] itemData, Location location)
    {
        return DeserializeItem(itemData, location,
            jsonText => Json.Parse(jsonText).ToNwObject<NwItem>(location),
            binaryData => NwItem.Deserialize(binaryData));
    }

    internal static NwItem? DeserializeItem(byte[] itemData, Location location,
        Func<string, NwItem?> deserializeJson, Func<byte[], NwItem?> deserializeBinary)
    {
        if (itemData is not { Length: > 0 })
        {
            return null;
        }

        int jsonOffset = GetItemJsonOffset(itemData);
        if (jsonOffset >= 0)
        {
            try
            {
                // Validate in managed code before passing data to the native JSON decoder.
                using JsonDocument document = JsonDocument.Parse(itemData.AsMemory(jsonOffset));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    Log.Warn("Stall item JSON must contain an object.");
                    return null;
                }

                string jsonText = Encoding.UTF8.GetString(itemData, jsonOffset, itemData.Length - jsonOffset);
                NwItem? item = deserializeJson(jsonText);
                if (item is { IsValid: true })
                {
                    return item;
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "JSON deserialization failed for stall item data.");
            }

            // The binary decoder expects GFF bytes and must never receive JSON, even on failure.
            return null;
        }

        // Preserve support for legacy binary records without cross-format fallback.
        try
        {
            NwItem? item = deserializeBinary(itemData);
            if (item is { IsValid: true })
            {
                Log.Info("Deserialized item {ItemName} using binary GFF format.", item.Name);
                item.Location = location;
                return item;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Binary GFF deserialization failed.");
        }

        Log.Error("Binary deserialization failed for item data ({ByteCount} bytes, first byte 0x{FirstByte:X2}).",
            itemData.Length, itemData[0]);
        return null;
    }

    internal static int GetItemJsonOffset(ReadOnlySpan<byte> itemData)
    {
        int offset = itemData.StartsWith("\uFEFF"u8) ? 3 : 0;
        while (offset < itemData.Length && itemData[offset] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            offset++;
        }

        return offset < itemData.Length && itemData[offset] is (byte)'{' or (byte)'[' ? offset : -1;
    }

    private static async Task<string> ResolveBuyerDisplayNameAsync(NwCreature creature, NwPlayer player)
    {
        await NwTask.SwitchToMainThread();

        if (creature is { IsValid: true })
        {
            // First check for a NWNX name override (disguise/alias)
            // This respects roleplay disguises set via Thousand Faces or Temporary Name Changer
            string nameOverride = RenamePlugin.GetPCNameOverride(creature);
            if (!string.IsNullOrWhiteSpace(nameOverride))
            {
                return nameOverride;
            }

            // Fall back to the character's original name
            if (!string.IsNullOrWhiteSpace(creature.Name))
            {
                return creature.Name;
            }
        }

        if (player.IsValid && !string.IsNullOrWhiteSpace(player.PlayerName))
        {
            return player.PlayerName;
        }

        return "Unknown buyer";
    }

    /// <summary>
    /// Gets the buyer's original (true) character name, ignoring any name overrides.
    /// Used for DM auditing purposes - this name is stored in metadata but not shown to players.
    /// </summary>
    private static async Task<string> ResolveBuyerOriginalNameAsync(NwCreature creature, NwPlayer player)
    {
        await NwTask.SwitchToMainThread();

        if (creature is { IsValid: true } && !string.IsNullOrWhiteSpace(creature.Name))
        {
            return creature.Name;
        }

        if (player.IsValid && !string.IsNullOrWhiteSpace(player.PlayerName))
        {
            return player.PlayerName;
        }

        return "Unknown buyer";
    }

    private static async Task<int> GetGoldOnHandAsync(NwCreature creature)
    {
        await NwTask.SwitchToMainThread();

        if (creature is not { IsValid: true })
        {
            return 0;
        }

        uint gold = creature.Gold;
        return gold >= int.MaxValue ? int.MaxValue : (int)gold;
    }

    private async Task<PlayerStallBuyerSnapshot> BuildSnapshotAsync(
        PlayerStall stall,
        IReadOnlyList<StallProduct> products,
        PersonaId persona,
        NwPlayer player,
        NwCreature creature)
    {
        string stallName = BuildStallName(stall);
        string? notice = BuildStallNotice(stall);

        string buyerName = await ResolveBuyerDisplayNameAsync(creature, player).ConfigureAwait(false);
        int goldOnHand = await GetGoldOnHandAsync(creature).ConfigureAwait(false);

        List<PlayerStallProductView> views = BuildProductViews(stall, products);

        PlayerStallSummary summary = new(
            stall.Id,
            stallName,
            null,
            stall.SettlementTag,
            notice);

        PlayerStallBuyerContext context = new(persona, buyerName, goldOnHand);

        return new PlayerStallBuyerSnapshot(summary, context, views);
    }

    private static string BuildStallName(PlayerStall stall)
    {
        if (!string.IsNullOrWhiteSpace(stall.OwnerDisplayName))
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}'s Stall", stall.OwnerDisplayName);
        }

        if (!string.IsNullOrWhiteSpace(stall.Tag))
        {
            return stall.Tag;
        }

        return string.Format(CultureInfo.InvariantCulture, "Stall #{0}", stall.Id);
    }

    private static string? BuildStallNotice(PlayerStall stall)
    {
        if (stall.SuspendedUtc.HasValue)
        {
            return "This stall is temporarily closed.";
        }

        return null;
    }

    private static List<PlayerStallProductView> BuildProductViews(PlayerStall stall,
        IReadOnlyList<StallProduct> products)
    {
        bool stallOpen = IsStallOpen(stall);
        IEnumerable<StallProduct> ordered = products
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Name);

        List<PlayerStallProductView> views = new();

        foreach (StallProduct product in ordered)
        {
            bool soldOut = product.Quantity <= 0 ||
                           (product.SoldOutUtc.HasValue && product.SoldOutUtc.Value <= DateTime.UtcNow);
            bool purchasable = stallOpen && product.IsActive && !soldOut;

            string name = string.IsNullOrWhiteSpace(product.Name) ? product.ResRef : product.Name;
            string? tooltip = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description;
            string? itemTypeName = BaseItemTypeNameResolver.GetDisplayName(product.BaseItemType);

            views.Add(new PlayerStallProductView(
                product.Id,
                name,
                Math.Max(0, product.Price),
                Math.Max(0, product.Quantity),
                soldOut,
                purchasable,
                tooltip,
                product.OriginalName,
                product.BaseItemType,
                itemTypeName,
                product.ItemData));
        }

        return views;
    }

    private static List<PlayerStallSellerProductView> BuildSellerProductViews(
        IReadOnlyList<StallProduct> products,
        bool canAdjustPrice)
    {
        IEnumerable<StallProduct> ordered = products
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Name);

        List<PlayerStallSellerProductView> views = new();

        foreach (StallProduct product in ordered)
        {
            bool soldOut = product.Quantity <= 0 ||
                           (product.SoldOutUtc.HasValue && product.SoldOutUtc.Value <= DateTime.UtcNow);

            string displayName = string.IsNullOrWhiteSpace(product.Name) ? product.ResRef : product.Name;
            string? tooltip = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description;
            string? itemTypeName = BaseItemTypeNameResolver.GetDisplayName(product.BaseItemType);

            views.Add(new PlayerStallSellerProductView(
                product.Id,
                displayName,
                Math.Max(0, product.Price),
                Math.Max(0, product.Quantity),
                product.IsActive,
                soldOut,
                product.SortOrder,
                tooltip,
                canAdjustPrice,
                product.BaseItemType,
                itemTypeName,
                product.ItemData));
        }

        return views;
    }

    private async Task PublishSellerSnapshotsAsync(
        long stallId,
        PlayerStall stall,
        IReadOnlyList<StallProduct> products,
        Guid? excludeSessionId = null)
    {
        List<(PlayerStallSellerEventCallbacks Callbacks, PersonaId Persona)> targets =
            CollectSellerCallbacks(stallId, excludeSessionId);

        foreach ((PlayerStallSellerEventCallbacks callbacks, PersonaId persona) in targets)
        {
            PlayerStallSellerSnapshot snapshot = await BuildSellerSnapshotAsync(
                stall,
                products,
                persona,
                null).ConfigureAwait(false);

            try
            {
                await callbacks.OnSnapshot(snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Seller snapshot callback threw an exception.");
            }
        }
    }

    private static async Task ApplyReclaimedItemMetadataAsync(NwItem item, PlayerStall stall, StallProduct product)
    {
        await NwTask.SwitchToMainThread();
        if (item is not { IsValid: true })
        {
            return;
        }

        string? personaId = !string.IsNullOrWhiteSpace(product.ConsignedByPersonaId)
            ? product.ConsignedByPersonaId
            : stall.OwnerPersonaId;

        if (!string.IsNullOrWhiteSpace(personaId))
        {
            NWScript.SetLocalString(item, PlayerStallItemLocals.ConsignorPersonaId, personaId);
        }

        NWScript.SetLocalString(item, PlayerStallItemLocals.SourceStallId,
            stall.Id.ToString(CultureInfo.InvariantCulture));
        NWScript.SetLocalString(item, PlayerStallItemLocals.SourceProductId,
            product.Id.ToString(CultureInfo.InvariantCulture));
    }

    private List<(PlayerStallSellerEventCallbacks Callbacks, PersonaId Persona)> CollectSellerCallbacks(
        long stallId,
        Guid? excludeSessionId)
    {
        List<(PlayerStallSellerEventCallbacks, PersonaId)> results = new();

        lock (_syncRoot)
        {
            if (!_stallSellers.TryGetValue(stallId, out HashSet<Guid>? sessions))
            {
                return results;
            }

            foreach (Guid sessionId in sessions)
            {
                if (excludeSessionId.HasValue && excludeSessionId.Value == sessionId)
                {
                    continue;
                }

                if (_sellerSessions.TryGetValue(sessionId, out SellerSubscription? subscription) &&
                    subscription is not null)
                {
                    results.Add((subscription.Callbacks, subscription.Persona));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Forces every seller session to refresh its snapshot for the specified stall.
    /// </summary>
    public async Task BroadcastSellerRefreshAsync(long stallId)
    {
        PlayerStall? stall = _shops.GetShopWithMembers(stallId);
        if (stall is null)
        {
            return;
        }

        IReadOnlyList<StallProduct> products = _shops.ProductsForShop(stallId) ?? new List<StallProduct>();
        await PublishSellerSnapshotsAsync(stallId, stall, products).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a seller snapshot for the specified stall and persona without registering a live session.
    /// </summary>
    public async Task<PlayerStallSellerSnapshot?> BuildSellerSnapshotForAsync(long stallId, PersonaId persona)
    {
        PlayerStall? stall = _shops.GetShopWithMembers(stallId);
        if (stall is null)
        {
            return null;
        }

        List<StallProduct> products = _shops.ProductsForShop(stallId) ?? new List<StallProduct>();
        return await BuildSellerSnapshotAsync(stall, products, persona, null).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a buyer snapshot for the specified stall and persona without registering a live session.
    /// </summary>
    public async Task<PlayerStallBuyerSnapshot?> BuildBuyerSnapshotForAsync(long stallId, PersonaId persona,
        NwPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);

        PlayerStall? stall = _shops.GetShopWithMembers(stallId);
        if (stall is null)
        {
            return null;
        }

        NwCreature? creature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (creature is null)
        {
            return null;
        }

        List<StallProduct> products = _shops.ProductsForShop(stallId) ?? new List<StallProduct>();
        return await BuildSnapshotAsync(stall, products, persona, player, creature).ConfigureAwait(false);
    }

    private async Task<PlayerStallSellerSnapshot> BuildSellerSnapshotAsync(
        PlayerStall stall,
        IReadOnlyList<StallProduct> products,
        PersonaId persona,
        long? selectedProductId)
    {
        string stallName = BuildStallName(stall);
        string? notice = BuildStallNotice(stall);

        PlayerStallSummary summary = new(
            stall.Id,
            stallName,
            null,
            stall.SettlementTag,
            notice);

        string sellerName = ResolveSellerDisplayName(stall, persona);
        PlayerStallSellerContext context = new(persona, sellerName);

        List<PlayerStallSellerProductView> views = BuildSellerProductViews(products, canAdjustPrice: true);
        IReadOnlyList<PlayerStallSellerInventoryItemView> inventory =
            await BuildInventoryItemsAsync(persona).ConfigureAwait(false);

        bool rentFromCoinhouse = stall.CoinHouseAccountId.HasValue;
        bool rentToggleVisible = false;
        bool rentToggleEnabled = false;
        string? rentToggleTooltip = null;

        bool holdToggleVisible = false;
        bool holdToggleEnabled = false;
        string holdToggleLabel = "Hold profits in stall escrow";
        string? holdToggleTooltip = null;

        int escrowBalance = Math.Max(0, stall.EscrowBalance);
        bool earningsRowVisible = false;
        bool withdrawEnabled = false;
        bool withdrawAllEnabled = false;
        string? earningsTooltip = null;

        string personaId = persona.ToString();

        bool isOwner = !string.IsNullOrWhiteSpace(stall.OwnerPersonaId) &&
                       string.Equals(stall.OwnerPersonaId, personaId, StringComparison.OrdinalIgnoreCase);

        bool canCollect = isOwner;
        bool canConfigure = isOwner;

        if (!isOwner && stall.Members is not null && stall.Members.Count > 0)
        {
            foreach (PlayerStallMember member in stall.Members.Where(m => m is not null))
            {
                if (member.RevokedUtc.HasValue)
                {
                    continue;
                }

                if (!string.Equals(member.PersonaId, personaId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                canCollect = member.CanCollectEarnings;
                canConfigure = member.CanConfigureSettings;
                break;
            }
        }

        bool hasCoinhouseLink = TryResolveCoinhouseTag(stall, out CoinhouseTag coinhouseTag);
        bool hasCoinhouseAccount = false;

        if (hasCoinhouseLink)
        {
            Guid accountId = PersonaAccountId.ForCoinhouse(persona, coinhouseTag);
            hasCoinhouseAccount = await _coinhouses
                .GetAccountForAsync(accountId, CancellationToken.None)
                .ConfigureAwait(false) is not null;
        }

        if (isOwner)
        {
            if (hasCoinhouseLink)
            {
                rentToggleVisible = true;
                rentToggleEnabled = hasCoinhouseAccount;
                rentToggleTooltip = hasCoinhouseAccount
                    ? rentFromCoinhouse
                        ? "Rent is currently charged to your coinhouse account."
                        : "Enable to charge rent to your coinhouse account instead of stall profits."
                    : "Open or join a coinhouse account in this settlement to enable automatic rent payments.";
            }
            else if (rentFromCoinhouse)
            {
                rentToggleVisible = true;
                rentToggleEnabled = false;
                rentToggleTooltip =
                    "This stall is not linked to a coinhouse; rent will continue to use stall earnings.";
            }
        }
        else if (rentFromCoinhouse)
        {
            rentToggleVisible = true;
            rentToggleEnabled = false;
            rentToggleTooltip = "Rent payments are charged to the owner's coinhouse account.";
        }

        bool holdEarnings = stall.HoldEarningsInStall;

        holdToggleVisible = canConfigure && (hasCoinhouseLink || rentFromCoinhouse);
        if (holdToggleVisible)
        {
            if (!hasCoinhouseLink && rentFromCoinhouse)
            {
                holdToggleEnabled = false;
                holdToggleTooltip = "This stall is not linked to a coinhouse; profits will remain in escrow.";
            }
            else
            {
                holdToggleEnabled = hasCoinhouseAccount;
                holdToggleTooltip = holdToggleEnabled
                    ? holdEarnings
                        ? "Profits remain in stall escrow until you withdraw them."
                        : "Profits will deposit to your coinhouse account automatically."
                    : "Link your coinhouse account in this settlement to change this option.";
            }
        }

        earningsRowVisible = canCollect;
        withdrawEnabled = canCollect && escrowBalance > 0;
        withdrawAllEnabled = withdrawEnabled;

        if (!canCollect)
        {
            earningsTooltip = "You do not have permission to withdraw stall earnings.";
        }
        else if (escrowBalance <= 0)
        {
            earningsTooltip = "No earnings are currently available to withdraw.";
        }

        IReadOnlyList<PlayerStallLedgerEntryView> ledgerEntries = BuildLedgerViews(stall.Id, stall.OwnerCharacterId);

        // Calculate gross profits for the current rental period
        int currentPeriodGrossProfits = CalculateCurrentPeriodGrossProfits(stall);

        bool depositEnabled = canCollect && stall.IsActive;
        string? depositTooltip = !canCollect
            ? "You do not have permission to deposit to this stall's escrow."
            : !stall.IsActive
                ? "This stall is not currently active."
                : "Deposit gold into stall escrow for rent payment.";

        // Build member views for the UI
        List<PlayerStallMemberView> memberViews = BuildMemberViews(stall, personaId, isOwner);
        bool canManageMembers = isOwner;

        // Rename is owner-only
        bool renameEnabled = isOwner;

        return new PlayerStallSellerSnapshot(
            summary,
            context,
            views,
            inventory,
            null,
            null,
            false,
            selectedProductId,
            rentFromCoinhouse,
            rentToggleVisible,
            rentToggleEnabled,
            rentToggleTooltip,
            holdEarnings,
            holdToggleVisible,
            holdToggleEnabled,
            holdToggleTooltip,
            holdToggleLabel,
            escrowBalance,
            currentPeriodGrossProfits,
            earningsRowVisible,
            withdrawEnabled,
            withdrawAllEnabled,
            earningsTooltip,
            depositEnabled,
            depositTooltip,
            ledgerEntries,
            memberViews,
            isOwner,
            canManageMembers,
            stall.CustomDisplayName,
            renameEnabled);
    }

    private static List<PlayerStallMemberView> BuildMemberViews(PlayerStall stall, string currentPersonaId, bool isOwner)
    {
        List<PlayerStallMemberView> views = new();

        if (stall.Members is null || stall.Members.Count == 0)
        {
            return views;
        }

        foreach (PlayerStallMember member in stall.Members.Where(m => m is not null))
        {
            if (member.RevokedUtc.HasValue)
            {
                continue;
            }

            bool memberIsOwner = !string.IsNullOrWhiteSpace(stall.OwnerPersonaId) &&
                                  string.Equals(stall.OwnerPersonaId, member.PersonaId, StringComparison.OrdinalIgnoreCase);

            // Owner can remove any non-owner member
            bool canRemove = isOwner && !memberIsOwner;

            views.Add(new PlayerStallMemberView(
                member.PersonaId,
                member.DisplayName,
                member.CanManageInventory,
                member.CanConfigureSettings,
                member.CanCollectEarnings,
                memberIsOwner,
                canRemove));
        }

        return views;
    }

    private int CalculateCurrentPeriodGrossProfits(PlayerStall stall)
    {
        // Determine the start of the current rental period
        DateTime periodStart = stall.LastRentPaidUtc ?? stall.LeaseStartUtc;

        // Sum all sales ledger entries since the period start
        if (stall.LedgerEntries == null || stall.LedgerEntries.Count == 0)
        {
            return 0;
        }

        int grossProfits = 0;
        foreach (PlayerStallLedgerEntry entry in stall.LedgerEntries)
        {
            if (entry.EntryType == PlayerStallLedgerEntryType.SaleGross &&
                entry.OccurredUtc >= periodStart &&
                entry.OwnerCharacterId == stall.OwnerCharacterId)
            {
                grossProfits += Math.Max(0, entry.Amount);
            }
        }

        return grossProfits;
    }

    private IReadOnlyList<PlayerStallLedgerEntryView> BuildLedgerViews(long stallId, Guid? ownerCharacterId)
    {
        IReadOnlyList<PlayerStallLedgerEntry> entries = _shops.GetLedgerEntries(stallId, ownerCharacterId, LedgerEntryLimit);
        if (entries.Count == 0)
        {
            return Array.Empty<PlayerStallLedgerEntryView>();
        }

        List<PlayerStallLedgerEntryView> views = new(entries.Count);

        foreach (PlayerStallLedgerEntry entry in entries)
        {
            string currency = string.IsNullOrWhiteSpace(entry.Currency) ? "gp" : entry.Currency!;

            views.Add(new PlayerStallLedgerEntryView(
                entry.Id,
                entry.OccurredUtc,
                entry.EntryType,
                entry.Amount,
                currency,
                entry.Description,
                entry.StallTransactionId,
                entry.MetadataJson));
        }

        return views;
    }

    private static PlayerStallLedgerEntry BuildSaleLedgerEntry(
        long stallId,
        Guid? ownerCharacterId,
        string? ownerPersonaId,
        StallProduct product,
        StallTransaction transaction,
        PersonaId buyerPersona,
        string buyerOriginalName,
        int quantity,
        int totalPrice,
        int escrowAmount,
        int depositAmount,
        DateTime occurredUtc)
    {
        string productName = string.IsNullOrWhiteSpace(product.Name) ? product.ResRef : product.Name;
        if (string.IsNullOrWhiteSpace(productName))
        {
            productName = "Unnamed item";
        }

        string quantityFragment = quantity > 1
            ? string.Format(CultureInfo.InvariantCulture, " x{0:n0}", Math.Max(1, quantity))
            : string.Empty;

        string buyerName = string.IsNullOrWhiteSpace(transaction.BuyerDisplayName)
            ? buyerPersona.ToString()
            : transaction.BuyerDisplayName.Trim();

        if (!string.IsNullOrWhiteSpace(buyerName))
        {
            buyerName = buyerName
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
        }

        if (string.IsNullOrWhiteSpace(buyerName))
        {
            buyerName = "Unknown buyer";
        }

        string description = string.Format(
            CultureInfo.InvariantCulture,
            "Sold {0}{1} to {2} for {3:n0} gp.",
            productName,
            quantityFragment,
            buyerName,
            Math.Max(0, totalPrice));

        // Include buyerOriginalName in metadata for DM auditing purposes
        // This allows DMs to identify the true character behind a disguise if needed
        var metadata = new
        {
            transactionId = transaction.Id,
            productId = product.Id,
            productName,
            quantity = Math.Max(1, quantity),
            buyerPersona = buyerPersona.ToString(),
            buyerName,
            buyerOriginalName,
            grossAmount = Math.Max(0, totalPrice),
            escrowAmount = Math.Max(0, escrowAmount),
            depositAmount = Math.Max(0, depositAmount)
        };

        return new PlayerStallLedgerEntry
        {
            StallId = stallId,
            OwnerCharacterId = ownerCharacterId,
            OwnerPersonaId = ownerPersonaId,
            EntryType = PlayerStallLedgerEntryType.SaleGross,
            Amount = Math.Max(0, totalPrice),
            Currency = "gp",
            Description = description,
            StallTransactionId = transaction.Id,
            OccurredUtc = occurredUtc,
            MetadataJson = JsonSerializer.Serialize(metadata)
        };
    }

    private async Task<bool> TryDepositToCoinhouseAccountAsync(PlayerStall stall, Guid accountId, int amount)
    {
        if (amount <= 0)
        {
            return true;
        }

        try
        {
            CoinhouseAccountDto? account = await _coinhouses
                .GetAccountForAsync(accountId, CancellationToken.None)
                .ConfigureAwait(false);

            if (account is null)
            {
                Log.Warn("Coinhouse account {AccountId} not found while depositing {Amount} gp for stall {StallId}.",
                    accountId, amount, stall.Id);
                return false;
            }

            DateTime timestamp = DateTime.UtcNow;

            CoinhouseAccountDto updatedAccount = account with
            {
                Debit = account.Debit + amount,
                LastAccessedAt = timestamp
            };

            await _coinhouses.SaveAccountAsync(updatedAccount, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to deposit {Amount} gp from stall {StallId} into coinhouse account {AccountId}.",
                amount, stall.Id, accountId);
            return false;
        }
    }

    private bool TryResolveCoinhouseTag(PlayerStall stall, out CoinhouseTag tag)
    {
        tag = default;

        if (string.IsNullOrWhiteSpace(stall.SettlementTag))
        {
            return false;
        }

        string raw = stall.SettlementTag.Trim();

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int settlementId) &&
            settlementId > 0)
        {
            try
            {
                SettlementId settlement = SettlementId.Parse(settlementId);
                CoinHouse? coinhouse = _coinhouses.GetSettlementCoinhouse(settlement);
                if (coinhouse is not null && !string.IsNullOrWhiteSpace(coinhouse.Tag))
                {
                    tag = CoinhouseTag.Parse(coinhouse.Tag);
                    return true;
                }

                Log.Debug("No coinhouse registered for settlement {SettlementId} while resolving stall {StallId}.",
                    settlementId, stall.Id);
                return false;
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Failed to resolve coinhouse for settlement {SettlementId} on stall {StallId}.",
                    settlementId, stall.Id);
                return false;
            }
        }

        try
        {
            tag = CoinhouseTag.Parse(raw);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Log.Warn(ex, "Invalid coinhouse tag '{Tag}' for stall {StallId}.", raw, stall.Id);
            return false;
        }
    }

    private async Task<IReadOnlyList<PlayerStallSellerInventoryItemView>> BuildInventoryItemsAsync(PersonaId persona)
    {
        List<PlayerStallSellerInventoryItemView> items = new();

        if (!TryResolvePersonaGuid(persona, out Guid personaGuid))
        {
            return items;
        }

        NwPlayer? player = await ResolvePlayerAsync(personaGuid).ConfigureAwait(false);
        if (player is null)
        {
            return items;
        }

        NwCreature? creature = await ResolveActiveCreatureAsync(player).ConfigureAwait(false);
        if (creature is null)
        {
            return items;
        }

        await NwTask.SwitchToMainThread();

        foreach (NwItem item in creature.Inventory.Items)
        {
            // Check if this item is a container with inventory
            if (item.HasInventory)
            {
                string containerName = string.IsNullOrWhiteSpace(item.Name) ? "Bag" : item.Name.Trim();

                foreach (NwItem containedItem in item.Inventory.Items)
                {
                    if (!PlayerStallInventoryPolicy.IsItemAllowed(containedItem))
                    {
                        continue;
                    }

                    string containedObjectId = NWScript.ObjectToString(containedItem);
                    string containedItemName = string.IsNullOrWhiteSpace(containedItem.Name)
                        ? containedItem.ResRef
                        : containedItem.Name.Trim();
                    string containedDisplayName = string.Format(CultureInfo.InvariantCulture, "{0} (in {1})", containedItemName, containerName);
                    string containedResRef = containedItem.ResRef;
                    int containedQuantity = Math.Max(containedItem.StackSize, 1);
                    bool containedStackable = containedQuantity > 1;
                    string? containedDescription = string.IsNullOrWhiteSpace(containedItem.Description)
                        ? null
                        : containedItem.Description.Trim();
                    int? containedBaseItemType = containedItem.BaseItem is null ? null : (int)containedItem.BaseItem.ItemType;

                    items.Add(new PlayerStallSellerInventoryItemView(
                        containedObjectId,
                        containedDisplayName,
                        containedResRef,
                        containedQuantity,
                        containedStackable,
                        containedDescription,
                        containedBaseItemType));
                }
            }

            if (!PlayerStallInventoryPolicy.IsItemAllowed(item))
            {
                continue;
            }

            string objectId = NWScript.ObjectToString(item);
            string displayName = string.IsNullOrWhiteSpace(item.Name) ? item.ResRef : item.Name.Trim();
            string resRef = item.ResRef;
            int quantity = Math.Max(item.StackSize, 1);
            bool stackable = quantity > 1;
            string? description = string.IsNullOrWhiteSpace(item.Description) ? null : item.Description.Trim();
            int? baseItemType = item.BaseItem is null ? null : (int)item.BaseItem.ItemType;

            items.Add(new PlayerStallSellerInventoryItemView(
                objectId,
                displayName,
                resRef,
                quantity,
                stackable,
                description,
                baseItemType));
        }

        return items;
    }

    private static string ResolveSellerDisplayName(PlayerStall stall, PersonaId persona)
    {
        string personaId = persona.ToString();

        if (!string.IsNullOrWhiteSpace(stall.OwnerPersonaId) &&
            string.Equals(stall.OwnerPersonaId, personaId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(stall.OwnerDisplayName))
        {
            return stall.OwnerDisplayName!;
        }

        if (stall.Members is not null)
        {
            PlayerStallMember? match = stall.Members
                .FirstOrDefault(member =>
                    member.RevokedUtc is null &&
                    string.Equals(member.PersonaId, personaId, StringComparison.OrdinalIgnoreCase));

            if (match is not null && !string.IsNullOrWhiteSpace(match.DisplayName))
            {
                return match.DisplayName;
            }
        }

        return personaId;
    }

    private static string BuildSuccessMessage(StallProduct product, int totalPrice)
    {
        string name = string.IsNullOrWhiteSpace(product.Name) ? product.ResRef : product.Name;

        if (totalPrice <= 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "You received {0}.", name);
        }

        return string.Format(CultureInfo.InvariantCulture, "You purchased {0} for {1:n0} gp.", name, totalPrice);
    }

    /// <summary>
    /// Checks if an item is ultimately owned by the specified creature,
    /// traversing through container chains (e.g., bags of holding).
    /// </summary>
    private static bool IsItemOwnedByCreature(NwItem item, NwCreature creature)
    {
        if (item is null || creature is null || !item.IsValid || !creature.IsValid)
        {
            return false;
        }

        NwGameObject? current = item.Possessor;

        // Traverse up the possessor chain (item in bag -> bag in creature)
        while (current is not null)
        {
            if (current == creature)
            {
                return true;
            }

            // If possessor is an item (container), get its possessor
            if (current is NwItem container)
            {
                current = container.Possessor;
            }
            else
            {
                break;
            }
        }

        return false;
    }

    private sealed record BuyerSubscription(long StallId, PersonaId Persona, PlayerStallBuyerEventCallbacks Callbacks);

    private sealed record SellerSubscription(
        long StallId,
        PersonaId Persona,
        PlayerStallSellerEventCallbacks Callbacks);
}
