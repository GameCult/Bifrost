using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Bifrost.Web.Features.Cosmetics;

public enum DeviceClaimCreateStatus
{
    Created,
    InvalidRequest,
    NotConfigured
}

public sealed record DeviceClaimCreateResult(
    DeviceClaimCreateStatus Status,
    string Message,
    Guid? ClaimId = null,
    string? UserCode = null,
    string? VerificationUrl = null,
    long ExpiresAtUnix = 0,
    int PollIntervalSeconds = 5);

public enum DeviceClaimApproveStatus
{
    Approved,
    InvalidRequest,
    NotFound,
    Expired,
    Denied,
    AlreadyConsumed,
    AlreadyApprovedByAnotherUser,
    AccountNotFound,
    AccountSuspended
}

public sealed record DeviceClaimApproveResult(
    DeviceClaimApproveStatus Status,
    string Message,
    Guid? BindingId = null);

public enum DeviceClaimDenyStatus
{
    Denied,
    InvalidRequest,
    NotFound,
    Expired,
    AlreadyApproved,
    AlreadyConsumed,
    AccountNotFound,
    AccountSuspended
}

public sealed record DeviceClaimDenyResult(
    DeviceClaimDenyStatus Status,
    string Message);

public enum CosmeticTokenIssueStatus
{
    Issued,
    NotConfigured,
    InvalidRequest,
    NotFound,
    AuthorizationPending,
    Expired,
    Denied,
    AlreadyConsumed,
    DeviceKeyMismatch,
    InvalidProofOfPossession,
    ExpiredOrInvalidChallenge,
    DeviceNotBound,
    AccountNotFound,
    AccountSuspended
}

public sealed record CosmeticTokenIssueResult(
    CosmeticTokenIssueStatus Status,
    string Message,
    string? TokenBase64 = null,
    long ExpiresAtUnix = 0,
    long BalanceCultCoin = 0,
    string? AccountName = null,
    Guid? BindingId = null);

public enum RefreshChallengeStatus
{
    Issued,
    NotConfigured,
    InvalidRequest
}

public sealed record RefreshChallengeResult(
    RefreshChallengeStatus Status,
    string Message,
    string? Challenge = null,
    long ExpiresAtUnix = 0);

public enum DeviceBindingRevokeStatus
{
    Revoked,
    AlreadyRevoked,
    NotFound
}

public sealed record DeviceBindingRevokeResult(
    DeviceBindingRevokeStatus Status,
    string Message);

/// <summary>
/// Owns RFC 8628-style cosmetic device claims, device public-key bindings, stateless 30-second HMAC-SHA256
/// PoP refresh challenges, and wire-exact RFC 8032 Ed25519 entitlement token minting.
/// </summary>
public sealed class CosmeticTokenService(
    BifrostDbContext db,
    CosmeticKeyMaterial keyMaterial,
    AuditTrailService audit,
    TimeProvider time,
    IOptions<BifrostHostOptions> hostOptions)
{
    public static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(10);
    public const int RefreshChallengeLifetimeSeconds = 30;
    public const int MaxFutureChallengeSkewSeconds = 5;
    private const string LiveDeviceBindingIndex = "UX_CosmeticDeviceBindings_DevicePublicKey_Live";
    private const int MaxDeviceBindAttempts = 3;

    // Distinct domain tags so a signature for one flow can never replay against another.
    private static ReadOnlySpan<byte> ClaimPopDomainTag => "rtd.bifrost.claim.v1\0"u8;
    private static ReadOnlySpan<byte> RefreshPopDomainTag => "rtd.bifrost.refresh.v1\0"u8;
    private static readonly byte[] ChallengeMacDomainPrefix = "rtd.bifrost.refresh-chal.v1\0"u8.ToArray();

    // Unambiguous uppercase alphabet (omits 0, O, 1, I, L).
    private const string UserCodeAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>
    /// Builds the exact Proof-of-Possession signing payload for exchanging an approved device claim:
    /// <c>"rtd.bifrost.claim.v1\0" || UTF8(claimId.ToString("D")) || devicePubKey32</c>.
    /// </summary>
    public static byte[] BuildClaimPopPayload(Guid claimId, ReadOnlySpan<byte> devicePublicKey32)
    {
        if (devicePublicKey32.Length != CosmeticEntitlementTokenEncoder.DevicePublicKeyLength)
        {
            throw new ArgumentException("DevicePublicKey must be 32 bytes.", nameof(devicePublicKey32));
        }

        byte[] idBytes = Encoding.UTF8.GetBytes(claimId.ToString("D"));
        byte[] payload = new byte[ClaimPopDomainTag.Length + idBytes.Length + devicePublicKey32.Length];
        int offset = 0;
        ClaimPopDomainTag.CopyTo(payload.AsSpan(offset, ClaimPopDomainTag.Length));
        offset += ClaimPopDomainTag.Length;
        idBytes.CopyTo(payload.AsSpan(offset, idBytes.Length));
        offset += idBytes.Length;
        devicePublicKey32.CopyTo(payload.AsSpan(offset, devicePublicKey32.Length));
        return payload;
    }

    /// <summary>
    /// Builds the exact Proof-of-Possession signing payload for silent token refresh:
    /// <c>"rtd.bifrost.refresh.v1\0" || UTF8(challenge) || devicePubKey32</c>.
    /// </summary>
    public static byte[] BuildRefreshPopPayload(string challenge, ReadOnlySpan<byte> devicePublicKey32)
    {
        ArgumentException.ThrowIfNullOrEmpty(challenge);
        if (devicePublicKey32.Length != CosmeticEntitlementTokenEncoder.DevicePublicKeyLength)
        {
            throw new ArgumentException("DevicePublicKey must be 32 bytes.", nameof(devicePublicKey32));
        }

        byte[] challengeBytes = Encoding.UTF8.GetBytes(challenge);
        byte[] payload = new byte[RefreshPopDomainTag.Length + challengeBytes.Length + devicePublicKey32.Length];
        int offset = 0;
        RefreshPopDomainTag.CopyTo(payload.AsSpan(offset, RefreshPopDomainTag.Length));
        offset += RefreshPopDomainTag.Length;
        challengeBytes.CopyTo(payload.AsSpan(offset, challengeBytes.Length));
        offset += challengeBytes.Length;
        devicePublicKey32.CopyTo(payload.AsSpan(offset, devicePublicKey32.Length));
        return payload;
    }

    public static byte[] SignPopPayload(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> devicePrivateKeySeed32)
    {
        if (devicePrivateKeySeed32.Length != CosmeticEntitlementTokenEncoder.PrivateKeySeedLength)
        {
            throw new ArgumentException("DevicePrivateKeySeed must be 32 bytes.", nameof(devicePrivateKeySeed32));
        }

        byte[] seed = devicePrivateKeySeed32.ToArray();
        byte[] message = payload.ToArray();
        byte[] sig = new byte[CosmeticEntitlementTokenEncoder.IssuerSignatureLength];
        Ed25519.Sign(seed, 0, message, 0, message.Length, sig, 0);
        return sig;
    }

    public async Task<DeviceClaimCreateResult> CreateDeviceClaimAsync(string? devicePublicKeyBase64, CancellationToken ct)
    {
        if (!keyMaterial.IsConfigured)
        {
            return new DeviceClaimCreateResult(DeviceClaimCreateStatus.NotConfigured, "Cosmetic issuer is not configured.");
        }

        if (!TryDecodeDevicePublicKey(devicePublicKeyBase64, out _, out string canonicalPubKey))
        {
            return new DeviceClaimCreateResult(
                DeviceClaimCreateStatus.InvalidRequest,
                "DevicePublicKeyBase64 must be valid base64 encoding 32 raw Ed25519 public key bytes.");
        }

        var now = time.GetUtcNow();
        await PruneExpiredUnapprovedClaimsAsync(now, ct);

        var expiresAt = now + ClaimLifetime;
        string userCode = GenerateUserCode();

        var claim = new CosmeticDeviceClaim
        {
            Id = Guid.NewGuid(),
            UserCode = userCode,
            DevicePublicKeyBase64 = canonicalPubKey,
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAt
        };
        db.CosmeticDeviceClaims.Add(claim);
        await db.SaveChangesAsync(ct);

        string baseUrl = string.IsNullOrWhiteSpace(hostOptions.Value.PublicBaseUrl)
            ? "https://bifrost.gamecult.org"
            : hostOptions.Value.PublicBaseUrl.TrimEnd('/');
        string verificationUrl = $"{baseUrl}/Cosmetics/Claim?code={Uri.EscapeDataString(userCode)}";

        return new DeviceClaimCreateResult(
            DeviceClaimCreateStatus.Created,
            "Device claim created.",
            claim.Id,
            claim.UserCode,
            verificationUrl,
            expiresAt.ToUnixTimeSeconds(),
            PollIntervalSeconds: 5);
    }

    public async Task<DeviceClaimApproveResult> ApproveDeviceClaimAsync(
        Guid userAccountId,
        string? userCode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userCode))
        {
            return new DeviceClaimApproveResult(DeviceClaimApproveStatus.InvalidRequest, "UserCode is required.");
        }

        string normalizedCode = userCode.Trim().ToUpperInvariant();

        var (account, isSuspended) = await CosmeticPersistenceHelpers.LoadAccountAsync(db, userAccountId, ct);
        if (account is null)
        {
            return new DeviceClaimApproveResult(DeviceClaimApproveStatus.AccountNotFound, "Account not found.");
        }

        if (isSuspended)
        {
            return new DeviceClaimApproveResult(DeviceClaimApproveStatus.AccountSuspended, "Suspended accounts cannot approve device claims.");
        }

        var now = time.GetUtcNow();
        DeviceClaimApproveResult? earlyResult = null;
        CosmeticDeviceClaim? pendingClaim = null;

        var bound = await BindDeviceCoreAsync(
            userAccountId,
            label: "Game client",
            now,
            prepareAsync: async token =>
            {
                pendingClaim = await db.CosmeticDeviceClaims.SingleOrDefaultAsync(x => x.UserCode == normalizedCode, token);
                if (pendingClaim is null)
                {
                    earlyResult = new DeviceClaimApproveResult(DeviceClaimApproveStatus.NotFound, "Device claim not found.");
                    return null;
                }

                if (pendingClaim.DeniedAtUtc is not null)
                {
                    earlyResult = new DeviceClaimApproveResult(DeviceClaimApproveStatus.Denied, "Device claim was denied.");
                    return null;
                }

                if (pendingClaim.ConsumedAtUtc is not null)
                {
                    earlyResult = new DeviceClaimApproveResult(DeviceClaimApproveStatus.AlreadyConsumed, "Device claim has already been consumed.");
                    return null;
                }

                if (pendingClaim.ExpiresAtUtc <= now)
                {
                    earlyResult = new DeviceClaimApproveResult(DeviceClaimApproveStatus.Expired, "Device claim has expired.");
                    return null;
                }

                if (pendingClaim.ApprovedAtUtc is not null)
                {
                    if (pendingClaim.ApprovedByUserAccountId != userAccountId)
                    {
                        earlyResult = new DeviceClaimApproveResult(
                            DeviceClaimApproveStatus.AlreadyApprovedByAnotherUser,
                            "Device claim was already approved by another account.");
                        return null;
                    }

                    var existingBinding = await db.CosmeticDeviceBindings
                        .AsNoTracking()
                        .SingleOrDefaultAsync(
                            x => x.UserAccountId == userAccountId &&
                                 x.DevicePublicKeyBase64 == pendingClaim.DevicePublicKeyBase64 &&
                                 x.RevokedAtUtc == null,
                            token);
                    earlyResult = new DeviceClaimApproveResult(
                        DeviceClaimApproveStatus.Approved,
                        "Device claim already approved.",
                        existingBinding?.Id);
                    return null;
                }

                return pendingClaim.DevicePublicKeyBase64;
            },
            onBindingStaged: binding =>
            {
                pendingClaim!.ApprovedByUserAccountId = userAccountId;
                pendingClaim.ApprovedAtUtc = now;
                return (
                    nameof(CosmeticDeviceClaim),
                    pendingClaim.Id,
                    "cosmetics.device_claim.approved",
                    $"Approved device claim {pendingClaim.UserCode} and bound device {binding.Id:D}.");
            },
            ct);

        return earlyResult
            ?? new DeviceClaimApproveResult(DeviceClaimApproveStatus.Approved, "Device claim approved.", bound!.Id);
    }

    public async Task<DeviceClaimDenyResult> DenyDeviceClaimAsync(
        Guid userAccountId,
        string? userCode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userCode))
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.InvalidRequest, "UserCode is required.");
        }

        string normalizedCode = userCode.Trim().ToUpperInvariant();

        var (account, isSuspended) = await CosmeticPersistenceHelpers.LoadAccountAsync(db, userAccountId, ct);
        if (account is null)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.AccountNotFound, "Account not found.");
        }

        if (isSuspended)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.AccountSuspended, "Suspended accounts cannot act on device claims.");
        }

        var now = time.GetUtcNow();
        var claim = await db.CosmeticDeviceClaims.SingleOrDefaultAsync(x => x.UserCode == normalizedCode, ct);
        if (claim is null)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.NotFound, "Device claim not found.");
        }

        if (claim.DeniedAtUtc is not null)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.Denied, "Device claim already denied.");
        }

        if (claim.ConsumedAtUtc is not null)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.AlreadyConsumed, "Device claim has already been consumed.");
        }

        if (claim.ApprovedAtUtc is not null)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.AlreadyApproved, "Device claim has already been approved.");
        }

        if (claim.ExpiresAtUtc <= now)
        {
            return new DeviceClaimDenyResult(DeviceClaimDenyStatus.Expired, "Device claim has expired.");
        }

        claim.DeniedAtUtc = now;
        await audit.RecordAsync(
            userAccountId,
            nameof(CosmeticDeviceClaim),
            claim.Id,
            "cosmetics.device_claim.denied",
            $"Denied device claim {claim.UserCode}.",
            ct);

        return new DeviceClaimDenyResult(DeviceClaimDenyStatus.Denied, "Device claim denied.");
    }

    public async Task<CosmeticTokenIssueResult> ExchangeApprovedClaimForTokenAsync(
        Guid claimId,
        string? devicePublicKeyBase64,
        string? popSignatureBase64,
        CancellationToken ct)
    {
        if (!keyMaterial.IsConfigured)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.NotConfigured, "Cosmetic issuer is not configured.");
        }

        if (!TryDecodeDevicePublicKey(devicePublicKeyBase64, out byte[] pubKey32, out string canonicalPubKey) ||
            !TryDecodeSignature(popSignatureBase64, out byte[] popSig64))
        {
            return new CosmeticTokenIssueResult(
                CosmeticTokenIssueStatus.InvalidRequest,
                "DevicePublicKeyBase64 (32 bytes) and PopSignatureBase64 (64 bytes) are required.");
        }

        var claim = await db.CosmeticDeviceClaims.SingleOrDefaultAsync(x => x.Id == claimId, ct);
        if (claim is null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.NotFound, "Device claim not found.");
        }

        if (!string.Equals(claim.DevicePublicKeyBase64, canonicalPubKey, StringComparison.Ordinal))
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.DeviceKeyMismatch, "Device public key does not match claim.");
        }

        byte[] popPayload = BuildClaimPopPayload(claim.Id, pubKey32);
        if (!Ed25519.Verify(popSig64, 0, pubKey32, 0, popPayload, 0, popPayload.Length))
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.InvalidProofOfPossession, "Invalid device Proof-of-Possession signature.");
        }

        var now = time.GetUtcNow();
        if (claim.DeniedAtUtc is not null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.Denied, "Device claim was denied.");
        }

        if (claim.ConsumedAtUtc is not null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AlreadyConsumed, "Device claim has already been consumed.");
        }

        if (claim.ExpiresAtUtc <= now)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.Expired, "Device claim has expired.");
        }

        if (claim.ApprovedByUserAccountId is not { } accountId || claim.ApprovedAtUtc is null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AuthorizationPending, "Authorization pending.");
        }

        var (account, isSuspended) = await CosmeticPersistenceHelpers.LoadAccountAsync(db, accountId, ct);
        if (account is null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AccountNotFound, "Account not found.");
        }

        if (isSuspended)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AccountSuspended, "Account is suspended.");
        }

        var binding = await db.CosmeticDeviceBindings.SingleOrDefaultAsync(
            x => x.UserAccountId == accountId && x.DevicePublicKeyBase64 == canonicalPubKey && x.RevokedAtUtc == null,
            ct);
        if (binding is null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.DeviceNotBound, "Device binding is not active.");
        }

        if (db.Database.IsRelational())
        {
            int updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CosmeticDeviceClaims"
                SET "ConsumedAtUtc" = {now}
                WHERE "Id" = {claim.Id}
                  AND "ConsumedAtUtc" IS NULL
                  AND "DeniedAtUtc" IS NULL
                  AND "ApprovedAtUtc" IS NOT NULL
                  AND "ExpiresAtUtc" > {now}
                """, ct);
            if (updated == 0)
            {
                return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AlreadyConsumed, "Device claim has already been consumed.");
            }
        }
        else
        {
            claim.ConsumedAtUtc = now;
        }

        binding.LastRefreshedAtUtc = now;
        await db.SaveChangesAsync(ct);

        return await MintForAccountAsync(account, pubKey32, binding.Id, now, ct);
    }

    public RefreshChallengeResult IssueRefreshChallenge(string? devicePublicKeyBase64)
    {
        if (!keyMaterial.IsConfigured)
        {
            return new RefreshChallengeResult(RefreshChallengeStatus.NotConfigured, "Cosmetic issuer is not configured.");
        }

        if (!TryDecodeDevicePublicKey(devicePublicKeyBase64, out _, out string canonicalPubKey))
        {
            return new RefreshChallengeResult(
                RefreshChallengeStatus.InvalidRequest,
                "DevicePublicKeyBase64 must be valid base64 encoding 32 raw Ed25519 public key bytes.");
        }

        long issuedUnix = time.GetUtcNow().ToUnixTimeSeconds();
        string nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        byte[] mac = ComputeChallengeMac(issuedUnix, nonce, canonicalPubKey);
        string challenge = $"{issuedUnix.ToString(CultureInfo.InvariantCulture)}.{nonce}.{WebEncoders.Base64UrlEncode(mac)}";

        return new RefreshChallengeResult(
            RefreshChallengeStatus.Issued,
            "Refresh challenge issued.",
            challenge,
            issuedUnix + RefreshChallengeLifetimeSeconds);
    }

    public async Task<CosmeticTokenIssueResult> RefreshTokenAsync(
        string? devicePublicKeyBase64,
        string? challenge,
        string? popSignatureBase64,
        CancellationToken ct)
    {
        if (!keyMaterial.IsConfigured)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.NotConfigured, "Cosmetic issuer is not configured.");
        }

        if (!TryDecodeDevicePublicKey(devicePublicKeyBase64, out byte[] pubKey32, out string canonicalPubKey) ||
            !TryDecodeSignature(popSignatureBase64, out byte[] popSig64) ||
            string.IsNullOrWhiteSpace(challenge))
        {
            return new CosmeticTokenIssueResult(
                CosmeticTokenIssueStatus.InvalidRequest,
                "DevicePublicKeyBase64, challenge, and PopSignatureBase64 are required.");
        }

        var now = time.GetUtcNow();
        if (!VerifyRefreshChallenge(challenge, canonicalPubKey, now.ToUnixTimeSeconds()))
        {
            return new CosmeticTokenIssueResult(
                CosmeticTokenIssueStatus.ExpiredOrInvalidChallenge,
                "Refresh challenge is invalid or expired.");
        }

        byte[] popPayload = BuildRefreshPopPayload(challenge, pubKey32);
        if (!Ed25519.Verify(popSig64, 0, pubKey32, 0, popPayload, 0, popPayload.Length))
        {
            return new CosmeticTokenIssueResult(
                CosmeticTokenIssueStatus.InvalidProofOfPossession,
                "Invalid device Proof-of-Possession signature.");
        }

        var binding = await db.CosmeticDeviceBindings.SingleOrDefaultAsync(
            x => x.DevicePublicKeyBase64 == canonicalPubKey && x.RevokedAtUtc == null,
            ct);
        if (binding is null)
        {
            return new CosmeticTokenIssueResult(
                CosmeticTokenIssueStatus.DeviceNotBound,
                "Device public key is not bound to any active account.");
        }

        var (account, isSuspended) = await CosmeticPersistenceHelpers.LoadAccountAsync(db, binding.UserAccountId, ct);
        if (account is null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AccountNotFound, "Account not found.");
        }

        if (isSuspended)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AccountSuspended, "Account is suspended.");
        }

        binding.LastRefreshedAtUtc = now;
        await db.SaveChangesAsync(ct);

        return await MintForAccountAsync(account, pubKey32, binding.Id, now, ct);
    }

    public async Task<CosmeticTokenIssueResult> BindDeviceAndMintDirectAsync(
        Guid userAccountId,
        string? devicePublicKeyBase64,
        string? label,
        CancellationToken ct)
    {
        if (!keyMaterial.IsConfigured)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.NotConfigured, "Cosmetic issuer is not configured.");
        }

        if (!TryDecodeDevicePublicKey(devicePublicKeyBase64, out byte[] pubKey32, out string canonicalPubKey))
        {
            return new CosmeticTokenIssueResult(
                CosmeticTokenIssueStatus.InvalidRequest,
                "DevicePublicKeyBase64 must be valid base64 encoding 32 raw Ed25519 public key bytes.");
        }

        var (account, isSuspended) = await CosmeticPersistenceHelpers.LoadAccountAsync(db, userAccountId, ct);
        if (account is null)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AccountNotFound, "Account not found.");
        }

        if (isSuspended)
        {
            return new CosmeticTokenIssueResult(CosmeticTokenIssueStatus.AccountSuspended, "Suspended accounts cannot bind devices.");
        }

        var now = time.GetUtcNow();
        string trimmedLabel = CosmeticPersistenceHelpers.Truncate(
            string.IsNullOrWhiteSpace(label) ? "Direct device" : label.Trim(),
            80);

        var binding = await BindDeviceCoreAsync(
            userAccountId,
            trimmedLabel,
            now,
            prepareAsync: _ => Task.FromResult<string?>(canonicalPubKey),
            onBindingStaged: b => (
                nameof(CosmeticDeviceBinding),
                b.Id,
                "cosmetics.device.bound_direct",
                $"Bound device {b.Id:D} ({trimmedLabel}) directly."),
            ct);

        return await MintForAccountAsync(account, pubKey32, binding!.Id, now, ct);
    }

    public async Task<CosmeticDeviceClaim?> FindDeviceClaimByCodeAsync(string? userCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userCode))
        {
            return null;
        }

        string normalizedCode = userCode.Trim().ToUpperInvariant();
        return await db.CosmeticDeviceClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserCode == normalizedCode, ct);
    }

    public async Task<DeviceBindingRevokeResult> RevokeDeviceBindingAsync(
        Guid userAccountId,
        Guid bindingId,
        CancellationToken ct)
    {
        var binding = await db.CosmeticDeviceBindings
            .SingleOrDefaultAsync(x => x.Id == bindingId && x.UserAccountId == userAccountId, ct);
        if (binding is null)
        {
            return new DeviceBindingRevokeResult(DeviceBindingRevokeStatus.NotFound, "Device binding not found.");
        }

        if (binding.RevokedAtUtc is not null)
        {
            return new DeviceBindingRevokeResult(DeviceBindingRevokeStatus.AlreadyRevoked, "Device binding is already revoked.");
        }

        binding.RevokedAtUtc = time.GetUtcNow();
        await audit.RecordAsync(
            userAccountId,
            nameof(CosmeticDeviceBinding),
            binding.Id,
            "cosmetics.device.revoked",
            $"Revoked cosmetic device binding {binding.Id:D} ({binding.Label}).",
            ct);

        return new DeviceBindingRevokeResult(DeviceBindingRevokeStatus.Revoked, "Device binding revoked.");
    }

    /// <summary>
    /// Formats a short human-readable SHA-256 fingerprint for a canonical base64 Ed25519 device public key.
    /// </summary>
    public static string ComputePublicKeyFingerprint(string devicePublicKeyBase64)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(devicePublicKeyBase64);
        byte[] hash = SHA256.HashData(bytes);
        string hex = Convert.ToHexString(hash.AsSpan(0, 8));
        return $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
    }

    /// <summary>
    /// Sole writer for <see cref="CosmeticDeviceBinding"/> rotations. Revokes any prior live binding for the
    /// public key and inserts the new row inside a transaction, retrying on Postgres unique-violation races
    /// against <c>UX_CosmeticDeviceBindings_DevicePublicKey_Live</c>.
    /// </summary>
    private async Task<CosmeticDeviceBinding?> BindDeviceCoreAsync(
        Guid userAccountId,
        string label,
        DateTimeOffset now,
        Func<CancellationToken, Task<string?>> prepareAsync,
        Func<CosmeticDeviceBinding, (string EntityType, Guid EntityId, string Action, string Detail)> onBindingStaged,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < MaxDeviceBindAttempts; attempt++)
        {
            await using var tx = await CosmeticPersistenceHelpers.BeginRelationalTransactionAsync(db, ct);

            string? canonicalPubKey = await prepareAsync(ct);
            if (canonicalPubKey is null)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(ct);
                }

                return null;
            }

            var priorLiveBindings = await db.CosmeticDeviceBindings
                .Where(x => x.DevicePublicKeyBase64 == canonicalPubKey && x.RevokedAtUtc == null)
                .ToListAsync(ct);
            if (priorLiveBindings.Count > 0)
            {
                foreach (var prior in priorLiveBindings)
                {
                    prior.RevokedAtUtc = now;
                }

                await db.SaveChangesAsync(ct);
            }

            var binding = new CosmeticDeviceBinding
            {
                Id = Guid.NewGuid(),
                UserAccountId = userAccountId,
                DevicePublicKeyBase64 = canonicalPubKey,
                Label = label,
                CreatedAtUtc = now,
                LastRefreshedAtUtc = now
            };
            db.CosmeticDeviceBindings.Add(binding);

            var (entityType, entityId, action, detail) = onBindingStaged(binding);
            try
            {
                await audit.RecordAsync(userAccountId, entityType, entityId, action, detail, ct);
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }

                return binding;
            }
            catch (DbUpdateException error) when (
                attempt + 1 < MaxDeviceBindAttempts &&
                CosmeticPersistenceHelpers.IsUniqueViolation(error, LiveDeviceBindingIndex))
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(ct);
                }

                db.ChangeTracker.Clear();
            }
        }

        throw new InvalidOperationException("Failed to bind cosmetic device after retries due to concurrent binding updates.");
    }

    private async Task PruneExpiredUnapprovedClaimsAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.CosmeticDeviceClaims
                .Where(x => x.ExpiresAtUtc < now && x.ApprovedAtUtc == null)
                .ExecuteDeleteAsync(ct);
            return;
        }

        var expired = await db.CosmeticDeviceClaims
            .Where(x => x.ExpiresAtUtc < now && x.ApprovedAtUtc == null)
            .ToListAsync(ct);
        if (expired.Count > 0)
        {
            db.CosmeticDeviceClaims.RemoveRange(expired);
        }
    }

    private async Task<CosmeticTokenIssueResult> MintForAccountAsync(
        UserAccount account,
        byte[] devicePubKey32,
        Guid bindingId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var liveSkuIds = await db.CosmeticUnlocks
            .AsNoTracking()
            .Where(x => x.UserAccountId == account.Id && x.RevokedAtUtc == null)
            .Select(x => (ushort)x.SkuShortId)
            .ToListAsync(ct);

        long balance = await db.CultCoinWallets
            .AsNoTracking()
            .Where(x => x.UserAccountId == account.Id)
            .Select(x => (long?)x.BalanceCoins)
            .SingleOrDefaultAsync(ct) ?? 0L;

        long issuedAtUnix = now.ToUnixTimeSeconds();
        long expiresAtUnix = issuedAtUnix + (long)keyMaterial.TokenLifetime.TotalSeconds;

        byte[] rawToken = CosmeticEntitlementTokenEncoder.MintSignedToken(
            account.Id.ToString("D"),
            keyMaterial.ActiveKeyId,
            issuedAtUnix,
            expiresAtUnix,
            devicePubKey32,
            liveSkuIds,
            keyMaterial.ActivePrivateKeySeed);

        return new CosmeticTokenIssueResult(
            CosmeticTokenIssueStatus.Issued,
            "Entitlement token issued.",
            Convert.ToBase64String(rawToken),
            expiresAtUnix,
            balance,
            ResolveAccountName(account),
            bindingId);
    }

    private bool VerifyRefreshChallenge(string challenge, string canonicalPubKey, long nowUnix)
    {
        string[] parts = challenge.Split('.');
        if (parts.Length != 3 ||
            string.IsNullOrEmpty(parts[1]) ||
            string.IsNullOrEmpty(parts[2]) ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long issuedUnix))
        {
            return false;
        }

        if (issuedUnix > nowUnix + MaxFutureChallengeSkewSeconds ||
            nowUnix > issuedUnix + RefreshChallengeLifetimeSeconds)
        {
            return false;
        }

        byte[] suppliedMac;
        try
        {
            suppliedMac = WebEncoders.Base64UrlDecode(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (suppliedMac.Length != SHA256.HashSizeInBytes)
        {
            return false;
        }

        byte[] expectedMac = ComputeChallengeMac(issuedUnix, parts[1], canonicalPubKey);
        return CryptographicOperations.FixedTimeEquals(suppliedMac, expectedMac);
    }

    private byte[] ComputeChallengeMac(long issuedUnix, string nonce, string canonicalPubKey)
    {
        byte[] body = Encoding.UTF8.GetBytes($"{issuedUnix.ToString(CultureInfo.InvariantCulture)}.{nonce}.{canonicalPubKey}");
        byte[] input = new byte[ChallengeMacDomainPrefix.Length + body.Length];
        Buffer.BlockCopy(ChallengeMacDomainPrefix, 0, input, 0, ChallengeMacDomainPrefix.Length);
        Buffer.BlockCopy(body, 0, input, ChallengeMacDomainPrefix.Length, body.Length);
        return HMACSHA256.HashData(keyMaterial.ChallengeHmacKey, input);
    }

    private static bool TryDecodeDevicePublicKey(string? base64, out byte[] pubKey32, out string canonicalBase64)
    {
        pubKey32 = [];
        canonicalBase64 = string.Empty;
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(base64.Trim());
            if (decoded.Length != CosmeticEntitlementTokenEncoder.DevicePublicKeyLength)
            {
                return false;
            }

            pubKey32 = decoded;
            canonicalBase64 = Convert.ToBase64String(decoded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryDecodeSignature(string? base64, out byte[] sig64)
    {
        sig64 = [];
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(base64.Trim());
            if (decoded.Length != CosmeticEntitlementTokenEncoder.IssuerSignatureLength)
            {
                return false;
            }

            sig64 = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string GenerateUserCode()
    {
        Span<char> chars = stackalloc char[13];
        chars[0] = 'R';
        chars[1] = 'T';
        chars[2] = 'D';
        chars[3] = '-';
        for (int i = 0; i < 4; i++)
        {
            chars[4 + i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        }

        chars[8] = '-';
        for (int i = 0; i < 4; i++)
        {
            chars[9 + i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        }

        return new string(chars);
    }

    private static string ResolveAccountName(UserAccount account) =>
        !string.IsNullOrWhiteSpace(account.DisplayName)
            ? account.DisplayName
            : !string.IsNullOrWhiteSpace(account.BifrostIdentity)
                ? account.BifrostIdentity
                : account.GitHubLogin;
}
