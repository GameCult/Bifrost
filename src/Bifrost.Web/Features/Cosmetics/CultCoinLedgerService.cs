using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bifrost.Web.Features.Cosmetics;

public sealed record WalletAndUnlocksSnapshot(
    Guid UserAccountId,
    long BalanceCoins,
    IReadOnlyList<CosmeticUnlock> LiveUnlocks);

public enum CultCoinCreditStatus
{
    Credited,
    AlreadyRecorded,
    AccountNotFound,
    AccountSuspended,
    InvalidRequest
}

public sealed record CultCoinCreditResult(
    CultCoinCreditStatus Status,
    string Message,
    ExternalPaymentReceipt? Receipt = null,
    long BalanceCoins = 0);

public enum CosmeticPurchaseStatus
{
    Purchased,
    InvalidRequest,
    InvalidSku,
    AccountNotFound,
    AccountSuspended,
    AlreadyOwned,
    InsufficientBalance
}

public sealed record CosmeticPurchaseResult(
    CosmeticPurchaseStatus Status,
    string Message,
    Guid? TransactionId = null,
    long BalanceCoins = 0,
    IReadOnlyList<ushort>? PurchasedSkuShortIds = null,
    IReadOnlyList<ushort>? OwnedSkuShortIds = null);

public enum CultCoinReversalStatus
{
    Processed,
    NoOp,
    ReceiptNotFound,
    InvalidRequest
}

public sealed record CultCoinReversalResult(
    CultCoinReversalStatus Status,
    string Message,
    long DebitedCoins = 0,
    long BalanceCoins = 0,
    IReadOnlyList<ushort>? RevokedSkuShortIds = null);

/// <summary>
/// Sole writer of <see cref="CultCoinWallet"/>, <see cref="CultCoinLedgerEntry"/>,
/// <see cref="CosmeticUnlock"/>, and <see cref="ExternalPaymentReceipt"/>.
/// Enforces closed-loop double-entry zero-sum accounting (EUR base: €1.00 = 100 CultCoin)
/// and deterministic newest-first refund/chargeback clawback.
/// </summary>
public sealed class CultCoinLedgerService(
    BifrostDbContext db,
    AuditTrailService audit,
    TimeProvider time)
{
    private const string WalletEntityType = "CultCoinWallet";
    private const string ReceiptEntityType = "ExternalPaymentReceipt";

    public async Task<WalletAndUnlocksSnapshot> GetWalletAndUnlocksAsync(Guid userAccountId, CancellationToken ct)
    {
        long balance = await db.CultCoinWallets
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId)
            .Select(x => (long?)x.BalanceCoins)
            .SingleOrDefaultAsync(ct) ?? 0L;

        var liveUnlocks = await db.CosmeticUnlocks
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId && x.RevokedAtUtc == null)
            .OrderBy(x => x.SkuShortId)
            .ToListAsync(ct);

        return new WalletAndUnlocksSnapshot(userAccountId, balance, liveUnlocks);
    }

    public async Task<CultCoinCreditResult> CreditFromReceiptAsync(
        string provider,
        string externalPaymentId,
        Guid userAccountId,
        string sourceCurrency,
        long sourceAmountMinor,
        long grossCoins,
        string? checkoutSessionId,
        string note,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(provider) ||
            string.IsNullOrWhiteSpace(externalPaymentId) ||
            string.IsNullOrWhiteSpace(sourceCurrency) ||
            sourceAmountMinor <= 0 ||
            grossCoins <= 0)
        {
            return new CultCoinCreditResult(
                CultCoinCreditStatus.InvalidRequest,
                "Provider, external payment id, source currency, and positive amounts are required.");
        }

        string normalizedProvider = Truncate(provider.Trim().ToLowerInvariant(), 32);
        string normalizedPaymentId = Truncate(externalPaymentId.Trim(), 128);
        string normalizedCurrency = Truncate(sourceCurrency.Trim().ToUpperInvariant(), 8);
        string trimmedNote = Truncate(string.IsNullOrWhiteSpace(note) ? $"Credit from {normalizedProvider}" : note.Trim(), 240);
        string? trimmedCheckoutId = string.IsNullOrWhiteSpace(checkoutSessionId) ? null : Truncate(checkoutSessionId.Trim(), 128);

        var existing = await db.ExternalPaymentReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Provider == normalizedProvider && x.ExternalPaymentId == normalizedPaymentId,
                ct);
        if (existing is not null)
        {
            long existingBalance = await GetBalanceAsync(existing.UserAccountId, ct);
            return new CultCoinCreditResult(
                CultCoinCreditStatus.AlreadyRecorded,
                "This payment receipt has already been credited.",
                existing,
                existingBalance);
        }

        var account = await db.UserAccounts
            .AsNoTracking()
            .Include(x => x.Membership)
            .SingleOrDefaultAsync(x => x.Id == userAccountId, ct);
        if (account is null)
        {
            return new CultCoinCreditResult(CultCoinCreditStatus.AccountNotFound, "Account not found.");
        }

        if (account.Membership?.Status == MembershipStatus.Suspended)
        {
            return new CultCoinCreditResult(CultCoinCreditStatus.AccountSuspended, "Suspended accounts cannot receive CultCoin credits.");
        }

        var now = time.GetUtcNow();
        await using var tx = await BeginRelationalTransactionAsync(ct);

        var existingInTx = await db.ExternalPaymentReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Provider == normalizedProvider && x.ExternalPaymentId == normalizedPaymentId,
                ct);
        if (existingInTx is not null)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }

            long existingBalance = await GetBalanceAsync(existingInTx.UserAccountId, ct);
            return new CultCoinCreditResult(
                CultCoinCreditStatus.AlreadyRecorded,
                "This payment receipt has already been credited.",
                existingInTx,
                existingBalance);
        }

        var wallet = await EnsureAndLockWalletAsync(userAccountId, now, ct);

        var receipt = new ExternalPaymentReceipt
        {
            Provider = normalizedProvider,
            ExternalPaymentId = normalizedPaymentId,
            UserAccountId = userAccountId,
            SourceCurrency = normalizedCurrency,
            SourceAmountMinor = sourceAmountMinor,
            GrossCoins = grossCoins,
            RefundedCoins = 0,
            CheckoutSessionId = trimmedCheckoutId,
            SettledAtUtc = now,
            UpdatedAtUtc = now
        };
        db.ExternalPaymentReceipts.Add(receipt);

        var entryKind = normalizedProvider switch
        {
            "stripe" => CultCoinEntryKind.StripeTopUp,
            "itch" => CultCoinEntryKind.ItchClaim,
            _ => CultCoinEntryKind.AdminCorrection
        };

        var transactionId = Guid.NewGuid();
        StageBalancedTransaction(transactionId, [
            new CultCoinLedgerEntry
            {
                TransactionId = transactionId,
                Sequence = 0,
                AccountKey = $"system:{normalizedProvider}",
                UserAccountId = null,
                DeltaCoins = -grossCoins,
                EntryKind = entryKind,
                ReferenceType = ReceiptEntityType,
                ReferenceId = receipt.Id.ToString("D"),
                Note = trimmedNote,
                OccurredAtUtc = now
            },
            new CultCoinLedgerEntry
            {
                TransactionId = transactionId,
                Sequence = 1,
                AccountKey = UserAccountKey(userAccountId),
                UserAccountId = userAccountId,
                DeltaCoins = grossCoins,
                EntryKind = entryKind,
                ReferenceType = ReceiptEntityType,
                ReferenceId = receipt.Id.ToString("D"),
                Note = trimmedNote,
                OccurredAtUtc = now
            }
        ]);

        wallet.BalanceCoins += grossCoins;
        wallet.Version++;
        wallet.UpdatedAtUtc = now;

        try
        {
            await audit.RecordAsync(
                userAccountId,
                WalletEntityType,
                userAccountId,
                "cultcoin.credit",
                $"Credited {grossCoins} CC via {normalizedProvider} receipt {normalizedPaymentId} ({normalizedCurrency} {sourceAmountMinor} minor).",
                ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }

            db.ChangeTracker.Clear();
            var winner = await db.ExternalPaymentReceipts
                .AsNoTracking()
                .SingleAsync(
                    x => x.Provider == normalizedProvider && x.ExternalPaymentId == normalizedPaymentId,
                    ct);
            long winnerBalance = await GetBalanceAsync(winner.UserAccountId, ct);
            return new CultCoinCreditResult(
                CultCoinCreditStatus.AlreadyRecorded,
                "This payment receipt has already been credited.",
                winner,
                winnerBalance);
        }

        return new CultCoinCreditResult(
            CultCoinCreditStatus.Credited,
            $"Credited {grossCoins} CultCoin.",
            receipt,
            wallet.BalanceCoins);
    }

    public async Task<CosmeticPurchaseResult> PurchaseSkusAsync(
        Guid userAccountId,
        IReadOnlyList<ushort>? skuShortIds,
        CancellationToken ct)
    {
        if (skuShortIds is null || skuShortIds.Count == 0)
        {
            return new CosmeticPurchaseResult(
                CosmeticPurchaseStatus.InvalidRequest,
                "At least one cosmetic SKU short ID is required.");
        }

        var distinctIds = new SortedSet<ushort>();
        var definitions = new List<CosmeticSkuDefinition>(skuShortIds.Count);
        foreach (ushort id in skuShortIds)
        {
            if (!CosmeticSkuCatalog.TryGetByShortId(id, out var def))
            {
                return new CosmeticPurchaseResult(
                    CosmeticPurchaseStatus.InvalidSku,
                    $"Unknown cosmetic SKU short ID {id}.");
            }

            if (distinctIds.Add(id))
            {
                definitions.Add(def);
            }
        }

        definitions.Sort(static (a, b) => a.ShortId.CompareTo(b.ShortId));

        var account = await db.UserAccounts
            .AsNoTracking()
            .Include(x => x.Membership)
            .SingleOrDefaultAsync(x => x.Id == userAccountId, ct);
        if (account is null)
        {
            return new CosmeticPurchaseResult(CosmeticPurchaseStatus.AccountNotFound, "Account not found.");
        }

        if (account.Membership?.Status == MembershipStatus.Suspended)
        {
            return new CosmeticPurchaseResult(CosmeticPurchaseStatus.AccountSuspended, "Suspended accounts cannot purchase cosmetics.");
        }

        var now = time.GetUtcNow();
        await using var tx = await BeginRelationalTransactionAsync(ct);

        var wallet = await EnsureAndLockWalletAsync(userAccountId, now, ct);

        var ownedIds = await db.CosmeticUnlocks
            .Where(x => x.UserAccountId == userAccountId && x.RevokedAtUtc == null)
            .Select(x => x.SkuShortId)
            .ToListAsync(ct);
        var ownedSet = ownedIds.Select(x => (ushort)x).ToHashSet();

        var duplicates = definitions.Where(d => ownedSet.Contains(d.ShortId)).Select(d => d.ShortId).ToArray();
        if (duplicates.Length > 0)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }

            return new CosmeticPurchaseResult(
                CosmeticPurchaseStatus.AlreadyOwned,
                $"Already own SKU(s): {string.Join(", ", duplicates)}.",
                BalanceCoins: wallet.BalanceCoins,
                OwnedSkuShortIds: ownedSet.OrderBy(x => x).ToArray());
        }

        long totalCoins = definitions.Sum(x => x.PriceCoins);
        if (wallet.BalanceCoins < totalCoins)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }

            return new CosmeticPurchaseResult(
                CosmeticPurchaseStatus.InsufficientBalance,
                $"Insufficient CultCoin balance ({wallet.BalanceCoins} CC available, {totalCoins} CC required).",
                BalanceCoins: wallet.BalanceCoins,
                OwnedSkuShortIds: ownedSet.OrderBy(x => x).ToArray());
        }

        long nextSequence = await db.CosmeticUnlocks
            .Where(x => x.UserAccountId == userAccountId)
            .Select(x => (long?)x.PurchaseSequence)
            .MaxAsync(ct) ?? 0L;

        var transactionId = Guid.NewGuid();
        string skuSummary = string.Join(",", definitions.Select(x => x.ShortId));
        StageBalancedTransaction(transactionId, [
            new CultCoinLedgerEntry
            {
                TransactionId = transactionId,
                Sequence = 0,
                AccountKey = UserAccountKey(userAccountId),
                UserAccountId = userAccountId,
                DeltaCoins = -totalCoins,
                EntryKind = CultCoinEntryKind.CosmeticPurchase,
                ReferenceType = "CosmeticPurchase",
                ReferenceId = transactionId.ToString("D"),
                Note = Truncate($"Purchased SKU(s): {skuSummary}", 240),
                OccurredAtUtc = now
            },
            new CultCoinLedgerEntry
            {
                TransactionId = transactionId,
                Sequence = 1,
                AccountKey = "system:store",
                UserAccountId = null,
                DeltaCoins = totalCoins,
                EntryKind = CultCoinEntryKind.CosmeticPurchase,
                ReferenceType = "CosmeticPurchase",
                ReferenceId = transactionId.ToString("D"),
                Note = Truncate($"Purchased SKU(s): {skuSummary}", 240),
                OccurredAtUtc = now
            }
        ]);

        foreach (var def in definitions)
        {
            nextSequence++;
            db.CosmeticUnlocks.Add(new CosmeticUnlock
            {
                UserAccountId = userAccountId,
                SkuShortId = def.ShortId,
                PaidCoins = def.PriceCoins,
                PurchaseSequence = nextSequence,
                PurchaseTransactionId = transactionId,
                UnlockedAtUtc = now
            });
            ownedSet.Add(def.ShortId);
        }

        wallet.BalanceCoins -= totalCoins;
        wallet.Version++;
        wallet.UpdatedAtUtc = now;

        await audit.RecordAsync(
            userAccountId,
            WalletEntityType,
            userAccountId,
            "cultcoin.purchase",
            $"Purchased {definitions.Count} cosmetic SKU(s) [{skuSummary}] for {totalCoins} CC (balance {wallet.BalanceCoins} CC).",
            ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        return new CosmeticPurchaseResult(
            CosmeticPurchaseStatus.Purchased,
            $"Purchased {definitions.Count} cosmetic SKU(s).",
            transactionId,
            wallet.BalanceCoins,
            definitions.Select(x => x.ShortId).ToArray(),
            ownedSet.OrderBy(x => x).ToArray());
    }

    public async Task<CultCoinReversalResult> ProcessReversalAsync(
        string provider,
        string externalPaymentId,
        long targetCumulativeRefundedCoins,
        string? disputeId,
        string? disputeStatus,
        string revocationReason,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(externalPaymentId))
        {
            return new CultCoinReversalResult(
                CultCoinReversalStatus.InvalidRequest,
                "Provider and external payment id are required.");
        }

        string normalizedProvider = Truncate(provider.Trim().ToLowerInvariant(), 32);
        string normalizedPaymentId = Truncate(externalPaymentId.Trim(), 128);
        string normalizedReason = Truncate(string.IsNullOrWhiteSpace(revocationReason) ? "payment_reversal" : revocationReason.Trim(), 64);

        await using var tx = await BeginRelationalTransactionAsync(ct);

        var receipt = await db.ExternalPaymentReceipts.SingleOrDefaultAsync(
            x => x.Provider == normalizedProvider && x.ExternalPaymentId == normalizedPaymentId,
            ct);
        if (receipt is null)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }

            return new CultCoinReversalResult(
                CultCoinReversalStatus.ReceiptNotFound,
                $"No payment receipt found for {normalizedProvider}:{normalizedPaymentId}.");
        }

        var now = time.GetUtcNow();
        bool metadataChanged = false;
        if (!string.IsNullOrWhiteSpace(disputeId))
        {
            string trimmedDisputeId = Truncate(disputeId.Trim(), 128);
            if (!string.Equals(receipt.DisputeId, trimmedDisputeId, StringComparison.Ordinal))
            {
                receipt.DisputeId = trimmedDisputeId;
                metadataChanged = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(disputeStatus))
        {
            string trimmedDisputeStatus = Truncate(disputeStatus.Trim(), 40);
            if (!string.Equals(receipt.DisputeStatus, trimmedDisputeStatus, StringComparison.Ordinal))
            {
                receipt.DisputeStatus = trimmedDisputeStatus;
                metadataChanged = true;
            }
        }

        long cappedTarget = Math.Clamp(targetCumulativeRefundedCoins, 0L, receipt.GrossCoins);
        long delta = cappedTarget - receipt.RefundedCoins;

        if (delta <= 0)
        {
            if (metadataChanged)
            {
                receipt.UpdatedAtUtc = now;
                await db.SaveChangesAsync(ct);
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            else if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }

            long currentBalance = await GetBalanceAsync(receipt.UserAccountId, ct);
            return new CultCoinReversalResult(
                CultCoinReversalStatus.NoOp,
                "Reversal target is already accounted for.",
                0,
                currentBalance,
                []);
        }

        var wallet = await EnsureAndLockWalletAsync(receipt.UserAccountId, now, ct);

        receipt.RefundedCoins += delta;
        receipt.UpdatedAtUtc = now;

        var debitTxId = Guid.NewGuid();
        StageBalancedTransaction(debitTxId, [
            new CultCoinLedgerEntry
            {
                TransactionId = debitTxId,
                Sequence = 0,
                AccountKey = UserAccountKey(receipt.UserAccountId),
                UserAccountId = receipt.UserAccountId,
                DeltaCoins = -delta,
                EntryKind = CultCoinEntryKind.PaymentRefundDebit,
                ReferenceType = ReceiptEntityType,
                ReferenceId = receipt.Id.ToString("D"),
                Note = Truncate($"Payment reversal ({normalizedReason}) for {normalizedProvider}:{normalizedPaymentId}", 240),
                OccurredAtUtc = now
            },
            new CultCoinLedgerEntry
            {
                TransactionId = debitTxId,
                Sequence = 1,
                AccountKey = $"system:{normalizedProvider}",
                UserAccountId = null,
                DeltaCoins = delta,
                EntryKind = CultCoinEntryKind.PaymentRefundDebit,
                ReferenceType = ReceiptEntityType,
                ReferenceId = receipt.Id.ToString("D"),
                Note = Truncate($"Payment reversal ({normalizedReason}) for {normalizedProvider}:{normalizedPaymentId}", 240),
                OccurredAtUtc = now
            }
        ]);

        wallet.BalanceCoins -= delta;

        var revokedSkuIds = new List<ushort>();
        if (wallet.BalanceCoins < 0)
        {
            long shortfall = -wallet.BalanceCoins;
            long recovered = 0;

            var liveUnlocks = await db.CosmeticUnlocks
                .Where(x => x.UserAccountId == receipt.UserAccountId && x.RevokedAtUtc == null)
                .ToListAsync(ct);

            // Deterministic newest-first clawback order: UnlockedAtUtc DESC, PurchaseSequence DESC, SkuShortId DESC.
            liveUnlocks.Sort(static (a, b) =>
            {
                int cmp = b.UnlockedAtUtc.CompareTo(a.UnlockedAtUtc);
                if (cmp != 0)
                {
                    return cmp;
                }

                cmp = b.PurchaseSequence.CompareTo(a.PurchaseSequence);
                if (cmp != 0)
                {
                    return cmp;
                }

                return b.SkuShortId.CompareTo(a.SkuShortId);
            });

            foreach (var unlock in liveUnlocks)
            {
                if (recovered >= shortfall)
                {
                    break;
                }

                var clawbackTxId = Guid.NewGuid();
                StageBalancedTransaction(clawbackTxId, [
                    new CultCoinLedgerEntry
                    {
                        TransactionId = clawbackTxId,
                        Sequence = 0,
                        AccountKey = "system:store",
                        UserAccountId = null,
                        DeltaCoins = -unlock.PaidCoins,
                        EntryKind = CultCoinEntryKind.ClawbackCredit,
                        ReferenceType = "CosmeticUnlock",
                        ReferenceId = unlock.Id.ToString("D"),
                        Note = Truncate($"Clawback SKU {unlock.SkuShortId} ({normalizedReason})", 240),
                        OccurredAtUtc = now
                    },
                    new CultCoinLedgerEntry
                    {
                        TransactionId = clawbackTxId,
                        Sequence = 1,
                        AccountKey = UserAccountKey(receipt.UserAccountId),
                        UserAccountId = receipt.UserAccountId,
                        DeltaCoins = unlock.PaidCoins,
                        EntryKind = CultCoinEntryKind.ClawbackCredit,
                        ReferenceType = "CosmeticUnlock",
                        ReferenceId = unlock.Id.ToString("D"),
                        Note = Truncate($"Clawback SKU {unlock.SkuShortId} ({normalizedReason})", 240),
                        OccurredAtUtc = now
                    }
                ]);

                unlock.RevokedAtUtc = now;
                unlock.RevocationReason = normalizedReason;
                unlock.RevocationTransactionId = clawbackTxId;
                unlock.RevokedByReceiptId = receipt.Id;

                wallet.BalanceCoins += unlock.PaidCoins;
                recovered += unlock.PaidCoins;
                revokedSkuIds.Add((ushort)unlock.SkuShortId);
            }
        }

        if (wallet.BalanceCoins < 0)
        {
            throw new InvalidOperationException(
                $"Closed-loop ledger invariant violated: wallet for {receipt.UserAccountId:D} settled negative ({wallet.BalanceCoins} CC) after clawback.");
        }

        wallet.Version++;
        wallet.UpdatedAtUtc = now;

        await audit.RecordAsync(
            null,
            ReceiptEntityType,
            receipt.Id,
            "cultcoin.reversal",
            $"Reversed {delta} CC for {normalizedProvider}:{normalizedPaymentId} ({normalizedReason}); clawed back {revokedSkuIds.Count} SKU(s) [{string.Join(",", revokedSkuIds)}]; balance {wallet.BalanceCoins} CC.",
            ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        return new CultCoinReversalResult(
            CultCoinReversalStatus.Processed,
            $"Processed reversal of {delta} CultCoin.",
            delta,
            wallet.BalanceCoins,
            revokedSkuIds);
    }

    internal static string UserAccountKey(Guid userAccountId) => $"user:{userAccountId:D}";

    /// <summary>
    /// Enforces double-entry zero-sum and strict closed-loop single-user invariants before staging ledger entries.
    /// </summary>
    private void StageBalancedTransaction(Guid transactionId, IReadOnlyList<CultCoinLedgerEntry> entries)
    {
        if (entries.Count < 2)
        {
            throw new InvalidOperationException("A double-entry CultCoin transaction requires at least two legs.");
        }

        long sum = 0;
        Guid? touchedUser = null;
        var seenSequences = new HashSet<int>();

        foreach (var entry in entries)
        {
            if (entry.TransactionId != transactionId)
            {
                throw new InvalidOperationException("All ledger entries in a transaction must share the same TransactionId.");
            }

            if (!seenSequences.Add(entry.Sequence))
            {
                throw new InvalidOperationException($"Duplicate ledger sequence {entry.Sequence} in transaction {transactionId:D}.");
            }

            if (entry.DeltaCoins == 0)
            {
                throw new InvalidOperationException("CultCoin ledger entries must have a non-zero DeltaCoins value.");
            }

            if (entry.UserAccountId is { } uid)
            {
                if (touchedUser is not null && touchedUser != uid)
                {
                    throw new InvalidOperationException("Closed-loop violation: a CultCoin transaction may touch at most one user account.");
                }

                touchedUser = uid;
                if (!string.Equals(entry.AccountKey, UserAccountKey(uid), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("User ledger entry AccountKey must equal user:<UserAccountId>.");
                }
            }
            else if (!entry.AccountKey.StartsWith("system:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("System ledger entry AccountKey must start with 'system:'.");
            }

            sum += entry.DeltaCoins;
        }

        if (sum != 0)
        {
            throw new InvalidOperationException($"Double-entry invariant violated: transaction {transactionId:D} summed to {sum} instead of 0.");
        }

        db.CultCoinLedgerEntries.AddRange(entries);
    }

    private Task<IDbContextTransaction?> BeginRelationalTransactionAsync(CancellationToken ct) =>
        db.Database.IsRelational()
            ? db.Database.BeginTransactionAsync(ct).ContinueWith<IDbContextTransaction?>(static t => t.Result, ct)
            : Task.FromResult<IDbContextTransaction?>(null);

    private async Task<CultCoinWallet> EnsureAndLockWalletAsync(Guid userAccountId, DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "CultCoinWallets" ("UserAccountId", "BalanceCoins", "UpdatedAtUtc", "Version")
                VALUES ({userAccountId}, 0, {now}, 0)
                ON CONFLICT ("UserAccountId") DO NOTHING
                """, ct);

            return await db.CultCoinWallets
                .FromSqlInterpolated($"SELECT * FROM \"CultCoinWallets\" WHERE \"UserAccountId\" = {userAccountId} FOR UPDATE")
                .SingleAsync(ct);
        }

        var wallet = await db.CultCoinWallets.SingleOrDefaultAsync(x => x.UserAccountId == userAccountId, ct);
        if (wallet is null)
        {
            wallet = new CultCoinWallet
            {
                UserAccountId = userAccountId,
                BalanceCoins = 0,
                UpdatedAtUtc = now,
                Version = 0
            };
            db.CultCoinWallets.Add(wallet);
        }

        return wallet;
    }

    private async Task<long> GetBalanceAsync(Guid userAccountId, CancellationToken ct) =>
        await db.CultCoinWallets
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId)
            .Select(x => (long?)x.BalanceCoins)
            .SingleOrDefaultAsync(ct) ?? 0L;

    private static bool IsUniqueViolation(Exception error)
    {
        for (var e = (Exception?)error; e is not null; e = e.InnerException)
        {
            if (e is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
