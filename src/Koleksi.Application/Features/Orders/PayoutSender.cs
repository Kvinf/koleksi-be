using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace Koleksi.Application.Features.Orders;

/// <summary>
/// Moves one payout forward through the disbursement provider: sends it, or asks about a transfer already sent.
/// </summary>
/// <remarks>
/// <para>
/// <b>Never sends twice.</b> An attempt first claims the payout by moving its next-attempt time forward, with a
/// version-checked write: of two senders (the release itself, the sweep, a provider call-back) only one gets past that,
/// and the other skips. Every request carries <see cref="Payout.TransferReference"/> as the provider's reference, and a
/// request that ended without an answer is followed by a status question, not a second send, so even a crashed sender
/// cannot make the provider pay twice.
/// </para>
/// <para>
/// A seller with no usable bank account (none, or one saved before banks were picked from a list) is not sent to: the
/// payout waits and goes out the moment they save one. The reason is kept on the payout so the dashboard can say so.
/// </para>
/// </remarks>
public sealed partial class PayoutSender(
    IPayoutRepository payouts,
    IProfileRepository profiles,
    IEscrowPayout provider,
    IClock clock,
    ILogger<PayoutSender> logger)
{
    public const string MissingBankAccount = "bank_account_missing";

    /// <summary>The bank refused the account (wrong number or name). The seller fixes it by saving their account again.</summary>
    public const string BankAccountRejected = "bank_account_rejected";

    /// <summary>
    /// A seller has just saved a bank account: sends the payouts that were waiting for one, and restarts the ones the bank
    /// refused, now. Best effort and bounded (one page): saving the account has already succeeded, and the sweep picks up
    /// anything this misses, so a failure here is logged and never reaches the seller.
    /// </summary>
    public async Task RetryWaitingForBankAccountAsync(string sellerId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sellerId);

        try
        {
            var page = await payouts.ListForSellerAsync(sellerId, cursor: null, limit: 20, ct).ConfigureAwait(false);
            foreach (var payout in page.Items.Where(IsWaitingForTheSeller))
            {
                var expectedVersion = payout.Version;
                payout.Restart(clock);
                try
                {
                    await payouts.UpdateAsync(payout, expectedVersion, ct).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    continue;
                }

                await TrySendAsync(payout, ct).ConfigureAwait(false);
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogRetryFailed(logger, failure);
        }
    }

    private static bool IsWaitingForTheSeller(Payout payout) =>
        (payout.Status == PayoutStatus.Pending && string.Equals(payout.LastError, MissingBankAccount, StringComparison.Ordinal))
        || (payout.Status == PayoutStatus.Failed && string.Equals(payout.LastError, BankAccountRejected, StringComparison.Ordinal));

    /// <summary>
    /// The provider called back about <paramref name="transferReference"/>: asks it now instead of waiting for the next
    /// scheduled check. Only a reference that is the payout's current transfer, still in flight, is acted on; anything else
    /// (unknown, already paid, an old transfer's reference) is acknowledged and ignored, which is what makes a repeated or
    /// forged call-back harmless: the outcome always comes from asking the provider, never from the call-back's body.
    /// </summary>
    /// <returns>Whether the reference named a payout in flight.</returns>
    public async Task<bool> CheckFromNotificationAsync(string transferReference, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transferReference);

        // "{orderId}" or "{orderId}-{n}" (Payout.TransferReference): a suffix is one to three digits after the last dash.
        var dash = transferReference.LastIndexOf('-');
        var suffix = dash < 0 ? string.Empty : transferReference[(dash + 1)..];
        var orderId = suffix.Length is >= 1 and <= 3 && suffix.All(char.IsAsciiDigit)
            ? transferReference[..dash]
            : transferReference;
        if (orderId.Length is 0 or > 64)
        {
            return false;
        }

        var payout = await payouts.FindByOrderAsync(orderId, ct).ConfigureAwait(false);
        if (payout is null
            || !string.Equals(payout.TransferReference, transferReference, StringComparison.Ordinal)
            || !(payout.Status == PayoutStatus.Processing || (payout.Status == PayoutStatus.Pending && payout.Unconfirmed)))
        {
            return false;
        }

        await TrySendAsync(payout, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Moves <paramref name="payout"/> one step: sends a pending one, or asks about one in flight. Returns whether it is
    /// paid at the end of this call.
    /// </summary>
    public async Task<bool> TrySendAsync(Payout payout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payout);

        if (payout.Status is not (PayoutStatus.Pending or PayoutStatus.Processing))
        {
            return payout.Status == PayoutStatus.Paid;
        }

        // Claim the attempt before touching the provider, so a concurrent sender backs off.
        var expectedVersion = payout.Version;
        payout.BeginAttempt(clock);
        try
        {
            await payouts.UpdateAsync(payout, expectedVersion, ct).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            return false;
        }

        var claimedVersion = payout.Version;

        // Something was sent before (in flight, or a request whose answer was lost): ask about it, never send blind.
        if (payout.Status == PayoutStatus.Processing || payout.Unconfirmed)
        {
            var check = await AskAsync(() => provider.CheckAsync(payout, ct), payout).ConfigureAwait(false);
            if (!ApplyCheck(payout, check))
            {
                return await SaveAsync(payout, claimedVersion).ConfigureAwait(false);
            }

            // The provider never received the unconfirmed request: fall through and send it again, same reference.
        }

        var profile = await profiles.FindAsync(payout.SellerId, ct).ConfigureAwait(false);
        if (payout.Destination is null && profile?.BankAccount is not { CanReceivePayouts: true })
        {
            payout.RecordFailure(MissingBankAccount, retryable: false, clock);
            return await SaveAsync(payout, claimedVersion).ConfigureAwait(false);
        }

        // A resent request goes where the first one went, not to an account changed since.
        var destination = payout.Destination ?? PayoutDestination.From(profile!.BankAccount!.Value);
        var result = await AskAsync(() => provider.SendAsync(payout, destination, ct), payout).ConfigureAwait(false);

        switch (result.Outcome)
        {
            case PayoutOutcome.Paid:
                payout.MarkPaid(result.Reference ?? payout.TransferReference, destination, clock);
                break;
            case PayoutOutcome.Processing:
                payout.MarkSubmitted(destination, result.Reference, clock);
                break;
            case PayoutOutcome.Rejected:
                payout.MarkRejected(result.Error ?? "rejected", clock, destination);
                break;
            case PayoutOutcome.Unknown:
                payout.RecordUnconfirmed(result.Error ?? "provider_no_answer", destination, clock);
                break;
            case PayoutOutcome.Refused:
            case PayoutOutcome.NotFound:
            default:
                payout.RecordFailure(result.Error ?? "refused", result.Retryable, clock);
                break;
        }

        return await SaveAsync(payout, claimedVersion).ConfigureAwait(false);
    }

    /// <summary>Applies a status answer. Returns <c>true</c> only when the payout should now be sent (an unconfirmed request that never arrived).</summary>
    private bool ApplyCheck(Payout payout, PayoutResult check)
    {
        switch (check.Outcome)
        {
            case PayoutOutcome.Paid:
                payout.MarkPaid(check.Reference ?? payout.ProviderReference ?? payout.TransferReference, clock);
                return false;
            case PayoutOutcome.Rejected:
                payout.MarkRejected(check.Error ?? "rejected", clock);
                return false;
            case PayoutOutcome.Processing when payout.Status == PayoutStatus.Pending && payout.Destination is not null:
                payout.MarkSubmitted(payout.Destination, check.Reference, clock);
                return false;
            case PayoutOutcome.NotFound when payout.Status == PayoutStatus.Pending:
                payout.ClearUnconfirmed();
                return true;
            default:
                // In flight and no final word: ask again later. A processing transfer the provider cannot find is not
                // proof it never happened, so it is never resent from here.
                if (payout.Status == PayoutStatus.Processing)
                {
                    payout.RecordStillProcessing(clock);
                }
                else
                {
                    payout.RecordFailure(check.Error ?? "provider_no_answer", retryable: true, clock);
                }

                return false;
        }
    }

    private async Task<PayoutResult> AskAsync(Func<Task<PayoutResult>> call, Payout payout)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // Nothing is known: it may have reached the provider. Treated as "no answer", never as "not sent".
            LogProviderFailed(logger, payout.OrderNumber, failure);
            return PayoutResult.Uncertain("provider_error");
        }
    }

    private async Task<bool> SaveAsync(Payout payout, long claimedVersion)
    {
        try
        {
            // Not the caller's token: the provider has answered, and losing that answer to a cancelled request is worse
            // than finishing one small write.
            await payouts.UpdateAsync(payout, claimedVersion, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            // Someone moved it on while the provider was being called. The reference means the next attempt cannot pay
            // twice; log it so a person can see.
            LogResultNotSaved(logger, payout.OrderNumber, payout.Status.ToString());
            return payout.Status == PayoutStatus.Paid;
        }

        if (payout.Status == PayoutStatus.Failed)
        {
            LogPayoutFailed(logger, payout.OrderNumber, payout.LastError ?? "unknown");
        }

        return payout.Status == PayoutStatus.Paid;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Retrying payouts that were waiting for a bank account failed; the sweep will pick them up.")]
    private static partial void LogRetryFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The payout provider failed for order {OrderNumber}; it is asked again before anything is resent.")]
    private static partial void LogProviderFailed(ILogger logger, string orderNumber, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The payout attempt for order {OrderNumber} finished (status {Status}) but its result could not be saved.")]
    private static partial void LogResultNotSaved(ILogger logger, string orderNumber, string status);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The payout for order {OrderNumber} failed ({Reason}) and needs a person or the seller.")]
    private static partial void LogPayoutFailed(ILogger logger, string orderNumber, string reason);
}
