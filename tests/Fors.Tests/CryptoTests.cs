namespace Fors.Tests;

// std.crypto and std.binary's base64 on the VM; LlvmTests runs the program
// below natively against it.
public class CryptoTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run("use std.crypto\nuse std.binary\n" + source, output));
    return output.ToString();
  }

  private static string Error(string source)
  {
    var errors = Pipeline.Run("use std.crypto\nuse std.binary\n" + source, new StringWriter());
    return Assert.Single(errors).Message;
  }

  // Published test vectors: FIPS 180's "abc", RFC 4231's first HMAC case,
  // PBKDF2-HMAC-SHA256 with one round, and the Argon2 reference
  // implementation's Argon2id vector.
  [Theory]
  [InlineData("\"abc\" >> bytes >> crypto.sha256",
    "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
  [InlineData("\"\" >> bytes >> crypto.sha256",
    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
  [InlineData("\"abc\" >> bytes >> crypto.sha512",
    "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a" +
    "2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f")]
  [InlineData("\"Hi There\" >> bytes >> crypto.hmac_sha256(key)",
    "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7")]
  [InlineData("\"Hi There\" >> bytes >> crypto.hmac_sha512(key)",
    "87aa7cdea5ef619d4ff0b4241a1d6cb02379f4e2ce4ec2787ad0b30545e17cde" +
    "daa833b7d6b8a702038b274eaea3f4e4be9d914eeb61f1702e696c203a126854")]
  [InlineData("\"password\" >> bytes >> crypto.pbkdf2(\"salt\" >> bytes, 1, 32)",
    "120fb6cffcf8b32c43e7225256c4f837a86548c92ccc35480805987cb70be17b")]
  [InlineData("\"password\" >> bytes >> crypto.pbkdf2(\"salt\" >> bytes, 4096, 20)",
    "c5e478d59288c841aa530db6845c4c8d962893a0")]
  [InlineData("\"password\" >> bytes >> crypto.argon2id(\"somesalt\" >> bytes, crypto.Argon2(memory: 65536))",
    "09316115d5cf24ed5a15a31a3ba326e5cf32edc24702987c02b6566f61913cf7")]
  public void Digests_MatchTheirPublishedVectors(string expression, string hex)
  {
    Assert.Equal(hex + "\n", Run($"[11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11] >> bytes -> key\n" +
                                 $"{expression} >> binary.to_hex >> print"));
  }

  [Fact]
  public void RandomBytes_AreAsManyAsAsked_AndDifferEachTime()
  {
    Assert.Equal("32\n0\ntrue\n", Run("""
      crypto.random_bytes(32) -> a
      a >> length >> print
      crypto.random_bytes(0) >> length >> print
      (crypto.random_bytes(32) != a) >> print
      """));
  }

  [Fact]
  public void Equal_ComparesBytes()
  {
    Assert.Equal("true\nfalse\nfalse\ntrue\n", Run("""
      crypto.equal("ab" >> bytes, "ab" >> bytes) >> print
      crypto.equal("ab" >> bytes, "ac" >> bytes) >> print
      crypto.equal("ab" >> bytes, "abc" >> bytes) >> print
      crypto.equal(bytes(""), bytes("")) >> print
      """));
  }

  [Fact]
  public void APasswordHash_VerifiesOnlyItsPassword()
  {
    var output = Run("""
      crypto.hash_password("hunter2") -> stored
      stored >> print
      crypto.verify_password("hunter2", stored) >> print
      crypto.verify_password("hunter3", stored) >> print
      crypto.verify_password("", stored) >> print
      crypto.needs_rehash(stored) >> print
      (crypto.hash_password("hunter2") != stored) >> print
      """).Split('\n');
    Assert.Matches(@"^\$argon2id\$v=19\$m=19456,t=2,p=1\$[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}$", output[0]);
    Assert.Equal(["true", "false", "false", "false", "true", ""], output[1..]);
  }

  // Hashes other systems write: the Argon2 reference's PHC string, passlib's
  // and PHC's PBKDF2 forms, and Django's (each made with Python's hashlib).
  [Theory]
  [InlineData("password", "$argon2id$v=19$m=65536,t=2,p=1$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("password", "$argon2id$v=19$t=2,p=1,m=65536$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("hunter2", "pbkdf2_sha256$1000$seasalt$aZOLUDnbVq4qfmIhIFCkAqvDNHspRzj9l43SgVe7GOM=")]
  [InlineData("hunter2", "$pbkdf2-sha256$2000$AAECAwQFBgcICQoLDA0ODw$3Nm9CwRT1FixzZs.c3gEJiBbGSJmQJ/tns7ZJrPb8C0")]
  [InlineData("hunter2", "$pbkdf2-sha256$i=2000$AAECAwQFBgcICQoLDA0ODw$3Nm9CwRT1FixzZs+c3gEJiBbGSJmQJ/tns7ZJrPb8C0")]
  public void HashesOtherSystemsWrite_AreVerified(string password, string stored)
  {
    Assert.Equal("true\nfalse\ntrue\n", Run($$"""
      r"{{stored}}" -> stored
      crypto.verify_password("{{password}}", stored) >> print
      crypto.verify_password("{{password}}x", stored) >> print
      crypto.needs_rehash(stored) >> print
      """));
  }

  [Theory]
  [InlineData("")]
  [InlineData("hunter2")]
  [InlineData("$argon2id$v=19$m=65536,t=2,p=1$c29tZXNhbHQ")]
  [InlineData("$argon2id$v=16$m=65536,t=2,p=1$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("$argon2i$v=19$m=65536,t=2,p=1$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("$argon2id$v=19$m=65536,t=2$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("$argon2id$v=19$m=4,t=2,p=1$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("$argon2id$v=19$m=+65536,t=2,p=1$c29tZXNhbHQ$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("$argon2id$v=19$m=65536,t=2,p=1$c29t$CTFhFdXPJO1aFaMaO6Mm5c8y7cJHAph8ArZWb2GRPPc")]
  [InlineData("$argon2id$v=19$m=65536,t=2,p=1$c29tZXNhbHQ$not base64")]
  [InlineData("pbkdf2_sha256$0$seasalt$aZOLUDnbVq4qfmIhIFCkAqvDNHspRzj9l43SgVe7GOM=")]
  [InlineData("pbkdf2_sha256$-1000$seasalt$aZOLUDnbVq4qfmIhIFCkAqvDNHspRzj9l43SgVe7GOM=")]
  public void AHashItCantRead_IsFalse_AndNeedsRehashing(string stored)
  {
    Assert.Equal("false\ntrue\n", Run($$"""
      r"{{stored}}" -> stored
      crypto.verify_password("password", stored) >> print
      crypto.needs_rehash(stored) >> print
      """));
  }

  [Fact]
  public void OtherArgon2Settings_NeedRehashing()
  {
    Assert.Equal("true\nfalse\n", Run("""
      crypto.Argon2(iterations: 3) -> slower
      "16 bytes of salt" >> bytes -> salt
      "pw" >> bytes >> crypto.argon2id(salt, slower) -> hash
      "$argon2id$v=19$m=19456,t=3,p=1${salt >> binary.to_base64}${hash >> binary.to_base64}" -> stored
      crypto.needs_rehash(stored) >> print
      crypto.needs_rehash(crypto.hash_password("pw")) >> print
      """));
  }

  [Theory]
  [InlineData("crypto.random_bytes(-1)", "can't make -1 random bytes")]
  [InlineData("crypto.random_bytes(2000000)", "can't make more than 1048576 random bytes at once, not 2000000")]
  [InlineData("bytes(\"\") >> crypto.pbkdf2(bytes(\"\"), 0, 32)", "PBKDF2 takes from 1 to 2147483647 iterations, not 0")]
  [InlineData("bytes(\"\") >> crypto.pbkdf2(bytes(\"\"), 1, 0)", "PBKDF2 gives from 1 to 1048576 bytes, not 0")]
  [InlineData("bytes(\"\") >> crypto.argon2id(\"short\" >> bytes, crypto.Argon2())",
    "an Argon2 salt takes 8 bytes or more, not 5")]
  [InlineData("bytes(\"\") >> crypto.argon2id(\"somesalt\" >> bytes, crypto.Argon2(parallelism: 4, memory: 16))",
    "Argon2 with 4 lanes takes from 32 to 4194304 KiB of memory, not 16")]
  [InlineData("bytes(\"\") >> crypto.argon2id(\"somesalt\" >> bytes, crypto.Argon2(iterations: 0))",
    "Argon2 takes from 1 to 2147483647 iterations, not 0")]
  [InlineData("bytes(\"\") >> crypto.argon2id(\"somesalt\" >> bytes, crypto.Argon2(length: 3))",
    "Argon2 gives from 4 to 1048576 bytes, not 3")]
  public void SettingsOutsideTheirRange_AreErrors(string expression, string expected)
  {
    Assert.Equal(expected, Error($"{expression} >> print"));
  }

  [Theory]
  [InlineData("", "", "")]
  [InlineData("f", "Zg==", "Zg")]
  [InlineData("fo", "Zm8=", "Zm8")]
  [InlineData("foo", "Zm9v", "Zm9v")]
  [InlineData("foobar", "Zm9vYmFy", "Zm9vYmFy")]
  public void Base64_IsWrittenAsRfc4648Says(string text, string base64, string url)
  {
    Assert.Equal($"{base64}\n{url}\n{text}\n{text}\n{text}\n", Run($"""
      "{text}" >> bytes -> data
      data >> binary.to_base64 >> print
      data >> binary.to_base64url >> print
      "{base64}" >> binary.from_base64 >> match {"{"} Ok(d) {"{"} d >> binary.to_text ?? "" {"}"} Err(e) {"{"} e {"}"} {"}"} >> print
      "{url}" >> binary.from_base64 >> match {"{"} Ok(d) {"{"} d >> binary.to_text ?? "" {"}"} Err(e) {"{"} e {"}"} {"}"} >> print
      "{url}" >> binary.from_base64url >> match {"{"} Ok(d) {"{"} d >> binary.to_text ?? "" {"}"} Err(e) {"{"} e {"}"} {"}"} >> print
      """));
  }

  [Fact]
  public void Base64Url_UsesItsOwnAlphabet()
  {
    Assert.Equal("+/8=\n-_8\nOk(bytes([251, 255]))\nOk(bytes([251, 255]))\n", Run("""
      [251, 255] >> bytes -> data
      data >> binary.to_base64 >> print
      data >> binary.to_base64url >> print
      "+/8=" >> binary.from_base64 >> print
      "-_8" >> binary.from_base64url >> print
      """));
  }

  [Theory]
  [InlineData("from_base64", "Zg=")]
  [InlineData("from_base64", "Zg===")]
  [InlineData("from_base64", "Z")]
  [InlineData("from_base64", "Zh==")]
  [InlineData("from_base64", "Zm 8=")]
  [InlineData("from_base64", "Zm8=\n")]
  [InlineData("from_base64", "-_8")]
  [InlineData("from_base64", "=Zm8")]
  [InlineData("from_base64", "Z=m8")]
  [InlineData("from_base64url", "+/8=")]
  [InlineData("from_base64url", "Zg=")]
  public void Base64ItCantRead_IsAnErr(string function, string text)
  {
    var escaped = text.Replace("\n", "\\n");
    var name = function == "from_base64" ? "base64" : "base64url";
    Assert.Equal($"Err(\"\\\"{escaped}\\\" isn't {name}\")\n", Run($"\"{escaped}\" >> binary.{function} >> print"));
  }

  [Fact]
  public void WebAssembly_RefusesIt()
  {
    var error = Assert.Single(Pipeline.EmitLlvm("use std.crypto\ncrypto.random_bytes(4) >> print\n", "x.fors", wasm: true)
      .Diagnostics);
    Assert.Equal("WebAssembly has no cryptography (std.crypto): it needs an operating system", error.Message);
    Assert.Equal(1, error.Span.Start.Line);
  }

  // Run natively against the VM by LlvmTests.
  public const string Program = """
    use std.binary
    use std.crypto

    [11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11] >> bytes -> key
    "abc" >> bytes >> crypto.sha256 >> binary.to_hex >> print
    "abc" >> bytes >> crypto.sha512 >> binary.to_base64url >> print
    "Hi There" >> bytes >> crypto.hmac_sha256(key) >> binary.to_hex >> print
    "Hi There" >> bytes >> crypto.hmac_sha512(key) >> binary.to_base64 >> print
    "password" >> bytes >> crypto.pbkdf2("salt" >> bytes, 4096, 20) >> binary.to_hex >> print
    "password" >> bytes >> crypto.argon2id("somesalt" >> bytes, crypto.Argon2(memory: 65536)) >> binary.to_hex >> print
    "password" >> bytes >> crypto.argon2id("somesalt" >> bytes, crypto.Argon2(memory: 37, parallelism: 3, length: 7)) >> binary.to_hex >> print
    bytes("") >> crypto.argon2id("saltsaltsalt" >> bytes, crypto.Argon2(memory: 200, iterations: 3, parallelism: 2, length: 100)) >> binary.to_base64 >> print
    "é" >> bytes >> crypto.argon2id("somesalt" >> bytes, crypto.Argon2(memory: 1024, iterations: 1, length: 65)) >> binary.to_hex >> print
    crypto.random_bytes(24) -> random
    [random >> length, crypto.random_bytes(3) >> length] >> print
    [crypto.equal(random, random), crypto.equal(random, crypto.random_bytes(24)), crypto.equal(bytes(""), bytes(""))] >> print
    crypto.hash_password("hunter2") -> stored
    [crypto.verify_password("hunter2", stored), crypto.verify_password("hunter", stored), crypto.needs_rehash(stored)] >> print
    crypto.verify_password("hunter2", r"pbkdf2_sha256$1000$seasalt$aZOLUDnbVq4qfmIhIFCkAqvDNHspRzj9l43SgVe7GOM=") >> print
    crypto.verify_password("hunter2", r"$pbkdf2-sha256$2000$AAECAwQFBgcICQoLDA0ODw$3Nm9CwRT1FixzZs.c3gEJiBbGSJmQJ/tns7ZJrPb8C0") >> print
    crypto.verify_password("password", "nonsense") >> print
    ["", "f", "fo", "foo", "foob"] >> for t {
      t >> bytes -> data
      [data >> binary.to_base64, data >> binary.to_base64url] >> print
      data >> binary.to_base64 >> binary.from_base64 >> print
      data >> binary.to_base64url >> binary.from_base64url >> print
    }
    ["Zg=", "Zh==", "Zm 8=", "-_8"] >> for t { t >> binary.from_base64 >> print }
    "+/8=" >> binary.from_base64url >> print
    """;
}
