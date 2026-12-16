namespace Bifrost.Web.Domain;

/// <summary>
/// Strictly closed-loop CultCoin double-entry movement kinds.
/// No transfer, gift, withdraw, or cashout kinds exist: CultCoin is non-transferable and settles 1:1 with EUR cents.
/// </summary>
public enum CultCoinEntryKind
{
    StripeTopUp,
    ItchClaim,
    CosmeticPurchase,
    PaymentRefundDebit,
    ClawbackCredit,
    AdminCorrection
}

/// <summary>
/// Materialized per-account CultCoin balance guarded by a non-negative CHECK constraint and optimistic concurrency version.
/// Written solely by <c>CultCoinLedgerService</c>.
/// </summary>
public sealed class CultCoinWallet
{
    public Guid UserAccountId { get; set; }

    public long BalanceCoins { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }

    public int Version { get; set; }
}

/// <summary>
/// Immutable double-entry ledger leg. Every <see cref="TransactionId"/> sums to 0 across its legs
/// and touches at most one distinct <see cref="UserAccountId"/>.
/// </summary>
public sealed class CultCoinLedgerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TransactionId { get; set; }

    public int Sequence { get; set; }

    public string AccountKey { get; set; } = string.Empty;

    public Guid? UserAccountId { get; set; }

    public long DeltaCoins { get; set; }

    public CultCoinEntryKind EntryKind { get; set; }

    public string ReferenceType { get; set; } = string.Empty;

    public string ReferenceId { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;

    public DateTimeOffset OccurredAtUtc { get; set; }
}

/// <summary>
/// Per-account cosmetic SKU ownership row. Live ownership has <see cref="RevokedAtUtc"/> == null;
/// refund/chargeback clawbacks stamp revocation fields in deterministic newest-first order.
/// </summary>
public sealed class CosmeticUnlock
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserAccountId { get; set; }

    public int SkuShortId { get; set; }

    public long PaidCoins { get; set; }

    public long PurchaseSequence { get; set; }

    public Guid PurchaseTransactionId { get; set; }

    public DateTimeOffset UnlockedAtUtc { get; set; }

    public DateTimeOffset? RevokedAtUtc { get; set; }

    public string? RevocationReason { get; set; }

    public Guid? RevocationTransactionId { get; set; }

    public Guid? RevokedByReceiptId { get; set; }
}

/// <summary>
/// Idempotent payment settlement receipt (Stripe, Itch, etc.) tracking gross credited CultCoin and cumulative reversals.
/// </summary>
public sealed class ExternalPaymentReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Provider { get; set; } = string.Empty;

    public string ExternalPaymentId { get; set; } = string.Empty;

    public Guid UserAccountId { get; set; }

    public string SourceCurrency { get; set; } = string.Empty;

    public long SourceAmountMinor { get; set; }

    public long GrossCoins { get; set; }

    public long DirectRefundedCoins { get; set; }

    public long RefundedCoins { get; set; }

    public string? CheckoutSessionId { get; set; }

    public string? DisputeId { get; set; }

    public string? DisputeStatus { get; set; }

    public DateTimeOffset SettledAtUtc { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>
/// Per-dispute reversal row for an <see cref="ExternalPaymentReceipt"/>, ensuring each distinct
/// provider dispute ID is accounted for at most once alongside cumulative direct refunds.
/// </summary>
public sealed class ExternalPaymentDispute
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ExternalPaymentReceiptId { get; set; }

    public string DisputeId { get; set; } = string.Empty;

    public long AmountCoins { get; set; }

    public string Status { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>
/// Binds a game client's Ed25519 Proof-of-Possession public key (32 bytes, canonical base64) to a Bifrost account.
/// </summary>
public sealed class CosmeticDeviceBinding
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserAccountId { get; set; }

    public string DevicePublicKeyBase64 { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset LastRefreshedAtUtc { get; set; }

    public DateTimeOffset? RevokedAtUtc { get; set; }
}

/// <summary>
/// Short-lived RFC 8628-style device authorization claim pairing a client's Ed25519 public key with an interactive account approval.
/// </summary>
public sealed class CosmeticDeviceClaim
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string UserCode { get; set; } = string.Empty;

    public string DevicePublicKeyBase64 { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public Guid? ApprovedByUserAccountId { get; set; }

    public DateTimeOffset? ApprovedAtUtc { get; set; }

    public DateTimeOffset? ConsumedAtUtc { get; set; }

    public DateTimeOffset? DeniedAtUtc { get; set; }
}
