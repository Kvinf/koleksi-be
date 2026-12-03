using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Sellers;
using Koleksi.Domain.Auctions;
using Koleksi.Domain.Catalog;
using Koleksi.Domain.Common;

namespace Koleksi.Application.Features.Listings;

/// <summary>
/// Creates a listing, and — when the caller asked to publish rather than save a draft —
/// makes it real: publishes it, opens its auction if it has one, and indexes it so it
/// actually appears in browse.
/// </summary>
/// <remarks>
/// <para>
/// The seller comes from <see cref="ICurrentUser"/>, never from the request body, for the
/// same reason <c>PlaceBidHandler</c> reads the bidder that way: a body that named its own
/// seller would let anyone list under anyone else's account.
/// </para>
/// <para>
/// <b>Why this is the line that makes browse work.</b>
/// <see cref="IListingSearchIndex.IndexAsync"/> has existed and been implemented since the
/// browse projection was built, but nothing in the product has ever called it — a
/// published listing has had nowhere to become visible from. This handler is that call.
/// </para>
/// </remarks>
public sealed class CreateListingHandler(
    IListingRepository listings,
    IAuctionRepository auctions,
    IListingSearchIndex searchIndex,
    ICategoryRepository categories,
    IMediaStorage media,
    ICurrentUser currentUser,
    IClock clock,
    PublicIdentityResolver identities,
    SellerGate sellerGate)
{
    public async Task<CreateListingResult> HandleAsync(CreateListingCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var sellerId = currentUser.RequireUserId();

        // A draft is private, so it is allowed; going live is what needs a verified seller.
        if (command.Publish)
        {
            await sellerGate.EnsureCanPublishAsync(sellerId, ct).ConfigureAwait(false);
        }

        var sellerUsername = (await identities.ResolveAsync(sellerId, ct).ConfigureAwait(false)).Handle;

        var category = await categories.FindByIdAsync(command.CategoryId, ct).ConfigureAwait(false)
            ?? throw DomainException.For("listing.category_not_found", "Choose a category from the list.");

        var price = Money.TryFromRupiah(command.PriceRupiah)
            ?? throw DomainException.For("listing.invalid_price", "Price must be a positive number.");

        // The grant constrained the upload; this confirms something was actually put
        // there before the key is attached to a listing anyone can browse to — same
        // check the profile-avatar endpoint runs on its own upload.
        foreach (var photo in command.Photos)
        {
            if (!await media.VerifyOwnedUploadAsync(MediaPurpose.ListingPhoto, sellerId, photo.StorageKey, ct).ConfigureAwait(false))
            {
                throw DomainException.For(
                    "listing.photo_not_uploaded", "One of the photos was not actually uploaded.");
            }
        }

        var listing = Listing.CreateDraft(
            sellerId,
            command.CategoryId,
            command.Title,
            price,
            command.Format,
            command.Condition,
            command.City,
            clock);

        listing.SetDescription(command.Description, clock);

        // Units on offer. An auction is always one, whatever was sent.
        if (command.Format != ListingFormat.Auction && command.Stock is { } stock)
        {
            listing.SetStock(stock, clock);
        }

        // Weight of one packed unit; the shipping quote at checkout is built from it.
        if (command.WeightGrams is { } weight)
        {
            listing.SetWeight(weight, clock);
        }

        if (command.Photos.Count > 0)
        {
            listing.SetPhotos(
                command.Photos.Select(photo => ListingPhoto.Create(photo.StorageKey, photo.Width, photo.Height)),
                clock);
        }

        if (command.Format == ListingFormat.AcceptOffers && command.AutoDeclineBelowPercent is { } percent)
        {
            listing.SetAutoDeclineThreshold(percent, clock);
        }

        // Remembered on the listing even for a draft, so editing it later shows what was chosen.
        AuctionLifecycle.ApplyTerms(
            listing, command.Format, command.AuctionDurationDays, command.ReservePriceRupiah, command.BuyoutPriceRupiah, clock);

        if (!command.Publish)
        {
            await listings.AddAsync(listing, ct).ConfigureAwait(false);
            return new CreateListingResult(listing.Id, Published: false, CanonicalPath: null);
        }

        // Everything that can refuse a publish happens here, in memory, BEFORE anything is stored.
        // Saving a draft first and publishing second left a draft behind every time the publish was
        // refused (no photo, an auction term out of range), so a seller who pressed "Publish" and was
        // told no found an unexpected draft in the dashboard.
        //
        // Publish throws listing.photo_required when there are no photos — the caller's problem,
        // propagated unchanged, same as every other domain rule in this codebase.
        listing.Publish(clock);

        // Terms that break an auction rule (a reserve above the buyout, a duration out of range) must
        // refuse the publish, not leave a live listing with nothing to bid on.
        var auction = command.Format == ListingFormat.Auction ? AuctionLifecycle.OpenFor(listing, clock) : null;

        await listings.AddAsync(listing, ct).ConfigureAwait(false);

        DateTimeOffset? auctionEndsAt = null;
        if (auction is not null)
        {
            await auctions.AddAsync(auction, ct).ConfigureAwait(false);
            auctionEndsAt = auction.EndsAt;
        }

        await searchIndex.IndexAsync(
            new ListingIndexEntry(listing, sellerUsername, auctionEndsAt, BidCount: 0), ct).ConfigureAwait(false);

        return new CreateListingResult(listing.Id, Published: true, listing.UrlPath(category.Slug));
    }
}

/// <param name="Photos">Empty is fine for a draft; publishing requires at least one.</param>
/// <param name="AutoDeclineBelowPercent">Only applied when <see cref="Format"/> is <c>AcceptOffers</c>.</param>
/// <param name="AuctionDurationDays">Only kept when <see cref="Format"/> is <c>Auction</c>; stored on the draft and used at publish.</param>
/// <param name="ReservePriceRupiah">
/// Only read when <see cref="Format"/> is <c>Auction</c>. Shown openly next to the starting
/// bid — not a hidden reserve. <c>null</c> means any bid wins.
/// </param>
/// <param name="BuyoutPriceRupiah">
/// Only read when <see cref="Format"/> is <c>Auction</c>. A fixed price that ends the
/// auction immediately as a sale, at any point in bidding. <c>null</c> means no buyout.
/// </param>
/// <param name="Publish">
/// <c>false</c> saves a draft. <c>true</c> publishes immediately — the sell form's two
/// submit buttons are the only two states this product has; there is no separate
/// "edit a saved draft later and publish then" step yet.
/// </param>
public sealed record CreateListingCommand(
    string CategoryId,
    string Title,
    long PriceRupiah,
    ListingFormat Format,
    string Condition,
    string City,
    string Description,
    IReadOnlyList<PhotoInput> Photos,
    decimal? AutoDeclineBelowPercent,
    int? AuctionDurationDays,
    long? ReservePriceRupiah,
    long? BuyoutPriceRupiah,
    bool Publish,
    int? Stock = null,
    int? WeightGrams = null);

public sealed record PhotoInput(string StorageKey, int Width, int Height);

public sealed record CreateListingResult(string ListingId, bool Published, string? CanonicalPath);
