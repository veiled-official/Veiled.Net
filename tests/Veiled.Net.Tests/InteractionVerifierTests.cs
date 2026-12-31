using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace Veiled.Net.Tests;

public sealed class InteractionVerifierTests
{
    private static (string PublicKeyHex, Func<string, string, string> Sign) CreateKeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var pub = (Ed25519PublicKeyParameters)pair.Public;
        var priv = (Ed25519PrivateKeyParameters)pair.Private;
        var pubHex = Convert.ToHexString(pub.GetEncoded()).ToLowerInvariant();

        string Sign(string timestamp, string body)
        {
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, priv);
            var msg = Encoding.UTF8.GetBytes(timestamp + body);
            signer.BlockUpdate(msg, 0, msg.Length);
            return Convert.ToHexString(signer.GenerateSignature()).ToLowerInvariant();
        }

        return (pubHex, Sign);
    }

    [Fact]
    public void Verify_ValidSignature_ReturnsTrue()
    {
        var (pubHex, sign) = CreateKeyPair();
        const string ts = "1700000000";
        const string body = "{\"type\":1}";
        var sig = sign(ts, body);

        Assert.True(VeiledInteractionVerifier.Verify(pubHex, sig, ts, body));
        Assert.True(VeiledInteractionVerifier.Verify(pubHex.ToUpperInvariant(), sig.ToUpperInvariant(), ts, Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Verify_TamperedBodyOrTimestamp_ReturnsFalse()
    {
        var (pubHex, sign) = CreateKeyPair();
        const string ts = "1700000000";
        const string body = "{\"type\":1}";
        var sig = sign(ts, body);

        Assert.False(VeiledInteractionVerifier.Verify(pubHex, sig, ts, "{\"type\":2}"));
        Assert.False(VeiledInteractionVerifier.Verify(pubHex, sig, "1700000001", body));
    }

    [Fact]
    public void Verify_WrongKeyOrMalformedHex_ReturnsFalseWithoutThrowing()
    {
        var (pubHex1, sign1) = CreateKeyPair();
        var (pubHex2, _) = CreateKeyPair();
        var sig = sign1("1700000000", "{}");

        Assert.False(VeiledInteractionVerifier.Verify(pubHex2, sig, "1700000000", "{}"));
        Assert.False(VeiledInteractionVerifier.Verify("not-hex", sig, "1700000000", "{}"));
        Assert.False(VeiledInteractionVerifier.Verify(pubHex1, "deadbeef", "1700000000", "{}"));
        Assert.False(VeiledInteractionVerifier.Verify("", sig, "1700000000", "{}"));
        Assert.False(VeiledInteractionVerifier.Verify(pubHex1, sig, "", "{}"));
    }
}
