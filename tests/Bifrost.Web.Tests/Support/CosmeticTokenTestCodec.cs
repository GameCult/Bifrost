using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Bifrost.Web.Features.Cosmetics;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Bifrost.Web.Tests.Support;

internal sealed record DecodedCosmeticEntitlementToken(
    byte Version,
    string AccountId,
    string KeyId,
    long IssuedAtUnix,
    long ExpiresAtUnix,
    byte[] DevicePublicKey,
    ushort[] GrantedSkuIds,
    byte[] IssuerSignature);

/// <summary>
/// Test-only RFC 8032 Ed25519 key generator and strict wire decoder/verifier mirroring
/// <c>RustToDust.Core.CosmeticEntitlementTokenCodec</c> and <c>RustToDust.Net.CosmeticEntitlementVerifier</c>.
/// </summary>
internal static class CosmeticTokenTestCodec
{
    private static ReadOnlySpan<byte> DomainTag => "rtd.entitlement.v1\0"u8;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static (byte[] PrivateKeySeed, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] privateSeed = RandomNumberGenerator.GetBytes(CosmeticEntitlementTokenEncoder.PrivateKeySeedLength);
        byte[] publicKey = CosmeticEntitlementTokenEncoder.DerivePublicKey(privateSeed);
        return (privateSeed, publicKey);
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> wireBlob,
        out DecodedCosmeticEntitlementToken? token,
        out ReadOnlySpan<byte> signingPayload)
    {
        token = null;
        signingPayload = default;

        int minHeader = DomainTag.Length + 1 + 2 + CosmeticEntitlementTokenEncoder.MinAccountIdUtf8Bytes
            + 2 + CosmeticEntitlementTokenEncoder.MinKeyIdUtf8Bytes + 8 + 8
            + CosmeticEntitlementTokenEncoder.DevicePublicKeyLength + 2
            + CosmeticEntitlementTokenEncoder.IssuerSignatureLength;
        if (wireBlob.Length < minHeader || !wireBlob.Slice(0, DomainTag.Length).SequenceEqual(DomainTag))
        {
            return false;
        }

        int offset = DomainTag.Length;
        byte version = wireBlob[offset++];
        if (version != CosmeticEntitlementTokenEncoder.CurrentVersion || offset + 2 > wireBlob.Length)
        {
            return false;
        }

        int accountLen = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
        offset += 2;
        if (accountLen < CosmeticEntitlementTokenEncoder.MinAccountIdUtf8Bytes ||
            accountLen > CosmeticEntitlementTokenEncoder.MaxAccountIdUtf8Bytes ||
            offset + accountLen > wireBlob.Length)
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
        if (keyLen < CosmeticEntitlementTokenEncoder.MinKeyIdUtf8Bytes ||
            keyLen > CosmeticEntitlementTokenEncoder.MaxKeyIdUtf8Bytes ||
            offset + keyLen > wireBlob.Length)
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

        if (!CosmeticEntitlementTokenEncoder.IsValidKeyId(keyId))
        {
            return false;
        }

        offset += keyLen;
        if (offset + 8 + 8 + CosmeticEntitlementTokenEncoder.DevicePublicKeyLength + 2 > wireBlob.Length)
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

        byte[] devicePubKey = wireBlob.Slice(offset, CosmeticEntitlementTokenEncoder.DevicePublicKeyLength).ToArray();
        offset += CosmeticEntitlementTokenEncoder.DevicePublicKeyLength;

        int skuCount = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
        offset += 2;
        if (skuCount > CosmeticEntitlementTokenEncoder.MaxGrantedSkuCount ||
            offset + (skuCount * 2) + CosmeticEntitlementTokenEncoder.IssuerSignatureLength != wireBlob.Length)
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
        byte[] issuerSig = wireBlob.Slice(offset, CosmeticEntitlementTokenEncoder.IssuerSignatureLength).ToArray();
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
            issuerPublicKey.Length != CosmeticEntitlementTokenEncoder.PublicKeyLength)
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
}
