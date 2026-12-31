using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Veiled.Net;

public static class VeiledInteractionVerifier
{
    public const string SignatureHeader = "X-Signature-Ed25519";
    public const string TimestampHeader = "X-Signature-Timestamp";

    public static bool Verify(string publicKeyHex, string signatureHex, string timestamp, string body)
    {
        if (body is null) return false;
        return Verify(publicKeyHex, signatureHex, timestamp, Encoding.UTF8.GetBytes(body));
    }

    public static bool Verify(string publicKeyHex, string signatureHex, string timestamp, ReadOnlySpan<byte> body)
    {
        if (string.IsNullOrWhiteSpace(publicKeyHex) ||
            string.IsNullOrWhiteSpace(signatureHex) ||
            string.IsNullOrEmpty(timestamp))
        {
            return false;
        }

        if (!TryDecodeHex(publicKeyHex, 32, out var publicKeyBytes) ||
            !TryDecodeHex(signatureHex, 64, out var signatureBytes))
        {
            return false;
        }

        try
        {
            var pubKey = new Ed25519PublicKeyParameters(publicKeyBytes, 0);
            var signer = new Ed25519Signer();
            signer.Init(forSigning: false, pubKey);

            var tsBytes = Encoding.UTF8.GetBytes(timestamp);
            signer.BlockUpdate(tsBytes, 0, tsBytes.Length);

            if (!body.IsEmpty)
            {
                var bodyArr = body.ToArray();
                signer.BlockUpdate(bodyArr, 0, bodyArr.Length);
            }

            return signer.VerifySignature(signatureBytes);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeHex(string hex, int expectedByteLength, out byte[] bytes)
    {
        var trimmed = hex.Trim();
        if (trimmed.Length != expectedByteLength * 2)
        {
            bytes = [];
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(trimmed);
            return bytes.Length == expectedByteLength;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
