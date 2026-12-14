namespace Fors.Tests;

// std.crypto's signatures (ES256, EdDSA, RS256) and JWKs on the VM; LlvmTests
// runs the program below natively against it. The keys and signatures were
// made with Python's cryptography package, so both backends are checked
// against another implementation, not only each other; the Ed25519 key is
// RFC 8032's first test vector, whose signature of the empty message is
// published.
public class SignatureTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static string Error(string source)
  {
    var errors = Pipeline.Run("use std.crypto\n" + source, new StringWriter());
    return Assert.Single(errors).Message;
  }

  // Run natively against the VM by LlvmTests.
  public const string Program = """"
    use std.binary
    use std.crypto
    use std.json

    fn key(jwk: string): crypto.PublicKey { jwk >> json.parse >> expect("json") >> crypto.public_from_jwk >> expect("a key") }
    fn pair(jwk: string): crypto.KeyPair { jwk >> json.parse >> expect("json") >> crypto.pair_from_jwk >> expect("a pair") }
    fn sig(text: string): bytes { text >> binary.from_base64url >> expect("base64url") }
    fn read(jwk: string): Result[crypto.PublicKey, string] { jwk >> json.parse >> expect("json") >> crypto.public_from_jwk }

    """
    \{"kty":"OKP","crv":"Ed25519","x":"11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo","d":"nWGxne_9WmC6hEr0kuwsxERJxWl7MmkZcDusAxyuf2A"}
    """ -> ed_jwk
    """
    \{"kty":"EC","crv":"P-256","x":"ELhlZGhfrmXGk3ZygRxiF-Ur5h8x79YaW0hjvwEjIfY","y":"XX1DRmiDkGIumsjTF2GnpagDGAhl0vcagqzJRGE7iZ4","d":"Yal1TTMbNyqjbmqNVTAr1ppbNUrkpRZMDM3HePDE17s"}
    """ -> es_jwk
    """
    \{"kty":"RSA","n":"lZI-PKU5QLYGjvGpkQ7gQdJVh6YH70NvAwQmafAbc-jVCVz2Q0BTOSuJabjke2GWu0f14mHVfH8svMAuk7XlpA61bT0dGLNKO8XLxBGjWEd66KELayqij81yCvNq6O7t0qArLVrrGQluigvvx_88wl_sZ_KrGfV0vuPgBL-y426YE2ceu_3YMpIyYCoR3qSH353p_r084aT90F3WwkCKZLuin11a66Pmk6dxPxp7iY_2cdYjP_J45CkFNDWqLqNP25wITmEgjK79hQqNaXo_xoA7DR6z23LCDvRPBPFHiSbOse4BdiLpXdugH51GKWVFGtaKZACkqTbWArvc0w3Rfw","e":"AQAB"}
    """ -> rs_jwk
    """
    \{"kty":"RSA","n":"uFouFkD4T3bEQVVbtSYnBR0O6KofgjUjXVgSLa-94Wm1LT7XZHzO-eX0LMTFLmvBdEX_WhZxHrWJy7i8rfHI-3vhYHWDM-6qWY-x6kK-D2Q5e4VldtGDNSQHNUgW25XRGIzJlnJe7wLZd-FlkNhuXcecb6HkSBo5DxR9-KVffiU","e":"AQAB"}
    """ -> small_rs_jwk

    "The quick brown fox" >> bytes -> message
    "The quick brown foX" >> bytes -> changed

    # signatures another implementation made
    [
      ("EdDSA", key(ed_jwk), "RwaoVGqj2N8cw_II4fN-_zD8CpEckix98h9dKSIRwfGd5N_QNtvolFIq04fzaK7j2Sc3ZhZUb2fQU70iAQE1BA"),
      ("ES256", key(es_jwk), "XfU3wod8iQ251ZSSNOjZ2JTs46EgUOENDNQzXNx4oMVklVbDj0LDjdx4hBsKxnqpWjCLFxL1O3orb6f5ZX89Aw"),
      ("RS256", key(rs_jwk), "fbsxkEGLZ9h5nmnNX0vo-YnYtZL4dlbbCSv3kCMC9MMsqZMsIarPtHDgiEuUfLEDEoZPX3EIvAamHp6Hf0mGde7KVIkL4YULpdqFFDFYpp1xfAPtLcJ4F6704xhKniLzDUW8KZQWQJv3HXQAnZucktYj_esbOwlJaeT8sgQKzkk6k8V3_S9EWtwBIQPVgde-LQItDd3EFGqR4nYHtdnNTGOlPa4nfrhao5wQUx1s3WhnC04GacahQRRcHT04z570bLdZO9Qu0CqscuwcSOSUCQp0jSEnEKzSvXH3jXUKThTyf3U60lP72zoA5YEc9RkXUl76xtS47CbgDYanU9u8xA"),
      ("RS256, 1024 bits", key(small_rs_jwk), "NnMv4vL8Jnq6G_XTJnXaVWZmueM1cThsR4EXivQ_4CC5iB8uKV87hBJx7tzRJXo7wq7q-96TMx-rZwT-LbA_Z68qU5JWwnDMMKQru1LprTjVjkUuaFbgO96OlM1FkTkT4XqTq3NKBPnTKD5gD9WphHxWU2OdRDGhlFjQH4cytVg"),
    ] >> for (name, public, signature) {
      "{name}: {message >> crypto.verify(sig(signature), public)}, changed {changed >> crypto.verify(sig(signature), public)}, cut {message >> crypto.verify(sig(signature) >> slice(1..), public)}" >> print
    }

    # Ed25519 signs deterministically: RFC 8032's test 1
    pair(ed_jwk) -> ed
    bytes("") >> crypto.sign(ed) >> binary.to_hex >> print
    ed.public.key >> binary.to_hex >> print

    # signing with keys read from JWKs, and with new ones
    pair(es_jwk) -> es
    [es, ed, crypto.generate_key(crypto.ES256), crypto.generate_key(crypto.EdDSA)] >> for keys {
      message >> crypto.sign(keys) -> signature
      "{keys.public.algorithm >> crypto.algorithm_name}: {signature >> length} bytes, {message >> crypto.verify(signature, keys.public)}, changed {changed >> crypto.verify(signature, keys.public)}" >> print
      (keys >> crypto.private_jwk >> crypto.pair_from_jwk == Ok(keys)) >> print
      (keys.public >> crypto.public_jwk >> crypto.public_from_jwk == Ok(keys.public)) >> print
    }

    # a key of another algorithm checks nothing
    message >> crypto.verify(message >> crypto.sign(ed), es.public) >> print

    # what a JWKS lists, and thumbprints (RFC 7638)
    ed.public >> crypto.public_jwk >> json.stringify >> print
    es.public >> crypto.thumbprint >> print
    ed.public >> crypto.thumbprint >> print
    key(rs_jwk) >> crypto.thumbprint >> print
    crypto.algorithm_named("ES256") >> print
    crypto.algorithm_named("HS256") >> print

    # JWKs it can't read
    [
      "\{}",
      "\{\"kty\":\"oct\",\"k\":\"c2VjcmV0\"}",
      "\{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"AA\",\"y\":\"AA\"}",
      "\{\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"AAAA\"}",
      "\{\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"not base64!\"}",
      "\{\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo\",\"alg\":\"ES256\"}",
      "\{\"kty\":\"RSA\",\"e\":\"AQAB\"}",
    ] >> for jwk { jwk >> read >> print }
    rs_jwk >> json.parse >> expect("json") >> crypto.pair_from_jwk >> print
    """
    \{"kty":"OKP","crv":"Ed25519","x":"11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo","d":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}
    """ >> json.parse >> expect("json") >> crypto.pair_from_jwk >> print
    """";

  private const string Expected = """
    EdDSA: true, changed false, cut false
    ES256: true, changed false, cut false
    RS256: true, changed false, cut false
    RS256, 1024 bits: false, changed false, cut false
    e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b
    d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a
    ES256: 64 bytes, true, changed false
    true
    true
    EdDSA: 64 bytes, true, changed false
    true
    true
    ES256: 64 bytes, true, changed false
    true
    true
    EdDSA: 64 bytes, true, changed false
    true
    true
    false
    {"alg":"EdDSA","crv":"Ed25519","kty":"OKP","x":"11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo"}

    """;

  [Fact]
  public void Signatures_CheckAndAreMade_AsAnotherImplementationDoesThem()
  {
    var output = Run(Program);
    Assert.StartsWith(Expected, output);
    Assert.Equal("""
      Lrf959Y4e41vpTgEGW3TbN5aXDFmPqcHGridWakUel4
      kPrK_qmxVWaYVA9wwBF6Iuo3vVzz7TxHCTwXBygrS4k
      QcRTGdEX4HFWk9i9CXDi1mMlCOJn5tGfx6Y80zFxbyI
      ES256
      none
      Err("the JWK has no kty")
      Err("JWKs of kty \"oct\" aren't supported (EC, OKP and RSA are)")
      Err("only EC keys on the P-256 curve are supported (ES256)")
      Err("the JWK's x is 3 bytes, not 32")
      Err("the JWK's x isn't base64url")
      Err("the JWK's alg is ES256, but its key is for EdDSA")
      Err("the JWK has no n")
      Err("RSA private keys aren't supported; use ES256 or EdDSA keys to sign")
      Err("the JWK's d isn't the secret of its public key")

      """, output[Expected.Length..]);
  }

  [Fact]
  public void RS256_CantSign()
  {
    Assert.Equal("RS256 keys can't be made here; make ES256 or EdDSA keys to sign with",
      Error("crypto.generate_key(crypto.RS256) >> print"));
  }

  [Fact]
  public void AKeyPairThatIsntOne_CantSign()
  {
    Assert.Equal("this isn't a valid EdDSA key pair",
      Error("""
        crypto.generate_key(crypto.EdDSA) -> keys
        crypto.KeyPair(secret: crypto.random_bytes(32), public: keys.public) -> broken
        "x" >> bytes >> crypto.sign(broken) >> print
        """));
  }
}
