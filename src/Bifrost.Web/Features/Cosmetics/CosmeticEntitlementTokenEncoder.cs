using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Bifrost.Web.Features.Cosmetics;

public sealed record DecodedCosmeticEntitlementToken(
    byte Version,
    string AccountId,
    string KeyId,
    long IssuedAtUnix,
    long ExpiresAtUnix,
    byte[] DevicePublicKey,
    ushort[] GrantedSkuIds,
    byte[] IssuerSignature);

/// <summary>
/// Wire-exact RFC 8032 Ed25519 cosmetic entitlement token encoder and verifier.
/// Byte-for-byte identical to <c>RustToDust.Core.CosmeticEntitlementTokenCodec</c> and
/// <c>RustToDust.Net.CosmeticEntitlementVerifier</c>.
/// Wire layout:
/// <c>"rtd.entitlement.v1\0" (19 B) || Version (1 B = 0x01) || AccountIdLen (u16 LE) || AccountId (UTF-8)
/// || KeyIdLen (u16 LE) || KeyId (UTF-8) || IssuedAtUnix (i64 LE) || ExpiresAtUnix (i64 LE)
/// || DevicePublicKey (32 B) || GrantedSkuCount (u16 LE) || GrantedSkuIds (count * u16 LE, strictly ascending non-zero)
/// || IssuerSignature (64 B raw Ed25519)</c>.
/// </summary>
public static class CosmeticEntitlementTokenEncoder
{
    public const byte CurrentVersion = 1;
    public const int PrivateKeySeedLength = 32;
    public const int PublicKeyLength = 32;
    public const int DevicePublicKeyLength = 32;
    public const int IssuerSignatureLength = 64;
    public const int MinAccountIdUtf8Bytes = 1;
    public const int MaxAccountIdUtf8Bytes = 64;
    public const int MinKeyIdUtf8Bytes = 1;
    public const int MaxKeyIdUtf8Bytes = 32;
    public const int MaxGrantedSkuCount = 512;

    // 19-byte ASCII domain tag: "rtd.entitlement.v1\0"
    private static ReadOnlySpan<byte> DomainTag => "rtd.entitlement.v1\0"u8;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Validates an issuer KeyId: 1..32 printable ASCII characters (0x21..0x7E),
    /// forbidding whitespace and <c>RustToDust.Net.CosmeticTrustedKeys</c> delimiters (<c>:</c>, <c>=</c>, <c>,</c>, <c>;</c>).
    /// </summary>
    public static bool IsValidKeyId(string? keyId)
    {
        if (string.IsNullOrEmpty(keyId) ||
            keyId.Length < MinKeyIdUtf8Bytes ||
            keyId.Length > MaxKeyIdUtf8Bytes)
        {
            return false;
        }

        for (int i = 0; i < keyId.Length; i++)
        {
            char c = keyId[i];
            if (c < 0x21 || c > 0x7E)
            {
                return false;
            }

            if (c is ':' or '=' or ',' or ';')
            {
                return false;
            }
        }

        return true;
    }

    public static (byte[] PrivateKeySeed, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] privateSeed = RandomNumberGenerator.GetBytes(PrivateKeySeedLength);
        byte[] publicKey = DerivePublicKey(privateSeed);
        return (privateSeed, publicKey);
    }

    public static byte[] DerivePublicKey(ReadOnlySpan<byte> privateKeySeed)
    {
        if (privateKeySeed.Length != PrivateKeySeedLength)
        {
            throw new ArgumentException($"Private key seed must be exactly {PrivateKeySeedLength} bytes.", nameof(privateKeySeed));
        }

        byte[] seedArr = privateKeySeed.ToArray();
        byte[] publicKey = new byte[PublicKeyLength];
        Ed25519.GeneratePublicKey(seedArr, 0, publicKey, 0);
        return publicKey;
    }

    /// <summary>
    /// Filters out invalid <c>0</c> short IDs, deduplicates, and sorts strictly ascending.
    /// </summary>
    public static ushort[] NormalizeSkuIds(IEnumerable<ushort>? skuIds)
    {
        if (skuIds is null)
        {
            return [];
        }

        var set = new HashSet<ushort>();
        foreach (ushort id in skuIds)
        {
            if (id != 0)
            {
                set.Add(id);
            }
        }

        if (set.Count == 0)
        {
            return [];
        }

        var sorted = new ushort[set.Count];
        set.CopyTo(sorted);
        Array.Sort(sorted);
        return sorted;
    }

    public static byte[] BuildSigningPayload(
        string accountId,
        string keyId,
        long issuedAtUnix,
        long expiresAtUnix,
        ReadOnlySpan<byte> devicePublicKey,
        ReadOnlySpan<ushort> grantedSkuIds)
    {
        ValidateFields(accountId, keyId, issuedAtUnix, expiresAtUnix, devicePublicKey, grantedSkuIds, out int accountByteLen, out int keyByteLen);

        int totalLen = DomainTag.Length
            + 1 // Version
            + 2 + accountByteLen
            + 2 + keyByteLen
            + 8 // IssuedAtUnix
            + 8 // ExpiresAtUnix
            + DevicePublicKeyLength
            + 2 + (grantedSkuIds.Length * 2);

        byte[] payload = new byte[totalLen];
        Span<byte> destination = payload;
        int offset = 0;

        DomainTag.CopyTo(destination.Slice(offset, DomainTag.Length));
        offset += DomainTag.Length;

        destination[offset++] = CurrentVersion;

        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)accountByteLen);
        offset += 2;
        StrictUtf8.GetBytes(accountId, destination.Slice(offset, accountByteLen));
        offset += accountByteLen;

        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)keyByteLen);
        offset += 2;
        StrictUtf8.GetBytes(keyId, destination.Slice(offset, keyByteLen));
        offset += keyByteLen;

        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), issuedAtUnix);
        offset += 8;

        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), expiresAtUnix);
        offset += 8;

        devicePublicKey.CopyTo(destination.Slice(offset, DevicePublicKeyLength));
        offset += DevicePublicKeyLength;

        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)grantedSkuIds.Length);
        offset += 2;

        for (int i = 0; i < grantedSkuIds.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), grantedSkuIds[i]);
            offset += 2;
        }

        return payload;
    }

    /// <summary>
    /// Mints a canonical wire blob (<c>[SigningPayload || 64 B Ed25519 IssuerSignature]</c>).
    /// </summary>
    public static byte[] MintSignedToken(
        string accountId,
        string keyId,
        long issuedAtUnix,
        long expiresAtUnix,
        ReadOnlySpan<byte> devicePublicKey,
        IEnumerable<ushort>? grantedSkuIds,
        ReadOnlySpan<byte> issuerPrivateKeySeed)
    {
        if (issuerPrivateKeySeed.Length != PrivateKeySeedLength)
        {
            throw new ArgumentException($"Issuer private key seed must be exactly {PrivateKeySeedLength} bytes.", nameof(issuerPrivateKeySeed));
        }

        ushort[] normalizedSkus = NormalizeSkuIds(grantedSkuIds);
        byte[] signingPayload = BuildSigningPayload(
            accountId,
            keyId,
            issuedAtUnix,
            expiresAtUnix,
            devicePublicKey,
            normalizedSkus);

        byte[] seedArr = issuerPrivateKeySeed.ToArray();
        byte[] signature = new byte[IssuerSignatureLength];
        Ed25519.Sign(seedArr, 0, signingPayload, 0, signingPayload.Length, signature, 0);

        byte[] blob = new byte[signingPayload.Length + IssuerSignatureLength];
        Buffer.BlockCopy(signingPayload, 0, blob, 0, signingPayload.Length);
        Buffer.BlockCopy(signature, 0, blob, signingPayload.Length, IssuerSignatureLength);
        return blob;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> wireBlob,
        out DecodedCosmeticEntitlementToken? token,
        out ReadOnlySpan<byte> signingPayload)
    {
        token = null;
        signingPayload = default;

        int minHeader = DomainTag.Length + 1 + 2 + MinAccountIdUtf8Bytes + 2 + MinKeyIdUtf8Bytes + 8 + 8 + DevicePublicKeyLength + 2 + IssuerSignatureLength;
        if (wireBlob.Length < minHeader)
        {
            return false;
        }

        if (!wireBlob.Slice(0, DomainTag.Length).SequenceEqual(DomainTag))
        {
            return false;
        }

        int offset = DomainTag.Length;
        byte version = wireBlob[offset++];
        if (version != CurrentVersion)
        {
            return false;
        }

        if (offset + 2 > wireBlob.Length)
        {
            return false;
        }

        int accountLen = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
        offset += 2;
        if (accountLen < MinAccountIdUtf8Bytes || accountLen > MaxAccountIdUtf8Bytes || offset + accountLen > wireBlob.Length)
        {
            return false;
        }

        string accountId;
        try
        {
            accountId = StrictUtf8.GetString(wireBlob.Slice(offset, accountLen));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(accountId))
        {
            return false;
        }

        offset += accountLen;

        if (offset + 2 > wireBlob.Length)
        {
            return false;
        }

        int keyLen = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
        offset += 2;
        if (keyLen < MinKeyIdUtf8Bytes || keyLen > MaxKeyIdUtf8Bytes || offset + keyLen > wireBlob.Length)
        {
            return false;
        }

        string keyId;
        try
        {
            keyId = StrictUtf8.GetString(wireBlob.Slice(offset, keyLen));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (!IsValidKeyId(keyId))
        {
            return false;
        }

        offset += keyLen;

        if (offset + 8 + 8 + DevicePublicKeyLength + 2 > wireBlob.Length)
        {
            return false;
        }

        long issuedAtUnix = BinaryPrimitives.ReadInt64LittleEndian(wireBlob.Slice(offset, 8));
        offset += 8;

        long expiresAtUnix = BinaryPrimitives.ReadInt64LittleEndian(wireBlob.Slice(offset, 8));
        offset += 8;

        if (expiresAtUnix < issuedAtUnix)
        {
            return false;
        }

        byte[] devicePubKey = wireBlob.Slice(offset, DevicePublicKeyLength).ToArray();
        offset += DevicePublicKeyLength;

        int skuCount = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
        offset += 2;
        if (skuCount > MaxGrantedSkuCount)
        {
            return false;
        }

        int skuBytes = skuCount * 2;
        if (offset + skuBytes + IssuerSignatureLength != wireBlob.Length)
        {
            return false;
        }

        ushort[] grantedSkuIds = skuCount == 0 ? [] : new ushort[skuCount];
        ushort prevSku = 0;
        for (int i = 0; i < skuCount; i++)
        {
            ushort sku = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
            offset += 2;
            if (sku == 0 || (i > 0 && sku <= prevSku))
            {
                return false;
            }

            grantedSkuIds[i] = sku;
            prevSku = sku;
        }

        int payloadLength = offset;
        byte[] issuerSig = wireBlob.Slice(offset, IssuerSignatureLength).ToArray();

        signingPayload = wireBlob.Slice(0, payloadLength);
        token = new DecodedCosmeticEntitlementToken(
            version,
            accountId,
            keyId,
            issuedAtUnix,
            expiresAtUnix,
            devicePubKey,
            grantedSkuIds,
            issuerSig);
        return true;
    }

    public static bool TryDecodeAndVerify(
        ReadOnlySpan<byte> wireBlob,
        IReadOnlyDictionary<string, byte[]> trustedIssuerPublicKeys,
        out DecodedCosmeticEntitlementToken? token,
        out string? error)
    {
        error = null;
        if (!TryDecode(wireBlob, out token, out ReadOnlySpan<byte> signingPayload) || token is null)
        {
            error = "Malformed entitlement token.";
            return false;
        }

        if (trustedIssuerPublicKeys is null ||
            !trustedIssuerPublicKeys.TryGetValue(token.KeyId, out byte[]? issuerPublicKey) ||
            issuerPublicKey is null ||
            issuerPublicKey.Length != PublicKeyLength)
        {
            token = null;
            error = "Untrusted issuer KeyId.";
            return false;
        }

        byte[] payloadArr = signingPayload.ToArray();
        if (!Ed25519.Verify(token.IssuerSignature, 0, issuerPublicKey, 0, payloadArr, 0, payloadArr.Length))
        {
            token = null;
            error = "Invalid issuer Ed25519 signature.";
            return false;
        }

        return true;
    }

    private static void ValidateFields(
        string accountId,
        string keyId,
        long issuedAtUnix,
        long expiresAtUnix,
        ReadOnlySpan<byte> devicePublicKey,
        ReadOnlySpan<ushort> grantedSkuIds,
        out int accountByteLen,
        out int keyByteLen)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("AccountId must be non-empty.", nameof(accountId));
        }

        accountByteLen = StrictUtf8.GetByteCount(accountId);
        if (accountByteLen < MinAccountIdUtf8Bytes || accountByteLen > MaxAccountIdUtf8Bytes)
        {
            throw new ArgumentException($"AccountId UTF-8 length must be {MinAccountIdUtf8Bytes}..{MaxAccountIdUtf8Bytes} bytes.", nameof(accountId));
        }

        if (!IsValidKeyId(keyId))
        {
            throw new ArgumentException(
                $"KeyId must be {MinKeyIdUtf8Bytes}..{MaxKeyIdUtf8Bytes} printable ASCII characters and must not contain ':', '=', ',', ';', or whitespace.",
                nameof(keyId));
        }

        keyByteLen = StrictUtf8.GetByteCount(keyId);

        if (expiresAtUnix < issuedAtUnix)
        {
            throw new ArgumentException("ExpiresAtUnix must be greater than or equal to IssuedAtUnix.", nameof(expiresAtUnix));
        }

        if (devicePublicKey.Length != DevicePublicKeyLength)
        {
            throw new ArgumentException($"DevicePublicKey must be exactly {DevicePublicKeyLength} bytes.", nameof(devicePublicKey));
        }

        if (grantedSkuIds.Length > MaxGrantedSkuCount)
        {
            throw new ArgumentException($"GrantedSkuIds count exceeds maximum ({MaxGrantedSkuCount}).", nameof(grantedSkuIds));
        }

        ushort prev = 0;
        for (int i = 0; i < grantedSkuIds.Length; i++)
        {
            ushort sku = grantedSkuIds[i];
            if (sku == 0)
            {
                throw new ArgumentException("GrantedSkuIds cannot contain 0.", nameof(grantedSkuIds));
            }

            if (i > 0 && sku <= prev)
            {
                throw new ArgumentException("GrantedSkuIds must be strictly ascending and deduplicated.", nameof(grantedSkuIds));
            }

            prev = sku;
        }
    }
}
